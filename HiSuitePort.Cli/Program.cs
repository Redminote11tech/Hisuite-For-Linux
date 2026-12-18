using HiSuitePort.Core;

static string ReadBackupPassword()
{
    Console.Write("Backup password: ");
    if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
    var value = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return value.ToString(); }
        if (key.Key == ConsoleKey.Escape) throw new OperationCanceledException("Password entry cancelled.");
        if (key.Key == ConsoleKey.Backspace) { if (value.Length > 0) value.Length--; }
        else if (!char.IsControl(key.KeyChar) && value.Length < 33) value.Append(key.KeyChar);
    }
}

static Action<OtaProgress> NativeProgress()
{
    var watch = System.Diagnostics.Stopwatch.StartNew(); string step = "";
    return progress =>
    {
        if (progress.Step == step && progress.Done != progress.Total && watch.ElapsedMilliseconds < 250) return;
        step = progress.Step; watch.Restart(); Console.WriteLine($"{progress.Step}: {progress.Done}/{progress.Total}");
    };
}

if (args.Length == 0)
{
    Console.WriteLine("usage: huiteport doctor                          — diagnose USB/adb/agent/forward\n" +
                      "                 huiteport archive-search <model> [version] [CUST] — fresh base listings\n" +
                      "                 huiteport archive-base <url> <exact-version> <dir> [--keep-zip] — PC only\n" +
                      "                 huiteport search <model>            — both firmware databases\n" +
                      "                 huiteport verify <url>              — resolve package + approval\n" +
                      "                 huiteport download <url> [dir]      — download + hash check\n" +
                      "                 huiteport [-s SERIAL] info <code>\n" +
                      "                 huiteport push <code> <local> <remote>\n" +
                      "                 huiteport pull <code> <remote> <local>\n" +
                      "                 huiteport ota <code> <local.zip|.app> [--rollback] [--dry]\n" +
                      "                 huiteport extract <UPDATE.APP> [outdir]\n" +
                      "                 huiteport scan <seedUrl> [startV] [count]");
    return 1;
}

string? serial = null, capture = null;
var rest = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] is "-s" or "--serial" && i + 1 < args.Length) serial = args[++i];
    else if (args[i] is "-c" or "--capture" && i + 1 < args.Length) capture = args[++i];
    else rest.Add(args[i]);
}

if (rest.FirstOrDefault() is "--help" or "-h" or "help")
{
    Console.WriteLine("usage: huiteport doctor                          — diagnose USB/adb/agent/forward\n" +
                      "                 huiteport archive-search <model> [version] [CUST] — fresh base listings\n" +
                      "                 huiteport archive-base <url> <exact-version> <dir> [--keep-zip] — PC only\n" +
                      "                 huiteport search <model>            — both firmware databases\n" +
                      "                 huiteport verify <url>              — resolve package + approval\n" +
                      "                 huiteport download <url> [dir]      — download + hash check\n" +
                      "                 huiteport [-s SERIAL] info <code>   — needs the phone (8-digit code)\n" +
                      "                 huiteport push <code> <local> <remote>\n" +
                      "                 huiteport pull <code> <remote> <local>\n" +
                      "                 huiteport ota <code> <local.zip|.app> [--rollback] [--dry]\n" +
                      "                 huiteport extract <UPDATE.APP> [outdir]\n" +
                      "                 huiteport scan <seedUrl> [startV] [count]\n\n" +
                      "no phone in adb? run: huiteport doctor");
    return 0;
}

// doctor/search/verify/download/inspect/scan/extract are pure local/HTTP — the rest need the phone
var phoneFree = rest.FirstOrDefault() is
    "archive-search" or "archive-base" or "doctor" or "search" or "fw" or "verify" or "download" or "inspect" or "scan" or "extract";
var needsDevice = !phoneFree;

static (int Code, string Out, string Err) RunTool(string file, string args)
{
    return AdbProcess.Run(new System.Diagnostics.ProcessStartInfo(file, args));
}

Transport? t = null;
HiSuiteClient cl = null!;
try
{
    FirmwareNetwork.Load();
    int minimum = rest.FirstOrDefault() switch
    {
        "doctor" => 1,
        "push" or "pull" => 4,
        "ota" => 3,
        "archive-search" => 2,
        "archive-base" => 4,
        "search" or "fw" or "verify" or "download" or "inspect" or "scan" or "extract" or
        "session" or "info" or "sms" or "contacts" or "apps" or "debug-apps" or "media" or "shot" or "identity" => 2,
        _ => throw new ArgumentException("Unknown command. Run huiteport --help."),
    };
    if (rest.Count < minimum) throw new ArgumentException("Missing arguments. Run huiteport --help.");
    if (needsDevice && rest[0] != "session")
    {
        // inside the try: a missing phone must print the error, not abort
        t = Transport.ConnectForwarded(serial, capture);
        cl = new HiSuiteClient(t, serial);
    }
    switch (rest.FirstOrDefault())
    {
      case "session":
      {
          string? code = rest[1] == "-" ? null : rest[1];
          while (true)
          {
              if (code == null)
              {
                  Console.WriteLine("Enter the current 8-digit HiSuite code (or quit):");
                  code = await Console.In.ReadLineAsync();
                  if (code == null || code.Trim() == "quit") return 0;
              }
              code = code.Trim();
              if (code.Length != 8 || code.Any(c => c < '0' || c > '9'))
              { Console.WriteLine("Expected eight digits."); code = null; continue; }
              t = Transport.ConnectForwarded(serial, capture);
              cl = new HiSuiteClient(t, serial);
              try { cl.Connect(code); break; }
              catch (AuthRejected)
              {
                  t.Dispose();
                  t = null;
                  cl = null!;
                  code = null;
                  Console.WriteLine("Code rejected. The phone agent has not been restarted.");
              }
          }
          StagedOtaBundle? stagedOta = null;
          OtaRecoveryResult? recoveryQuery = null;
          using var desktopState = Transport.Connect(t!.Host, t.Port, isHdc: t.IsHdc);
          var desktopSession = cl.AttachDesktopState(desktopState);
          using var stop = new CancellationTokenSource();
          var heartbeat = Task.Run(async () =>
          {
              try
              {
                  while (!stop.IsCancellationRequested)
                  {
                      await Task.Delay(5000, stop.Token);
                      desktopSession.Heartbeat();
                      cl.Session!.MaintainPushChannel();
                  }
              }
              catch (OperationCanceledException) { }
              catch (Exception e) { Console.Error.WriteLine("heartbeat failed: " + e.Message); stop.Cancel(); }
          });
          Console.WriteLine("Persistent session ready. Commands: info, files <shared-storage-path>, backup-modules, backup, restore <backup-directory>, ota-info, ota-versions, ota-check [profile.json], ota-target-check <target.json>, ota-custom-check <selection.json>, ota-recovery-check <target.json>, ota-recovery-current, ota-rollback-current, ota-recovery-authorize <target.json>, ota-recovery-details, ota-recovery-export <file.json>, ota-recovery-save, ota-recovery-save-target <target.json>, hmos-rollback, apps, contacts, sms, images, videos, ping, ota-authorize <plan.json>, ota-stage <plan.json>, ota-install, quit. Listings print counts only.");
          try
          {
              while (!stop.IsCancellationRequested)
              {
                  string? command = await Console.In.ReadLineAsync(stop.Token);
                  if (command == null || command.Trim() == "quit") break;
                  try
                  {
                      switch (command.Trim())
                      {
                          case "ping": desktopSession.Heartbeat(); Console.WriteLine("heartbeat OK"); break;
                          case "hmos-rollback":
                              var rb = cl.RequestHmosRollback();
                              if (rb.ReplyType == ProtocolConsts.CmdHmosRollbackReport)
                                  Console.WriteLine($"HMOSRollbackReport (635): code={rb.Code} message={rb.Message}");
                              else
                                  Console.WriteLine($"HMOSRollbackRequest (634) reply: type={rb.ReplyType} ({rb.RawBody.Length} bytes)");
                              break;
                          case "info":
                              var info = DeviceSummary.FromFields(cl.DeviceInfo());
                              foreach (var item in info.Details().Where(x => x.Value.Length > 0))
                                  Console.WriteLine($"{item.Label}: {item.Value}");
                              break;
                          case "ota-versions":
                              var versions = cl.Session!.GetOtaInstalledVersions();
                              Console.WriteLine($"Base: {versions.Base}\nCUST: {versions.Cust}\nPreload: {versions.Preload}");
                              break;
                          case "ota-info":
                              recoveryQuery = null; // This command rotates native authorization tokens.
                              string udid = cl.Session!.GetOriginalUdid();
                              var pki = cl.Session!.GetOtaPki();
                              Console.WriteLine($"OTA original UDID present={udid.Length > 0}; PKI keyAttestation bytes={pki.KeyAttestation.Length}, deviceCertificate bytes={pki.DeviceCertificate.Length}");
                              foreach (bool protectedParams in new[] { false, true })
                              {
                                  var auth = cl.Session!.GetUpdateAuthInfo(protectedParams);
                                  Console.WriteLine($"OTA identity protected={protectedParams}: status={auth.Status}, deviceId present={auth.DeviceId.Length > 0}, token present={auth.UpdateToken.Length > 0}");
                              }
                              string updateParams = cl.Session!.GetUpdateParams4();
                              Console.WriteLine($"OTA params4 present={updateParams.Length > 0}");
                              var cert = cl.Session!.GetDeviceCert();
                              Console.WriteLine($"OTA certificate: data={cert.Data.Length}, signCert={cert.SignCert.Length}, signature={cert.Signature.Length}");
                              break;
                          case "apps": Console.WriteLine($"apps: {cl.Session!.GetApps().Count}"); break;
                          case "contacts": Console.WriteLine($"contacts: {cl.Session!.GetAllContacts().Count}"); break;
                          case "backup-modules":
                              foreach (var module in await cl.Backup.Query(stop.Token))
                                  Console.WriteLine($"{module.Name}: {(module.Supported ? "supported" : "unavailable")}, {module.Count} items, {module.Size} bytes");
                              break;
                          case "backup":
                              Console.WriteLine("Destination parent folder:");
                              string destination = await Console.In.ReadLineAsync(stop.Token) ?? throw new OperationCanceledException();
                              Console.WriteLine("Module names, separated by commas (use backup-modules to list):");
                              string[] names = (await Console.In.ReadLineAsync(stop.Token) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                              string backupPassword = ReadBackupPassword();
                              try
                              {
                                  _ = await cl.Backup.Query(stop.Token);
                                  var saved = await cl.Backup.Save(names, destination, backupPassword, progress: NativeProgress(), ct: stop.Token);
                                  Console.WriteLine($"Backup completed and verified: {saved.Directory}. Phone cleanup acknowledged: {saved.PhoneCleanupAcknowledged}.");
                              }
                              finally { backupPassword = ""; }
                              break;
                          case "sms": Console.WriteLine($"messages: {cl.Session!.GetSms().Count}"); break;
                          case "images": Console.WriteLine($"images: {cl.Session!.List(Media.Images).Items.Count}"); break;
                          case "videos": Console.WriteLine($"videos: {cl.Session!.List(Media.Video).Items.Count}"); break;
                          case "ota-recovery-details":
                              if (recoveryQuery == null) throw new ProtocolException("Run a recovery query first.");
                              foreach (var approval in OtaAuthorization.ReadApprovalSummary(recoveryQuery.AuthorizationEnvelope))
                                  Console.WriteLine($"Unverified authorization entry: version={approval.VersionNumber}; id={approval.VersionId}; status={approval.Status}");
                              break;
                          case "ota-recovery-save":
                              if (recoveryQuery == null) throw new ProtocolException("Run a recovery query first.");
                              var (saveStatus, saveDirectory) = cl.ModuleRomDir(ProtocolConsts.RomDirOta, 0);
                              if (saveStatus != 1 || string.IsNullOrWhiteSpace(saveDirectory))
                                  throw new ProtocolException("Phone refused its OTA directory.");
                              OtaRecoveryCheck.VerifyAndSave(cl.Session!, recoveryQuery, saveDirectory);
                              Console.WriteLine("Exact-package recovery authorization accepted by native verifier. No firmware transfer or reboot.");
                              break;
                          case "ota-install":
                              recoveryQuery = null;
                              if (stagedOta == null) throw new InvalidOperationException("Stage and verify an OTA bundle first.");
                              await OtaBundle.Install(cl, stagedOta);
                              stagedOta = null;
                              break;
                          default:
                              if (command.Trim().StartsWith("files ", StringComparison.Ordinal))
                              {
                                  foreach (var entry in cl.Session!.ListFiles(command.Trim()[6..]))
                                      Console.WriteLine($"{(entry.IsDirectory ? "directory" : "file")} {entry.Name} {entry.Size} bytes");
                              }
                              else if (command.Trim().StartsWith("restore ", StringComparison.Ordinal))
                              {
                                  string directory = command.Trim()[8..];
                                  var manifest = NativeBackupArchive.Verify(directory, stop.Token);
                                  Console.WriteLine($"Restore {manifest.Modules.Length} modules from {manifest.Model}? Existing phone data may be replaced. Type RESTORE to proceed:");
                                  if (await Console.In.ReadLineAsync(stop.Token) != "RESTORE") break;
                                  string restorePassword = ReadBackupPassword();
                                  try { await cl.Backup.Restore(directory, restorePassword, NativeProgress(), stop.Token); Console.WriteLine("Native restore completed."); }
                                  finally { restorePassword = ""; }
                              }
                              else if (command.Trim() == "ota-check" || command.Trim().StartsWith("ota-check ", StringComparison.Ordinal) ||
                                  command.Trim().StartsWith("ota-target-check ", StringComparison.Ordinal))
                              {
                                  var target = command.Trim().StartsWith("ota-target-check ", StringComparison.Ordinal)
                                      ? OtaProxyTarget.Parse(await File.ReadAllTextAsync(command.Trim()[17..].Trim())) : null;
                                  var profile = command.Trim() == "ota-check" || target != null
                                      ? OtaDeviceProfile.Collect(cl, "Hisuite_14.0.0.370-Linux", "en-us")
                                      : System.Text.Json.JsonSerializer.Deserialize<OtaCheckProfile>(
                                      await File.ReadAllTextAsync(command.Trim()[10..].Trim()))
                                      ?? throw new ProtocolException("Invalid OTA check profile.");
                                  Console.WriteLine($"Query profile: product={profile.CommonRules.GetValueOrDefault("DeviceName")} region={profile.CommonRules.GetValueOrDefault("VendorCountry")} board={profile.CommonRules.GetValueOrDefault("BoardID")} PLMN present={!string.IsNullOrEmpty(profile.CommonRules.GetValueOrDefault("PLMN"))}");
                                  recoveryQuery = null; // Normal queries obtain a fresh rotating native token too.
                                  var result = await OtaUpdateCheck.CheckAsync(cl.Session!, profile, target: target);
                                  Console.WriteLine($"Update check status={result.Status}; offered components={result.Components.Count}; authorization present={result.AuthorizationEnvelope.Length > 0} (not verified or saved)");
                                  Console.WriteLine("Response fields: " + string.Join(", ", result.ResponseFields));
                                  foreach (var package in result.PackageResults)
                                      Console.WriteLine($"package type={package.PackageType} status={package.Status} checkEnd={package.CheckEnd}");
                                  foreach (var component in result.Components)
                                      Console.WriteLine($"type={component.PackageType} status={component.Status} id={component.VersionId} version={component.Version} url={component.Url}");
                              }
                              else if (command.Trim().StartsWith("ota-custom-check ", StringComparison.Ordinal))
                              {
                                  string json = await File.ReadAllTextAsync(command.Trim()[17..].Trim());
                                  if (json.Length > 65536) throw new ProtocolException("Custom selection exceeds the size limit.");
                                  var selection = System.Text.Json.JsonSerializer.Deserialize<CustomFirmwareQuery>(json)
                                      ?? throw new ProtocolException("Invalid custom firmware selection.");
                                  recoveryQuery = null; stagedOta = null;
                                  var offer = await CustomFirmware.Query(cl, selection);
                                  Console.WriteLine("Custom package set accepted by the native verifier. No firmware transfer or reboot.");
                                  foreach (var package in offer.Packages) Console.WriteLine($"id={package.VersionId} version={package.VersionNumber}");
                              }
                              else if (command.Trim().StartsWith("ota-recovery-export ", StringComparison.Ordinal))
                              {
                                  if (recoveryQuery == null || recoveryQuery.VersionList.ValueKind != System.Text.Json.JsonValueKind.Array)
                                      throw new ProtocolException("Run a recovery query with package metadata first.");
                                  await File.WriteAllTextAsync(command.Trim()[20..].Trim(), System.Text.Json.JsonSerializer.Serialize(
                                      new { versionList = recoveryQuery.VersionList }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                                  Console.WriteLine("Firmware version-list metadata exported; authorization and device tokens excluded.");
                              }
                              else if (command.Trim().StartsWith("ota-recovery-save-target ", StringComparison.Ordinal))
                              {
                                  if (recoveryQuery == null) throw new ProtocolException("Run a recovery query first.");
                                  var selected = OtaProxyTarget.Parse(await File.ReadAllTextAsync(command.Trim()[25..].Trim()));
                                  var (status, directory) = cl.ModuleRomDir(ProtocolConsts.RomDirOta, 0);
                                  if (status != 1 || string.IsNullOrWhiteSpace(directory))
                                      throw new ProtocolException("Phone refused its OTA directory.");
                                  OtaRecoveryCheck.VerifyAndSave(cl.Session!, recoveryQuery, directory, selected);
                                  Console.WriteLine("Selected server-offered authorization accepted by native verifier. No firmware transfer or reboot.");
                              }
                              else if (command.Trim() == "ota-recovery-current" || command.Trim() == "ota-rollback-current" || command.Trim().StartsWith("ota-recovery-check ", StringComparison.Ordinal) ||
                                       command.Trim().StartsWith("ota-recovery-authorize ", StringComparison.Ordinal))
                              {
                                  recoveryQuery = null;
                                  int separator = command.Trim().IndexOf(' ');
                                  var profile = OtaDeviceProfile.Collect(cl, "Hisuite_14.0.0.370-Linux", "en-us");
                                  bool rollback = command.Trim() == "ota-rollback-current";
                                  var target = command.Trim() is "ota-recovery-current" or "ota-rollback-current"
                                      ? new OtaProxyTarget(profile.CommonRules["DeviceName"], profile.CommonRules["VendorCountry"],
                                          profile.CommonRules["C_Version"], cl.Session!.GetOtaInstalledVersions())
                                      : OtaProxyTarget.Parse(await File.ReadAllTextAsync(command.Trim()[(separator + 1)..].Trim()));
                                  Console.WriteLine($"Recovery query: product={target.DeviceName} region={target.VendorCountry} action={(rollback ? "rollback" : "recovery")}; own phone identity/PKI");
                                  var result = await OtaRecoveryCheck.CheckAsync(cl.Session!, profile, target, rollback: rollback);
                                  recoveryQuery = result;
                                  Console.WriteLine($"Recovery query status={result.Status}; version entries={result.VersionCount}; authorization present={result.AuthorizationEnvelope.Length > 0} (unverified)");
                                  Console.WriteLine("Response fields: " + string.Join(", ", result.ResponseFields));
                                  foreach (string check in result.CheckResults) Console.WriteLine("BL check: " + check);
                                  if (result.AuthorizationEnvelope.Length > 0)
                                      foreach (var approval in OtaAuthorization.ReadApprovalSummary(result.AuthorizationEnvelope))
                                          Console.WriteLine($"Unverified authorization entry: version={approval.VersionNumber}; id={approval.VersionId}; status={approval.Status}");
                                  if (command.Trim().StartsWith("ota-recovery-authorize ", StringComparison.Ordinal))
                                  {
                                      if (result.AuthorizationEnvelope.Length == 0)
                                          throw new ProtocolException("Huawei returned no authorization; nothing provisioned.");
                                      var (status, directory) = cl.ModuleRomDir(ProtocolConsts.RomDirOta, 0);
                                      if (status != 1 || string.IsNullOrWhiteSpace(directory))
                                          throw new ProtocolException("Phone refused its OTA directory.");
                                      OtaRecoveryCheck.VerifyAndSave(cl.Session!, result, directory);
                                      Console.WriteLine("Recovery authorization accepted by the phone's native verifier. No firmware transferred or recovery requested.");
                                  }
                              }
                              else if (command.Trim().StartsWith("ota-authorize ", StringComparison.Ordinal))
                              {
                                  recoveryQuery = null;
                                  await OtaBundle.Authorize(cl, command.Trim()[14..].Trim());
                              }
                              else if (command.Trim().StartsWith("ota-stage ", StringComparison.Ordinal))
                              {
                                  recoveryQuery = null;
                                  stagedOta = null;
                                  stagedOta = await OtaBundle.Stage(cl, command.Trim()[10..].Trim(), fullReadBackVerification: PortSettings.Load().FullReadBackVerification);
                                  Console.WriteLine("OTA bundle staged and read-back hashes verified. Ready for ota-install.");
                              }
                              else Console.WriteLine("Unknown command.");
                              break;
                      }
                  }
                  catch (Exception e) { Console.Error.WriteLine($"{command}: {e.GetType().Name}: {e.Message}"); }
              }
          }
          catch (OperationCanceledException) { }
          finally { stop.Cancel(); await heartbeat; }
          break;
      }
      case "doctor":
      {
          // 1. USB level — is the phone enumerated at all?
          Console.WriteLine("== 1. USB ==");
          string lsusb = ""; int uc = 1;
          try { (uc, lsusb, _) = RunTool("lsusb", ""); }
          catch { Console.WriteLine("lsusb unavailable (install usbutils)"); }
          var huaweiLines = lsusb.Split('\n')
              .Where(l => l.Contains("12d1:", StringComparison.OrdinalIgnoreCase)).ToList();
          if (uc != 0) Console.WriteLine("lsusb unavailable");
          else if (huaweiLines.Count == 0)
          {
              Console.WriteLine("no Huawei (12d1) device enumerated — the phone is not reaching the PC:");
              Console.WriteLine("  · try another cable/port (data cable, not charge-only)");
              Console.WriteLine("  · unlock the phone screen and replug");
              Console.WriteLine(lsusb.Trim());
          }
          else
          {
              foreach (var l in huaweiLines) Console.WriteLine("  " + l.Trim());
              // PID meanings: 107d = HiSuite/HDB mode, 107e = HDB+ADB
              var pid = huaweiLines[0].Split(new[] { "ID " }, StringSplitOptions.None)
                  .Last().Split(':')[1].Trim().Split(' ')[0].ToLowerInvariant();
              if (pid == "107d") Console.WriteLine(
                  "  → PID 107d = HiSuite (HDB) USB mode. HDB is Huawei's own protocol — " +
                  "Windows HiSuite speaks it, Linux adb does NOT. That's why nothing shows in adb.");
              else if (pid == "107e") Console.WriteLine(
                  "  → PID 107e = HDB+ADB composite — adb should appear once authorized");
          }

          // 2. adb level
          Console.WriteLine("== 2. adb ==");
          var (_, devOut, devErr) = RunTool("adb", "devices -l");
          Console.WriteLine(devOut.Trim());
          if (devErr.Trim().Length > 0) Console.WriteLine("adb stderr: " + devErr.Trim());
          var rows = devOut.Split('\n').Skip(1)
              .Where(l => l.Trim().Length > 0).ToList();
          string? adbSerial = null, state = null;
          foreach (var r in rows)
          {
              var parts = r.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
              if (parts.Length >= 2 && !r.StartsWith('*') && (serial == null || parts[0] == serial))
              { adbSerial = parts[0]; state = parts[1]; if (serial != null) break; }
          }
          if (state == "device") Console.WriteLine($"adb: device {adbSerial} ready ✓");
          else if (state == "unauthorized") Console.WriteLine(
              "adb: UNAUTHORIZED — accept the 'Allow USB debugging' prompt on the phone screen");
          else if (state is "offline" or "recovery" or "sideload")
              Console.WriteLine($"adb: device state = {state}");
          else if (huaweiLines.Count > 0)
          {
              Console.WriteLine("adb: phone IS on USB but adb sees nothing — one of:");
              Console.WriteLine("  · USB mode is 'Charge only' or 'PC assistant (HiSuite/HDB)' — HDB is a " +
                                "Huawei-only protocol Linux adb cannot see. Switch the USB mode to " +
                                "'Transfer files' (notification shade) and enable USB debugging:");
              Console.WriteLine("    Settings → System & updates → Developer options → USB debugging ON");
              Console.WriteLine("  · missing udev permission — run:");
              Console.WriteLine("    sudo tee /etc/udev/rules.d/51-huawei.rules <<< 'SUBSYSTEM==\"usb\", ATTR{idVendor}==\"12d1\", MODE=\"0666\"'");
              Console.WriteLine("    sudo udevadm control --reload-rules && sudo udevadm trigger   (then replug)");
          }
          else Console.WriteLine("adb: no devices");

          // 3. agent on the phone
          if (state == "device")
          {
              Console.WriteLine("== 3. HiSuite agent ==");
              var (_, pmOut, pmErr) = RunTool("adb",
                  $"-s {adbSerial} shell pm path {AgentDeploy.Package}");
              Console.WriteLine(pmOut.Trim().Length > 0
                  ? "agent installed ✓\n  " + pmOut.Trim().Replace("\n", "\n  ")
                  : $"agent NOT installed ({pmErr.Trim()}) — the port auto-installs it on connect");
          }

          // 4. forward + agent listener probe
          if (state == "device")
          {
              Console.WriteLine("== 4. agent listener (tcp 9987 via adb forward) ==");
              try
              {
                  int port = Transport.EstablishForward(adbSerial);
                  try
                  {
                      bool ready = AgentDeploy.ProbeListener(port);
                      Console.WriteLine(ready
                          ? $"forward tcp:{port} → HiSuite protocol answers ✓"
                          : "HiSuite agent did not answer. Open the agent on the phone and retry.");
                  }
                  finally { Transport.RemoveForward(adbSerial, port); }
              }
              catch (Exception e) { Console.WriteLine("forward failed: " + e.Message); }
          }

          Console.WriteLine("== summary ==");
          Console.WriteLine(state == "device"
              ? "device is adb-ready — next: huiteport -s " + (adbSerial ?? "") + " info <8-digit code>"
              : "fix the phone-side step indicated above, then rerun: huiteport doctor");
          break;
      }
      case "archive-search":
      {
          var search = await LocalFirmwareArchive.SearchDetailed(rest[1], rest.Count > 2 ? rest[2] : "", rest.Count > 3 ? rest[3] : "");
          var matches = search.Packages;
          if (matches.Length == 0) Console.WriteLine(search.ModelListed
              ? "Model listed, but no base package matches these version/region filters. Check the filters or supply an exact Huawei CDN URL."
              : "Model absent from the current public catalogues. No phone connection is needed. An exact Huawei CDN URL is required if available.");
          foreach (var p in matches)
              Console.WriteLine($"{p.Version} ({p.Model}, {p.Region})\n    {p.Url}");
          break;
      }
      case "archive-base":
      {
          long tick = 0;
          var result = await LocalFirmwareArchive.DownloadBase(new(rest[2], rest[1], "", ""), Path.GetFullPath(rest[3]),
              rest.Contains("--keep-zip"), p =>
              {
                  long now = System.Diagnostics.Stopwatch.GetTimestamp();
                  if (p.Done != p.Total && now - tick < System.Diagnostics.Stopwatch.Frequency / 4) return;
                  tick = now; Console.WriteLine($"{p.Step}: {p.Done}/{p.Total}");
              });
          Console.WriteLine("Computer only: " + result.UpdateApps.Single());
          break;
      }
      case "search" or "fw":
      {
          string model = rest[1];
          var cache = Path.Combine(Environment.GetFolderPath(
              Environment.SpecialFolder.UserProfile), ".local", "share", "hisuite-port");
          Directory.CreateDirectory(cache);
          var team = await FirmwareSearch.SearchAsync(model,
              Path.Combine(cache, "firmwards.hash"), log: Console.WriteLine);
          var user = await UserSubmissions.SearchAsync(model,
              Path.Combine(cache, "usersub_firmwards.hash"), log: Console.WriteLine);
          foreach (var r in team)
              Console.WriteLine($"[Team MT] {r.BuildName}  ({r.ModelCust})\n    {r.FilelistUrl}");
          foreach (var r in user)
              foreach (var p in r.Packages)
                  Console.WriteLine($"[User] {r.CustVendor} — {p.Name}  ({r.Model})\n    {p.FilelistUrl}");
          Console.WriteLine($"{team.Count} archive + {user.Count} user-submitted build(s)");
          break;
      }
      case "verify":
      {
          var info = await Firmware.InspectAsync(rest[1]);
          Console.WriteLine($"package: {info.PackageUrl}");
          Console.WriteLine($"versionID: {info.VersionId}");
          Console.WriteLine($"size: {info.Size}   md5: {info.Md5}   sha256: {info.Sha256}");
          if (info.VersionId != null)
          {
              var asm = typeof(Firmware).Assembly;
              using var s = asm.GetManifestResourceStream(
                  "HiSuitePort.Core.templates.romapprovedjson.json");
              using var rd = new StreamReader(s!);
              bool approved = await Firmware.ApprovedForInstallationAsync(info.VersionId, rd.ReadToEnd());
              Console.WriteLine(approved ? "approval: APPROVED" :
                  "catalogue check: NOT approved; device-specific signed authorization is required before installation");
          }
          else Console.WriteLine("catalogue check: N/A (no numeric version ID); device-specific signed authorization is still required");
          break;
      }
      case "download":
      {
          var info = await Firmware.InspectAsync(rest[1]);
          if (info.PackageUrl == null) throw new ProtocolException("could not resolve the package URL");
          string dir = Path.GetFullPath(rest.Count > 2 ? rest[2]
              : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/Downloads");
          Directory.CreateDirectory(dir);
          string dest = Path.Combine(dir, info.PackageUrl.Split('/').Last());
          Console.WriteLine($"downloading {info.PackageUrl} → {dest}");
          await Firmware.DownloadPackageAsync(info.PackageUrl, dest,
              (d, t2) => Console.Write($"\r  {d}/{t2} B   "));
          var (ok, md5, sha) = await PackageVerify.VerifyAsync(dest, info.Md5, info.Sha256);
          Console.WriteLine($"\nintegrity: {(ok ? "MATCH ✓" : "MISMATCH ✗ — do not install")} (md5 {md5}, sha256 {sha})");
          if (!ok) return 5;
          Console.WriteLine($"install with: huiteport ota <code> \"{dest}\"");
          break;
      }
      case "inspect":
      {
          // pure HTTP — no phone connection needed
          var info = await Firmware.InspectAsync(rest[1]);
          Console.WriteLine($"package: {info.PackageUrl}");
          Console.WriteLine($"versionID: {info.VersionId}");
          Console.WriteLine($"size: {info.Size}");
          Console.WriteLine($"md5: {info.Md5}");
          Console.WriteLine($"sha256: {info.Sha256}");
          break;
      }
        case "scan":
        {
            // usage: huiteport scan <seedUrl> [startV] [count]
            string seed = rest[1];
            int startV = rest.Count > 2 && int.TryParse(rest[2], out int sv) ? sv : 0;
            int count = rest.Count > 3 && int.TryParse(rest[3], out int cn) ? cn : 500;
            var hits = await FirmwareScan.ScanAsync(seed, startV, count,
                log: Console.WriteLine);
            foreach (var h in hits)
                Console.WriteLine($"v{h.VersionId}  {h.Size / 1048576.0,8:F0} MB  {h.Package}\n    {h.FilelistUrl}");
            break;
        }
        case "info":
        {
            cl.Connect(rest[1]);
            cl.Session!.Heartbeat();
            var info = cl.DeviceInfo();
            foreach (var (k, v) in info.OrderBy(kv => kv.Key))
                Console.WriteLine($"{k,4}  {v}");
            break;
        }
        case "push":
        {
            cl.Connect(rest[1]);
            cl.PushFile(Path.GetFullPath(rest[2]), rest[3],
                progress: (done, total) => Console.Write($"\r{done}/{total}"));
            Console.WriteLine($"\npushed {rest[2]} -> {rest[3]}");
            break;
        }
        case "pull":
        {
            cl.Connect(rest[1]);
            cl.PullFile(rest[2], Path.GetFullPath(rest[3]),
                progress: (done, total) => Console.Write($"\r{done}/{total}"));
            Console.WriteLine($"\npulled {rest[2]} -> {rest[3]}");
            break;
        }
        case "sms":
        {
            cl.Connect(rest[1]);
            var sms = cl.Session!.GetSms();
            Console.WriteLine($"{sms.Count} messages");
            foreach (var m in sms.OrderByDescending(m => m.Date).Take(30))
                Console.WriteLine($"{DateTimeOffset.FromUnixTimeMilliseconds(m.Date).LocalDateTime:yyyy-MM-dd HH:mm}  {m.Address,-20}  {m.Body}");
            break;
        }
        case "contacts":
        {
            cl.Connect(rest[1]);
            var contacts = cl.Session!.GetAllContacts();
            Console.WriteLine($"{contacts.Count} contacts");
            foreach (var c in contacts.Take(30))
                Console.WriteLine($"{c.Id,-10} {c.DisplayName,-30} {string.Join(", ", c.Phones)}");
            break;
        }
        case "apps":
        {
            cl.Connect(rest[1]);
            var apps = cl.Session!.GetApps();
            Console.WriteLine($"{apps.Count} apps");
            foreach (var a in apps.OrderBy(a => a.Label))
                Console.WriteLine($"{a.Label,-32} {a.Package,-42} {a.Version}");
            break;
        }
        case "debug-apps":
        {
            cl.Connect(rest[1]);
            var reply = cl.Session!.Request(38, expect: 39);
            Console.WriteLine($"reply type={reply.Type} bodyLen={reply.Body.Length}");
            Console.WriteLine("head: " + reply.Body[..Math.Min(160, reply.Body.Length)].ToHex());
            var r = new PbReader(reply.Body);
            int entry = 0;
            try
            {
                while (r.Next())
                {
                    if (r.FieldNumber == 2 && r.WireType == 2)
                    {
                        byte[] e = r.ReadBytes();
                        entry++;
                        if (entry <= 3 || entry % 50 == 0)
                            Console.WriteLine($"entry {entry}: {e.Length}B " + e[..Math.Min(24, e.Length)].ToHex());
                    }
                    else r.Skip();
                }
                Console.WriteLine($"parsed {entry} entries OK");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"parse failed after {entry} entries: {ex.Message}");
            }
            break;
        }
        case "media":
        {
            cl.Connect(rest[1]);
            int type = rest.Count > 2 && int.TryParse(rest[2], out int t2) ? t2 : Media.Images;
            var list = cl.Session!.List(type);
            Console.WriteLine($"type {list.MediaType}: {list.Items.Count} items, {list.Thumbs.Count} thumbnails");
            foreach (var i in list.Items.Take(10))
                Console.WriteLine($"  {i.Id,-12} {i.Title,-30} {i.Size,10} B  {i.Path}");
            foreach (var th in list.Thumbs.Take(3))
                Console.WriteLine($"  thumb: {th.MediaId} -> {th.ThumbPath}");
            break;
        }
        case "shot":
        {
            cl.Connect(rest[1]);
            byte[] jpeg = cl.Session!.ScreenshotJpeg();
            string outp = rest.Count > 2 ? rest[2] : "/tmp/huiteport_shot.jpg";
            File.WriteAllBytes(outp, jpeg);
            Console.WriteLine($"screenshot ({jpeg.Length} B) -> {outp}");
            break;
        }
        case "identity":
        {
            cl.Connect(rest[1]);
            var auth = cl.Session!.GetUpdateAuthInfo();
            Console.WriteLine($"453: status={auth.Status} deviceId={auth.DeviceId} token={auth.UpdateToken}");
            Console.WriteLine($"618: nonce={cl.Session!.GetRpmbNonce()}");
            var cert = cl.Session!.GetDeviceCert();
            Console.WriteLine($"620: pubkHash={cert.PubkHash} certLen={cert.SignCert.Length}");
            break;
        }
        case "extract":
        {
            // usage: huiteport extract <UPDATE.APP> [outdir] — fully local
            string appPath = Path.GetFullPath(rest[1]);
            var app = UpdateAppFile.Parse(appPath);
            Console.WriteLine($"{app.Entries.Count} entries, payload {app.PayloadSize / 1048576.0:F0} MB:");
            foreach (var e in app.Entries)
                Console.WriteLine($"  {e.Name,-24} {e.Size / 1048576.0,9:F1} MB");
            string outDir = Path.GetFullPath(rest.Count > 2
                ? rest[2]
                : Path.GetFileNameWithoutExtension(appPath) + "_extracted");
            int written = UpdateAppFile.ExtractAll(appPath, outDir,
                progress: (name, done, total) =>
                    Console.Write($"\r  extracting {name}: {done}/{total} B   "));
            Console.WriteLine($"\nextracted {written} images -> {outDir}");
            break;
        }
        case "ota":
        {
            // usage: huiteport [-s SERIAL] ota <code> <local.zip|.app> [--rollback] [--dry]
            // stock install chain: push to the agent's OTA dir -> cmd 451
            bool rollback = args.Contains("--rollback");
            bool dry = args.Contains("--dry");
            string local = Path.GetFullPath(rest[2]);
            var target = OtaAuthorization.ReadTarget(local);
            cl.Connect(rest[1]);
            cl.Session!.Heartbeat();
            if (local.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                Console.WriteLine("UpdateApp parse: " +
                    UpdateAppFile.Parse(local).Entries.Count + " chunks");
            var (directoryStatus, dir) = cl.ModuleRomDir(ProtocolConsts.RomDirOta, new FileInfo(local).Length);
            if (directoryStatus != 1 || string.IsNullOrWhiteSpace(dir))
                throw new ProtocolException($"The phone refused the update directory (status={directoryStatus}). Check available storage.");
            Console.WriteLine($"target dir: {dir}");
            string remote = $"{dir.TrimEnd('/')}/{Path.GetFileName(local)}";
            cl.PushFile(local, remote,
                progress: (done, total) => Console.Write($"\rpushing {Path.GetFileName(local)}: {done}/{total}"));
            Console.WriteLine($"\npushed {local} -> {remote}");
            if (dry) { Console.WriteLine("DRY RUN — no cmd 451, no reboot."); break; }
            var device = DeviceSummary.FromFields(cl.DeviceInfo());
            await OtaAuthorization.ProvisionAsync(cl.Session!, device.Model, new[] { target }, dir);
            var result = cl.OtaInstall(new[] { remote }, reboot: true, rollback: rollback);
            long status451 = (long)result["status"];
            Console.WriteLine($"cmd 451: {status451} — {ProtocolConsts.DescribeOta451(status451)}" +
                (rollback ? " (--hota_rollback_update)" : ""));
            break;
        }
        default:
            Console.WriteLine($"unknown command {rest.FirstOrDefault()}");
            return 1;
    }
}
catch (Exception e) when (e is ArgumentException or IOException or TimeoutException or System.ComponentModel.Win32Exception)
{ Console.Error.WriteLine(e.Message); return 1; }
catch (AuthRejected e) { Console.Error.WriteLine(e.Message); return 2; }
catch (HttpRequestException e) { Console.Error.WriteLine($"network: {e.Message}"); return 4; }
catch (ProtocolException e)
{
    Console.Error.WriteLine($"protocol error: {e.Message}");
    Console.Error.WriteLine("no phone connected? run: huiteport doctor   (or --help for usage)");
    return 3;
}
finally
{
    try { cl?.Session?.Disconnect(); } catch { }
    t?.Dispose();
}
return 0;
