using HiSuitePort.Core;

namespace HiSuitePort.App;

/// <summary>Single shared device connection for the whole app. All protocol
/// work runs on worker threads; UI binds to events.</summary>
public sealed class ConnectionManager
{
    public static ConnectionManager Instance { get; } = new();

    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private int _generation;
    private Transport? _transport;
    private Transport? _desktopState;
    private HiSuiteClient? _client;
    private CancellationTokenSource? _heartbeatCts;

    public int ConnectionVersion => Volatile.Read(ref _generation);

    public bool IsConnected { get; private set; }
    public string? Serial { get; private set; }
    public string? DeviceName { get; internal set; }

    public event Action<string>? LogLine;
    public event Action<bool>? ConnectionChanged;

    private void Log(string message)
    {
        PortLog.Info(message);
        LogLine?.Invoke(message);
    }

    public async Task<IReadOnlyList<string>> ListDevicesAsync()
    {
        return await Task.Run<IReadOnlyList<string>>(() =>
        {
            var (code, _, stdout) = RunAdbOut("devices -l");
            if (code != 0) return new List<string>();
            return AdbProcess.ParseDevices(stdout);
        });
    }

    private static (int Code, string Err, string Out) RunAdbOut(string args)
    {
        var result = AdbProcess.Run(new System.Diagnostics.ProcessStartInfo("adb", args));
        return (result.Code, result.Err, result.Out);
    }

    public async Task ConnectAsync(string? serial, string code, string? capturePath)
    {
        if (code.Length != 8 || code.Any(c => c < '0' || c > '9'))
            throw new ArgumentException("Enter the 8-digit verification code.", nameof(code));
        await _connectGate.WaitAsync();
        try
        {
            DisconnectCore();
            int generation;
            lock (_stateGate) generation = _generation;
            await Task.Run(() =>
            {
                Transport? transport = null;
                Transport? desktopState = null;
                Transport.ForwardBinding binding = default;
                bool handedOff = false;
                try
                {
                    Log($"connecting{(serial != null ? $" [{serial}]" : "")}…");
                    binding = Transport.EstablishForwardBinding(serial);
                    if (!binding.IsHdc && !AgentDeploy.EnsureRunning(serial, binding.Port, log: Log))
                        throw new ProtocolException("The HiSuite agent is unreachable. Check the phone and retry setup.");
                    transport = Transport.Connect("127.0.0.1", binding.Port, capturePath, isHdc: binding.IsHdc);
                    var client = new HiSuiteClient(transport, serial);
                    client.Connect(code);
                    client.Session!.ConnectionLost += error =>
                    {
                        Log("Command channel lost: " + error.Message);
                        DisconnectCore(client);
                    };
                    desktopState = Transport.Connect("127.0.0.1", binding.Port, isHdc: binding.IsHdc);
                    var desktopSession = client.AttachDesktopState(desktopState);
                    lock (_stateGate)
                    {
                        if (generation != _generation) throw new OperationCanceledException("Connection cancelled.");
                        _transport = transport;
                        _desktopState = desktopState;
                        desktopState = null;
                        _client = client;
                        Serial = serial;
                        IsConnected = true;
                        var heartbeat = _heartbeatCts = new CancellationTokenSource();
                        _ = Task.Run(() => HeartbeatLoop(client, desktopSession, heartbeat.Token));
                        transport = null; // ownership transferred
                        handedOff = true;
                    }
                    ConnectionChanged?.Invoke(true);
                    Log("connected — starting heartbeat");
                }
                finally
                {
                    transport?.Dispose();
                    desktopState?.Dispose();
                    if (!handedOff && binding.Port > 0) Transport.RemoveForward(serial, binding.Port, binding.IsHdc);
                }
            });
        }
        finally { _connectGate.Release(); }
    }

    private async Task HeartbeatLoop(HiSuiteClient client, Session desktopSession, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(5_000, ct);
                desktopSession.Heartbeat();
                client.Session!.MaintainPushChannel();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                lock (_stateGate)
                    if (!ReferenceEquals(_client, client)) return;
                Log($"Desktop-state channel lost: {e.Message}");
                // Keep the authenticated command session and its generation if
                // only the auxiliary desktop-state socket has been closed.
                bool restored = false;
                for (int attempt = 0; attempt < 2 && !ct.IsCancellationRequested; attempt++)
                {
                    Transport? replacement = null;
                    try
                    {
                        await Task.Delay(500, ct);
                        _ = client.DeviceInfo(); // Must still authenticate on the original channel.
                        Transport active;
                        lock (_stateGate)
                        {
                            if (!ReferenceEquals(_client, client) || _transport == null) return;
                            active = _transport;
                        }
                        replacement = Transport.Connect(active.Host, active.Port);
                        var replacementSession = client.AttachDesktopState(replacement, retry: true);
                        Transport? previous;
                        lock (_stateGate)
                        {
                            if (!ReferenceEquals(_client, client) || ct.IsCancellationRequested) return;
                            previous = _desktopState;
                            _desktopState = replacement;
                            replacement = null;
                        }
                        previous?.Dispose();
                        desktopSession = replacementSession;
                        Log("Desktop-state channel restored on the authenticated session.");
                        restored = true;
                        break;
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception recoveryError) { Log("Desktop-state recovery failed: " + recoveryError.Message); }
                    finally { replacement?.Dispose(); }
                }
                if (!restored) { DisconnectCore(client); return; }
            }
        }
    }

    /// <summary>Auto agent deployment: adb forward + install/launch the
    /// HiSuite agent when a device is detected — no user click required.
    /// Returns true when the agent listener answers.</summary>
    public Task<bool> PrepareDeviceAsync(string? serial, Action<string>? log = null)
    {
        return Task.Run(() =>
        {
            var binding = Transport.EstablishForwardBinding(serial);
            try
            {
                if (binding.IsHdc) return true;
                return AgentDeploy.EnsureRunning(serial, binding.Port, log: m =>
                {
                    log?.Invoke(m);
                    PortLog.Info(m);
                });
            }
            finally { Transport.RemoveForward(serial, binding.Port, binding.IsHdc); }
        });
    }

    public async Task<Dictionary<int, object>> GetDeviceInfoAsync()
    {
        var client = ConnectedClient();
        return await Task.Run(() => client.DeviceInfo());
    }

    public async Task<IReadOnlyList<DeviceFileEntry>> ListFilesAsync(string directory, int expectedVersion)
    {
        var client = ConnectedClient(expectedVersion);
        var entries = await Task.Run(() => client.Session!.ListFiles(directory));
        _ = ConnectedClient(expectedVersion);
        return entries;
    }

    public async Task CreateFolderAsync(string path, int expectedVersion)
    {
        var client = ConnectedClient(expectedVersion);
        await Task.Run(() => client.Session!.CreateFolder(path));
        _ = ConnectedClient(expectedVersion);
    }

    public async Task RenameFileAsync(string path, string target, int expectedVersion)
    {
        var client = ConnectedClient(expectedVersion);
        await Task.Run(() => client.Session!.RenameFile(path, target));
        _ = ConnectedClient(expectedVersion);
    }

    public async Task DeleteFileAsync(string path, int expectedVersion)
    {
        var client = ConnectedClient(expectedVersion);
        await Task.Run(() => client.Session!.DeleteFile(path));
        _ = ConnectedClient(expectedVersion);
    }

    public Task PushAsync(string local, string remote, Action<long, long> progress, int? expectedVersion = null)
    {
        var client = ConnectedClient(expectedVersion);
        return Task.Run(() => client.PushFile(local, remote, progress));
    }

    public Task PullAsync(string remote, string local, Action<long, long> progress, int? expectedVersion = null)
    {
        var client = ConnectedClient(expectedVersion);
        return Task.Run(() => client.PullFile(remote, local, progress));
    }

    public Task<List<SmsEntry>> GetSmsAsync()
    {
        var client = ConnectedClient();
        return Task.Run(() => client.Session!.GetSms());
    }

    public Task<List<ContactEntry>> GetContactsAsync()
    {
        var client = ConnectedClient();
        return Task.Run(() => client.Session!.GetAllContacts());
    }

    public Task<List<ContactGroup>> GetContactGroupsAsync()
    {
        var client = ConnectedClient();
        return Task.Run(() => client.Session!.GetContactGroups());
    }

    public Task DeleteContactsAsync(IReadOnlyList<long> ids, int? expectedVersion = null)
    {
        var client = ConnectedClient(expectedVersion);
        return Task.Run(() => client.Session!.DeleteContacts(ids));
    }

    public async Task<BackupModule[]> GetBackupModulesAsync(int expectedVersion, CancellationToken ct = default)
    {
        var client = ConnectedClient(expectedVersion);
        var modules = await client.Backup.Query(ct);
        _ = ConnectedClient(expectedVersion);
        return modules;
    }

    public async Task<NativeBackupResult> SaveBackupAsync(string[] names, string destination, string password,
        int expectedVersion, string hint = "", Action<OtaProgress>? progress = null, CancellationToken ct = default)
    {
        var client = ConnectedClient(expectedVersion);
        var result = await client.Backup.Save(names, destination, password, hint, BackupProgress(expectedVersion, progress), ct);
        return result; // A completed local archive survives a subsequent unplug.
    }

    public async Task RestoreBackupAsync(string directory, string password, int expectedVersion,
        Action<OtaProgress>? progress = null, CancellationToken ct = default)
    {
        var client = ConnectedClient(expectedVersion);
        await client.Backup.Restore(directory, password, BackupProgress(expectedVersion, progress), ct);
        _ = ConnectedClient(expectedVersion);
    }

    private Action<OtaProgress> BackupProgress(int expectedVersion, Action<OtaProgress>? progress)
    {
        long tick = 0;
        string step = "";
        return p =>
        {
            _ = ConnectedClient(expectedVersion);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (p.Step != step || p.Done == p.Total || now - tick >= System.Diagnostics.Stopwatch.Frequency / 4)
            {
                step = p.Step; tick = now;
                progress?.Invoke(p);
            }
        };
    }

    public Task<byte[]?> GetAppIconAsync(string package, int expectedVersion)
    {
        var client = ConnectedClient(expectedVersion);
        return Task.Run(() => client.Session!.GetAppIcon(package));
    }

    public Task<List<AppEntry>> GetAppsAsync()
    {
        var client = ConnectedClient();
        return Task.Run(() => client.Session!.GetApps());
    }


    // -- new module passthroughs ------------------------------------------------
    public Task<MediaListResult> GetMediaAsync(int mediaType, string filter = "")
    {
        var client = ConnectedClient();
        return Task.Run(() => client.Session!.List(mediaType, filter));
    }

    public Task<(long Requested, long Deleted)> DeleteMediaAsync(int mediaType, IReadOnlyList<long> ids, int? expectedVersion = null)
    {
        var client = ConnectedClient(expectedVersion);
        return Task.Run(() => client.Session!.Delete(mediaType, ids));
    }

    public Task<long> AddContactAsync(NewContact c, int? expectedVersion = null)
    {
        var client = ConnectedClient(expectedVersion);
        return Task.Run(() => client.Session!.AddContact(c));
    }

    public Task ModifyContactAsync(long id, NewContact c, int? expectedVersion = null)
    {
        var client = ConnectedClient(expectedVersion);
        return Task.Run(() => client.Session!.ModifyContact(id, c));
    }

    private readonly SemaphoreSlim _firmwareGate = new(1, 1);

    public async Task<long> ClearFirmwareCacheAsync()
    {
        if (!await _firmwareGate.WaitAsync(0)) throw new InvalidOperationException("Wait for the firmware operation to finish before clearing its cache.");
        try
        {
            return await Task.Run(() =>
            {
                long bytes = 0;
                if (!Directory.Exists(OfficialOta.CacheRoot)) return bytes;
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (string file in Directory.EnumerateFiles(OfficialOta.CacheRoot, "*", options))
                {
                    if (Path.GetExtension(file).ToLowerInvariant() is not (".zip" or ".part")) continue;
                    bytes += new FileInfo(file).Length;
                    File.Delete(file);
                }
                return bytes;
            });
        }
        finally { _firmwareGate.Release(); }
    }

    public async Task<CustomFirmwareContext> GetCustomFirmwareContextAsync(int expectedVersion)
    {
        var client = ConnectedClient(expectedVersion);
        await _firmwareGate.WaitAsync();
        try { return await Task.Run(() => CustomFirmware.Context(client)); }
        finally { _firmwareGate.Release(); }
    }

    public async Task<OfficialOtaOffer> QueryCustomFirmwareAsync(CustomFirmwareQuery query,
        CancellationToken ct, int expectedVersion)
    {
        var client = ConnectedClient(expectedVersion);
        await _firmwareGate.WaitAsync(ct);
        try { return await Task.Run(() => CustomFirmware.Query(client, query, ct), ct); }
        finally { _firmwareGate.Release(); }
    }

    public async Task<OfficialOtaOffer?> QueryOfficialOtaAsync(bool rollback = false,
        CancellationToken ct = default, int? expectedVersion = null)
    {
        var client = ConnectedClient(expectedVersion);
        await _firmwareGate.WaitAsync(ct);
        try { return await Task.Run(() => OfficialOta.Query(client, rollback, ct), ct); }
        finally { _firmwareGate.Release(); }
    }

    public async Task<FirmwareArchiveResult> DownloadFirmwareToComputerAsync(OfficialOtaOffer offer,
        string destination, bool extractUpdateApp, Action<OtaProgress>? progress, CancellationToken ct, int expectedVersion)
    {
        ConnectedClient(expectedVersion); // Bind selection at start; PC-only downloading can continue after unplugging.
        await _firmwareGate.WaitAsync(ct);
        try { return await FirmwareArchive.Download(offer, destination, extractUpdateApp, progress, ct); }
        finally { _firmwareGate.Release(); }
    }

    public async Task<StagedOtaBundle> DownloadAndStageOfficialOtaAsync(OfficialOtaOffer offer,
        string cacheRoot, Action<OtaProgress>? progress = null, CancellationToken ct = default,
        int? expectedVersion = null)
    {
        var client = ConnectedClient(expectedVersion);
        await _firmwareGate.WaitAsync(ct);
        try
        {
            string plan = await OfficialOta.Download(offer, cacheRoot, progress, ct);
            if (!ReferenceEquals(ConnectedClient(expectedVersion), client))
                throw new ProtocolException("Device connection changed; query this phone again.");
            ct.ThrowIfCancellationRequested();
            // Transfers run to completion once begun. Never dispose a stream midway as UI cancellation.
            return await Task.Run(() => OtaBundle.Stage(client, plan, progress: progress, fullReadBackVerification: PortSettings.Load().FullReadBackVerification));
        }
        finally { _firmwareGate.Release(); }
    }

    public async Task InstallOfficialOtaAsync(StagedOtaBundle staged, Action<OtaProgress>? progress = null,
        int? expectedVersion = null)
    {
        var client = ConnectedClient(expectedVersion);
        await _firmwareGate.WaitAsync();
        try { await Task.Run(() => OtaBundle.Install(client, staged, progress: progress)); }
        finally { _firmwareGate.Release(); }
    }

    /// <summary>Full OTA install chain mirroring Windows HiSuite:
    /// identity (453/618/620) -> auth save (455, best effort) -> push ->
    /// cmd 451. Each step is reported; non-fatal refusals don't abort —
    /// the phone's recovery is the final gatekeeper.</summary>
    public async Task<(bool Ok, IReadOnlyList<string> Steps)> OtaInstallChainAsync(
        IReadOnlyList<string> localZips, bool reboot, bool rollback = false,
        bool dryRun = false,
        Action<(string Step, long? Done, long? Total)>? progress = null,
        IReadOnlyList<string?>? versionIds = null)
    {
        EnsureConnected();
        var client = ConnectedClient();
        var session = client.Session!;
        if (localZips.Count == 0) throw new ArgumentException("Choose at least one firmware package.");
        if (localZips.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != localZips.Count)
            throw new ArgumentException("Firmware packages must have distinct file names before transfer.");
        var steps = new List<string>();
        void Step(string s) { steps.Add(s); Log(s); }

        if (versionIds != null && versionIds.Count != localZips.Count)
            throw new ArgumentException("Every firmware package must have a corresponding version identifier slot.");
        var targets = localZips.Select((path, index) => OtaAuthorization.ReadTarget(path, versionIds?[index])).ToArray();
        string model = DeviceSummary.FromFields(await Task.Run(() => client.DeviceInfo())).Model;

        // 3. resolve the agent's OTA dir, then push the packages
        string otaDir = "/data/update/cloud_rom";
        long totalSize = localZips.Sum(z => new FileInfo(z).Length);
        (otaDir, string dirNote) = await Task.Run(() => ResolveOtaDir(client, totalSize));
        Step(dirNote);
        if (!dryRun)
        {
            await OtaAuthorization.ProvisionAsync(session, model, targets, otaDir);
            Step("Huawei authorization verified and saved by the phone.");
        }
        var remotePaths = new List<string>();
        foreach (var zip in localZips)
        {
            string remotePath = $"{otaDir.TrimEnd('/')}/{Path.GetFileName(zip)}";
            await Task.Run(() => client.PushFile(zip, remotePath, (done, total) =>
                progress?.Invoke(($"pushing {Path.GetFileName(zip)}", done, total))));
            remotePaths.Add(remotePath);
            Step($"pushed {Path.GetFileName(remotePath)}");
        }

        if (dryRun)
        {
            Step($"DRY RUN complete — {remotePaths.Count} package(s) pushed, " +
                 "no recovery command written, no reboot.");
            return (true, steps);
        }

        // Refresh authorization immediately before recovery in case another identity query rotated the token.
        await OtaAuthorization.ProvisionAsync(session, model, targets, otaDir);
        // 4. cmd 451
        var result = await Task.Run(() => client.OtaInstall(remotePaths, reboot, rollback: rollback));
        string status = result.GetValueOrDefault("status")?.ToString() ?? "0";
        bool ok = status == "1";
        Step(ok
            ? $"cmd 451 accepted — device rebooting to recovery" +
              (rollback ? " (rollback)" : "")
            : $"cmd 451 refused: {ProtocolConsts.DescribeOta451(long.TryParse(status, out var st) ? st : 0)}");
        return (ok, steps);
    }


    private (int Code, string Err, string Out) AdbShell(string command)
    {
        string args = Serial != null ? $"-s {Serial} shell {command}" : $"shell {command}";
        return RunAdbOut(args);
    }

    /// <summary>Resolve the agent's OTA package directory (cmd 355 type 5 —
    /// the agent creates and chmods it for recovery). Falls back to the legacy
    /// cloud_rom path when the request is refused.</summary>
    private static (string Dir, string Note) ResolveOtaDir(HiSuiteClient client, long packageSize)
    {
        var (status, dir) = client.ModuleRomDir(ProtocolConsts.RomDirOta, packageSize);
        if (status != 1 || string.IsNullOrWhiteSpace(dir))
            throw new ProtocolException($"The phone refused the update directory (status={status}). Check available storage.");
        return (dir, $"355 OTA dir: {dir}");
    }

    /// <summary>Install a local firmware file through the STOCK chain — the
    /// same path a searched-and-downloaded package takes: ask the agent for
    /// its OTA dir (cmd 355 type 5), push the file there, then cmd 451 with
    /// the device path. Works for full-OTA zips and UPDATE.APP containers
    /// alike; the agent itself picks the recovery command from the extension.</summary>
    public async Task<(bool Ok, IReadOnlyList<string> Steps)> InstallLocalPackageAsync(
        string localPath, bool rollback = false, bool dryRun = false,
        Action<(string Step, long? Done, long? Total)>? progress = null)
    {
        if (!localPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ProtocolException("Use a firmware ZIP with VERSION.mbn for authorized OTA. Raw UPDATE.APP authorization is not implemented.");
        return await OtaInstallChainAsync(new[] { localPath }, reboot: !dryRun,
            rollback: rollback, dryRun: dryRun, progress: progress);
    }


    public Task<long> InstallAppAsync(string localApk, Action<long, long> progress, int? expectedVersion = null)
    {
        var client = ConnectedClient(expectedVersion);
        return Task.Run(() =>
        {
            string remote = "/data/update/cloud_rom/" + Path.GetFileName(localApk);
            client.PushFile(localApk, remote, progress);
            return client.Session!.InstallApk(remote, localApk);
        });
    }

    public Task<long> UninstallAppAsync(string package, int? expectedVersion = null)
    {
        var client = ConnectedClient(expectedVersion);
        return Task.Run(() => client.Session!.UninstallApp(package));
    }

    public Task<byte[]> ScreenshotAsync(int? expectedVersion = null)
    {
        var client = ConnectedClient(expectedVersion);
        string? serial = Serial;
        return Task.Run(() =>
        {
            try { return client.Session!.ScreenshotJpeg(); }
            catch (PimStatusException)
            {
                // Some agent installations lack Huawei's privileged screen-capture permission.
                var start = new System.Diagnostics.ProcessStartInfo("adb")
                { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                if (serial != null) { start.ArgumentList.Add("-s"); start.ArgumentList.Add(serial); }
                foreach (string arg in new[] { "exec-out", "screencap", "-p" }) start.ArgumentList.Add(arg);
                using var process = System.Diagnostics.Process.Start(start)
                    ?? throw new IOException("Could not start screen capture.");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var output = new MemoryStream();
                try
                {
                    var errors = process.StandardError.ReadToEndAsync(timeout.Token);
                    process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token).GetAwaiter().GetResult();
                    process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
                    if (process.ExitCode != 0) throw new IOException("Screen capture failed: " + errors.GetAwaiter().GetResult());
                    if (!ReferenceEquals(ConnectedClient(expectedVersion), client))
                        throw new IOException("Screen capture belongs to an earlier connection.");
                    return output.ToArray();
                }
                finally { if (!process.HasExited) process.Kill(); }
            }
        });
    }

    public Task<(UpdateAuthInfo Auth, string Nonce, DeviceCert Cert)> GetUpdateIdentityAsync()
    {
        var client = ConnectedClient();
        return Task.Run(() =>
        {
            var auth = client.Session!.GetUpdateAuthInfo();
            var nonce = client.Session!.GetRpmbNonce();
            var cert = client.Session!.GetDeviceCert();
            return (auth, nonce, cert);
        });
    }

    public Task<(string Status, Dictionary<string, object> Result)> OtaInstallAsync(
        IReadOnlyList<string> paths, bool reboot, bool rollback = false)
    {
        throw new ProtocolException("Remote paths alone cannot establish firmware authorization. Use the authorized package workflow.");
    }

    public void Disconnect()
    {
        DisconnectCore();
        Log("disconnected");
    }

    private void DisconnectCore(HiSuiteClient? expected = null)
    {
        Transport? transport;
        Transport? desktopState;
        string? serial;
        CancellationTokenSource? heartbeat;
        bool wasConnected;
        lock (_stateGate)
        {
            if (expected != null && !ReferenceEquals(expected, _client)) return;
            _generation++;
            wasConnected = IsConnected;
            transport = _transport;
            desktopState = _desktopState;
            _desktopState = null;
            serial = Serial;
            heartbeat = _heartbeatCts;
            _heartbeatCts = null;
            _client = null;
            _transport = null;
            IsConnected = false;
            DeviceName = null;
            Serial = null;
        }
        heartbeat?.Cancel();
        // Closing the socket interrupts pending reads without freezing the UI
        // while waiting for a disconnect acknowledgement from a lost phone.
        transport?.Dispose();
        desktopState?.Dispose();
        if (transport != null) _ = Task.Run(() => Transport.RemoveForward(serial, transport.Port, transport.IsHdc));
        if (wasConnected) ConnectionChanged?.Invoke(false);
    }

    private HiSuiteClient ConnectedClient(int? expectedVersion = null)
    {
        lock (_stateGate)
        {
            if (!IsConnected || _client == null)
                throw new InvalidOperationException("Phone disconnected. Select USB on Home to reconnect.");
            if (expectedVersion.HasValue && expectedVersion.Value != _generation)
                throw new InvalidOperationException("These items belong to an earlier connection. Refresh to reload them.");
            return _client;
        }
    }

    private void EnsureConnected()
    {
        if (!IsConnected || _client == null)
            throw new InvalidOperationException("not connected");
    }
}
