using System.Text;
using System.Threading.Channels;

namespace HiSuitePort.Core;

public sealed record NativeBackupResult(string Directory, NativeBackupManifest Manifest, bool PhoneCleanupAcknowledged);

public sealed partial class NativeBackup
{
    internal static void ValidatePassword(string password)
    {
        if (password is null || password.Length is < 8 or > 32 || !password.Any(char.IsUpper) || !password.Any(char.IsLower) || !password.Any(char.IsDigit))
            throw new ArgumentException("Backup password must have 8–32 characters, including an uppercase letter, a lowercase letter and a number.", nameof(password));
    }
    internal static byte[] Selection(IEnumerable<BackupModule> modules) => PbWriter.Concat(
        new[] { PbWriter.Varint(1, 252) }.Concat(modules.Select(m => PbWriter.Bytes(m.Field, m.Payload))).ToArray());

    private Frame NextReport(CancellationToken ct, DateTime deadline)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline) throw new ProtocolException("Timed out waiting for native backup/restore completion.");
            var frame = _events!.Reader.TryRead(out var queued) ? queued : _client.Session!.RecvFrame();
            if (frame.Type == 203) { _client.Session!.EnablePushChannel(); continue; }
            if (frame.Type == 256) throw new ProtocolException($"The phone's backup service reported error {PbReader.GetVarint(frame.Body, 2)}.");
            if (frame.Type == 264) throw new ProtocolException("The phone's backup service stopped.");
            if (frame.Type == 241 && PbReader.GetVarint(frame.Body, 2) != 0)
                throw new ProtocolException($"Native backup/restore task failed (status {PbReader.GetVarint(frame.Body, 2)}).");
            return frame;
        }
    }
    internal static (string Name, int State, int Operation, string[] Files)? ModuleReport(Frame frame)
    {
        int name, state, operation;
        int[] files;
        switch (frame.Type)
        {
            case 211: name = 0; state = 5; operation = 6; files = [8]; break;
            case 212: name = 2; state = 8; operation = 9; files = [10]; break;
            case 213: name = 3; state = 6; operation = 7; files = [8, 9, 10]; break;
            default: return null;
        }
        string module = name == 0 ? "contact" : Encoding.UTF8.GetString(PbReader.GetBytes(frame.Body, name) ?? []);
        return (module, (int)PbReader.GetVarint(frame.Body, state, 1), (int)PbReader.GetVarint(frame.Body, operation, 1),
            Bytes(frame.Body).Where(p => files.Contains(p.Field)).Select(p => Encoding.UTF8.GetString(p.Data)).ToArray());
    }
    private string BackupDirectory(long size = 0)
    {
        var (status, path) = _client.ModuleRomDir(4, size);
        if (status != 1 || !path.StartsWith('/') || !path.EndsWith("/Huawei/Hisuite/HuaweiBackup/bkfiles", StringComparison.Ordinal) ||
            path.Contains('\\') || path.Split('/').Any(p => p is "." or ".."))
            throw new ProtocolException("The phone did not provide a valid native backup directory.");
        return path.TrimEnd('/');
    }
    private void BestEffortEnd()
    {
        try { Request(281, PbWriter.Varint(2, 2)); }
        catch (Exception error) { PortLog.Info("Backup/restore end notification failed: " + error.Message); }
    }

    /// <summary>Create a verified archive of native encrypted files from this session's advertised selections.</summary>
    public async Task<NativeBackupResult> Save(string[] names, string destination, string password, string hint = "",
        Action<OtaProgress>? progress = null, CancellationToken ct = default)
    {
        ValidatePassword(password);
        if (names.Length == 0 || names.Distinct(StringComparer.Ordinal).Count() != names.Length) throw new ArgumentException("Select distinct backup modules.");
        destination = Path.GetFullPath(destination);
        Directory.CreateDirectory(destination);
        await _gate.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                lock (_client.Session!.RequestGate)
                {
                    if (!ReferenceEquals(_inventorySession, _client.Session)) throw new ProtocolException("Query backup modules on this connection first.");
                    var selected = names.Select(n => _inventory.SingleOrDefault(m => m.Name == n && m.Supported)
                        ?? throw new ProtocolException("A selected backup module is unavailable on this connection."))
                        .Select(m => m with { Payload = m.Payload.ToArray() }).ToArray();
                    var identity = DeviceSummary.FromFields(_client.DeviceInfo());
                    if (identity.Model.Length == 0) throw new ProtocolException("Phone model is unavailable.");
                    string remoteRoot = BackupDirectory();
                    string directory = Path.Combine(destination, "backup-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
                    Directory.CreateDirectory(directory);
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    _events = Channel.CreateUnbounded<Frame>();
                    bool active = false;
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        _client.Session.EnablePushChannel();
                        Request(281, PbWriter.Varint(2, 1)); active = true;
                        Request(208, PbWriter.Concat(PbWriter.Bytes(2, Selection(selected)), PbWriter.Varint(3, 1),
                            PbWriter.Bytes(4, Encoding.UTF8.GetBytes(password)), PbWriter.String(5, hint)));
                        var completed = new HashSet<string>(StringComparer.Ordinal);
                        var files = new HashSet<string>(StringComparer.Ordinal);
                        var deadline = DateTime.UtcNow.AddHours(3);
                        while (true)
                        {
                            var frame = NextReport(ct, deadline);
                            if (ModuleReport(frame) is { } report && report.Operation == 1 && report.State == 2)
                            {
                                if (!names.Contains(report.Name, StringComparer.Ordinal)) throw new ProtocolException("Backup completed an unexpected module.");
                                completed.Add(report.Name);
                                foreach (string file in report.Files) files.Add(NativeBackupArchive.RelativeName(file, remoteRoot));
                                progress?.Invoke(new("Phone completed backup module", completed.Count, names.Length));
                            }
                            if (frame.Type != 214) continue;
                            if (PbReader.GetVarint(frame.Body, 3, 1) != 1 || PbReader.GetVarint(frame.Body, 2, 1) != 2)
                                throw new ProtocolException("Native backup did not complete successfully.");
                            foreach (var file in Bytes(frame.Body).Where(p => p.Field == 4))
                                files.Add(NativeBackupArchive.RelativeName(Encoding.UTF8.GetString(file.Data), remoteRoot));
                            break;
                        }
                        if (completed.Count != names.Length || !files.Contains("info.xml") || files.Count > 10000)
                            throw new ProtocolException("Native backup completion is missing selected modules or info.xml.");
                        var verified = new List<NativeBackupFile>();
                        foreach (string file in files.Order(StringComparer.Ordinal))
                        {
                            ct.ThrowIfCancellationRequested();
                            string remote = remoteRoot + "/" + file;
                            string hash = _client.Session.GetSha256(remote) ?? throw new ProtocolException("Cannot verify a native backup file on the phone.");
                            string local = NativeBackupArchive.LocalPath(directory, file);
                            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                            _client.PullFile(remote, local, (done, total) => { ct.ThrowIfCancellationRequested(); progress?.Invoke(new("Saving encrypted backup file", done, total)); });
                            if (!NativeBackupArchive.Hash(local).Equals(hash, StringComparison.OrdinalIgnoreCase))
                                throw new ProtocolException("Native backup file SHA-256 mismatch.");
                            verified.Add(new(file, new FileInfo(local).Length, hash));
                        }
                        ct.ThrowIfCancellationRequested();
                        var manifest = new NativeBackupManifest(1, identity.Model, identity.Build, DateTimeOffset.UtcNow, selected, verified.ToArray());
                        NativeBackupArchive.Write(directory, manifest);
                        bool cleaned = false;
                        try { Request(215); cleaned = true; }
                        catch (Exception error) { PortLog.Info("Backup saved; phone staging cleanup failed: " + error.Message); }
                        return new NativeBackupResult(directory, manifest, cleaned);
                    }
                    catch (OperationCanceledException)
                    {
                        if (active) { try { Request(237); } catch { } }
                        throw;
                    }
                    finally { if (active) BestEffortEnd(); }
                }
            }, ct);
        }
        finally { _events = null; _gate.Release(); }
    }
    /// <summary>Restore this implementation's verified encrypted archive. Callers must obtain data-change approval.</summary>
    public async Task Restore(string directory, string password, Action<OtaProgress>? progress = null, CancellationToken ct = default)
    {
        ValidatePassword(password);
        var manifest = await Task.Run(() => NativeBackupArchive.Verify(directory, ct), ct);
        _ = await Query(ct);
        await _gate.WaitAsync(ct);
        try
        {
            await Task.Run(() =>
            {
                lock (_client.Session!.RequestGate)
                {
                    var identity = DeviceSummary.FromFields(_client.DeviceInfo());
                    if (identity.Model != manifest.Model) throw new ProtocolException("Backup model differs from the connected phone.");
                    foreach (var module in manifest.Modules)
                    {
                        if (!_inventory.Any(m => m.Name == module.Name && m.Field == module.Field && m.Supported))
                            throw new ProtocolException("The connected phone does not support a selected restore module.");
                        var decoded = ParseModules(Selection([module]));
                        if (decoded.Length != 1 || decoded[0].Name != module.Name || decoded[0].Field != module.Field)
                            throw new ProtocolException("Backup module metadata does not match its selection.");
                    }
                    string remoteRoot = BackupDirectory(manifest.Files.Sum(f => checked(f.Size)));
                    _events = Channel.CreateUnbounded<Frame>();
                    bool active = false;
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        _client.Session.EnablePushChannel();
                        Request(281, PbWriter.Varint(2, 1)); active = true;
                        var directories = new HashSet<string>(StringComparer.Ordinal) { remoteRoot };
                        foreach (var file in manifest.Files)
                        {
                            ct.ThrowIfCancellationRequested();
                            string local = NativeBackupArchive.LocalPath(directory, file.Name);
                            if (new FileInfo(local).Length != file.Size || !NativeBackupArchive.Hash(local).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                                throw new ProtocolException("Backup changed after verification.");
                            string remote = remoteRoot + "/" + file.Name;
                            // Native recording/app backups can contain subdirectories.
                            // Only create validated parents inside this service's managed root.
                            string parent = remoteRoot;
                            foreach (string part in file.Name.Split('/').SkipLast(1))
                            {
                                string child = DeviceFiles.ChildPath(parent, part);
                                if (!directories.Contains(child))
                                {
                                    ct.ThrowIfCancellationRequested();
                                    var existing = _client.Session.ListFiles(parent).SingleOrDefault(e => e.Name == part);
                                    if (existing != null && !existing.IsDirectory) throw new ProtocolException("Restore folder conflicts with an existing phone file.");
                                    if (existing == null) _client.Session.CreateFolder(child);
                                    directories.Add(child);
                                }
                                parent = child;
                            }
                            _client.PushFile(local, remote, (done, total) => { ct.ThrowIfCancellationRequested(); progress?.Invoke(new("Preparing encrypted restore file", done, total)); });
                            if (!file.Sha256.Equals(_client.Session.GetSha256(remote), StringComparison.OrdinalIgnoreCase))
                                throw new ProtocolException("Transferred restore file failed native SHA-256 verification. Restore has not started.");
                        }
                        var deadline = DateTime.UtcNow.AddHours(3);
                        for (int i = 0; i < manifest.Modules.Length; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var module = manifest.Modules[i];
                            Request(228, PbWriter.Concat(PbWriter.Bytes(2, Selection([module])), PbWriter.Varint(3, 1),
                                PbWriter.Bytes(4, Encoding.UTF8.GetBytes(password)), PbWriter.Varint(5, i + 1 < manifest.Modules.Length ? 1UL : 0UL),
                                PbWriter.Varint(6, i == 0 ? 1UL : 0UL), PbWriter.String(7, remoteRoot)));
                            while (true)
                            {
                                var frame = NextReport(ct, deadline);
                                if (ModuleReport(frame) is not { } report || report.Operation != 2 || report.State != 2) continue;
                                if (report.Name != module.Name) throw new ProtocolException("The phone completed an unexpected restore module.");
                                break;
                            }
                            progress?.Invoke(new("Phone completed restore module", i + 1, manifest.Modules.Length));
                        }
                        while (true)
                        {
                            var frame = NextReport(ct, deadline);
                            if (frame.Type != 214) continue;
                            if (PbReader.GetVarint(frame.Body, 2, 1) != 2 || PbReader.GetVarint(frame.Body, 3, 1) != 2)
                                throw new ProtocolException("Native restore did not complete successfully.");
                            break;
                        }
                        // Cleanup is after native completion, never before restore consumes files.
                        try { Request(215); }
                        catch (Exception error) { PortLog.Warn("Restore completed, but phone cleanup was not acknowledged: " + error.Message); }
                    }
                    catch (OperationCanceledException)
                    {
                        if (active) { try { Request(237); } catch { } }
                        throw;
                    }
                    finally { if (active) BestEffortEnd(); }
                }
            }, ct);
        }
        finally { _events = null; _gate.Release(); }
    }

}
