using HiSuitePort.Core;
using System.Security.Cryptography;
using System.Text.Json;

namespace HiSuitePort.Core;

public sealed record OtaProgress(string Step, long? Done = null, long? Total = null);

public sealed record OtaBundlePlan(string Model, string CurrentBuild, OtaBundlePackage[] Packages, OtaProxyTarget? RecoveryOffer = null, bool Rollback = false)
{ public CustomFirmwareQuery? CustomQuery { get; init; } }
public sealed record OtaBundlePackage(string Path, long Size, string Sha256, string? VersionId = null);
public sealed record StagedOtaBundle(string Model, string CurrentBuild, string[] RemotePaths, OtaAuthorizationTarget[] Targets, string Directory, OtaProxyTarget? RecoveryOffer = null, bool Rollback = false)
{ public CustomFirmwareQuery? CustomQuery { get; init; } }

public static class OtaBundle
{
    public static async Task<StagedOtaBundle> Stage(HiSuiteClient client, string planPath, HttpClient? authorizationHttp = null, Action<OtaProgress>? progress = null, bool fullReadBackVerification = false)
    {
        var plan = JsonSerializer.Deserialize<OtaBundlePlan>(File.ReadAllText(planPath))
            ?? throw new ArgumentException("Invalid OTA plan.");
        CheckDevice(client, plan.Model, plan.CurrentBuild);
        RequireRecoveryOfferForRollback(plan.Rollback, plan.RecoveryOffer);
        if (plan.CustomQuery != null && plan.RecoveryOffer == null) throw new ProtocolException("Custom firmware requires an explicit approved package set.");
        if (plan.Packages is not { Length: > 0 } ||
            plan.Packages.Select(p => System.IO.Path.GetFileName(p.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Packages.Length)
            throw new ArgumentException("OTA packages must have unique names.");
        foreach (var package in plan.Packages)
        {
            if (!package.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || package.Sha256.Length != 64 ||
                !package.Sha256.All(Uri.IsHexDigit) || new FileInfo(package.Path).Length != package.Size)
                throw new ArgumentException("Invalid package size, filename or SHA-256.");
            using var file = File.OpenRead(package.Path);
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(file));
            if (!hash.Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Package SHA-256 mismatch: " + package.Path);
            Report(progress, "Local SHA-256 verified: " + System.IO.Path.GetFileName(package.Path));
        }
        var targets = plan.Packages.Select(p => OtaAuthorization.ReadTarget(p.Path, p.VersionId)).ToArray();
        if (plan.RecoveryOffer != null) ValidateRecoveryTargets(plan.RecoveryOffer, targets);
        var (status, directory) = client.ModuleRomDir(ProtocolConsts.RomDirOta, plan.Packages.Sum(p => p.Size));
        if (status != 1 || string.IsNullOrWhiteSpace(directory))
            throw new ProtocolException($"The phone refused the OTA directory (status={status}).");
        Report(progress, "Agent OTA directory: " + directory);
        await Provision(client, plan.Model, targets, directory, plan.RecoveryOffer, authorizationHttp, plan.Rollback, plan.CustomQuery);
        Report(progress, "Huawei authorization accepted and provisioned by the phone.");
        var paths = new List<string>();
        // Test the smallest package first, then stage the large files. Preserve install order below.
        foreach (var package in plan.Packages.OrderBy(p => p.Size))
        {
            string remote = directory.TrimEnd('/') + "/" + System.IO.Path.GetFileName(package.Path);
            long reportAt = 0;
            client.PushFile(package.Path, remote, (done, total) =>
            {
                if (done >= reportAt || done == total)
                {
                    progress?.Invoke(new("Transferring " + System.IO.Path.GetFileName(package.Path), done, total));
                    Report(null, $"Push {System.IO.Path.GetFileName(package.Path)}: {done}/{total}");
                    reportAt = done + 256L * 1024 * 1024;
                }
            });
            string? hash;
            if (!fullReadBackVerification)
            {
                Report(progress, "Hashing on the phone: " + remote);
                hash = client.Session!.GetSha256(remote);
                if (hash == null) hash = DeviceFileHash.GetAdbSha256(client.DeviceSerial, remote);
                if (hash == null)
                    throw new IOException("The phone could not hash the staged package. Enable full read-back verification in Settings and stage again. Installation is blocked.");
            }
            else
            {
                Report(progress, "Reading back for SHA-256: " + remote);
                using var sha = SHA256.Create();
                using var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
                long readReportAt = 0;
                long readBack = client.PullToStream(remote, sink, (done, total) =>
                {
                    if (done >= readReportAt || done == total)
                    {
                        progress?.Invoke(new("Reading back " + System.IO.Path.GetFileName(package.Path), done, total));
                        readReportAt = done + 16L * 1024 * 1024;
                    }
                });
                sink.FlushFinalBlock();
                hash = Convert.ToHexString(sha.Hash!);
                if (readBack != package.Size)
                    throw new IOException("Device package SHA-256 mismatch: " + remote);
            }
            if (!hash.Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Device package SHA-256 mismatch: " + remote);
            Report(progress, "Device SHA-256 verified: " + remote);
        }
        foreach (var package in plan.Packages)
            paths.Add(directory.TrimEnd('/') + "/" + System.IO.Path.GetFileName(package.Path));
        return new(plan.Model, plan.CurrentBuild, paths.ToArray(), targets, directory, plan.RecoveryOffer, plan.Rollback) { CustomQuery = plan.CustomQuery };
    }

    public static async Task Install(HiSuiteClient client, StagedOtaBundle staged, HttpClient? authorizationHttp = null, Action<OtaProgress>? progress = null)
    {
        CheckDevice(client, staged.Model, staged.CurrentBuild);
        // Refresh immediately before installation: another identity query can rotate the native token.
        await Provision(client, staged.Model, staged.Targets, staged.Directory, staged.RecoveryOffer, authorizationHttp, staged.Rollback, staged.CustomQuery);
        var response = client.OtaInstall(staged.RemotePaths, reboot: true, rollback: staged.Rollback);
        long status = (long)response["status"];
        Report(progress, $"cmd 451: {status} — {ProtocolConsts.DescribeOta451(status)}");
        if (status != 1) throw new ProtocolException("Phone refused the OTA install request.");
        Report(progress, "Recovery reboot requested. Installation success must be checked after reboot.");
    }

    public static async Task Authorize(HiSuiteClient client, string planPath, Action<OtaProgress>? progress = null)
    {
        var plan = JsonSerializer.Deserialize<OtaBundlePlan>(File.ReadAllText(planPath))
            ?? throw new ArgumentException("Invalid OTA plan.");
        CheckDevice(client, plan.Model, plan.CurrentBuild);
        RequireRecoveryOfferForRollback(plan.Rollback, plan.RecoveryOffer);
        if (plan.CustomQuery != null && plan.RecoveryOffer == null) throw new ProtocolException("Custom firmware requires an explicit approved package set.");
        var targets = plan.Packages.Select(p => OtaAuthorization.ReadTarget(p.Path, p.VersionId)).ToArray();
        if (plan.RecoveryOffer != null) ValidateRecoveryTargets(plan.RecoveryOffer, targets);
        var (status, directory) = client.ModuleRomDir(ProtocolConsts.RomDirOta, 0);
        if (status != 1 || string.IsNullOrWhiteSpace(directory))
            throw new ProtocolException("Phone refused its OTA directory.");
        await Provision(client, plan.Model, targets, directory, plan.RecoveryOffer, rollback: plan.Rollback, customQuery: plan.CustomQuery);
        Report(progress, "Huawei authorization accepted and provisioned. No firmware transferred or recovery requested.");
    }

    private static async Task Provision(HiSuiteClient client, string model,
        OtaAuthorizationTarget[] targets, string directory, OtaProxyTarget? offer, HttpClient? http = null, bool rollback = false, CustomFirmwareQuery? customQuery = null)
    {
        RequireRecoveryOfferForRollback(rollback, offer);
        if (customQuery != null && offer == null) throw new ProtocolException("Custom firmware requires an explicit approved package set.");
        if (offer == null)
        {
            await OtaAuthorization.ProvisionAsync(client.Session!, model, targets, directory, http: http);
            return;
        }
        ValidateRecoveryTargets(offer, targets);
        if (customQuery != null)
        {
            if (customQuery.Rollback != rollback) throw new ProtocolException("Custom rollback mode differs from the staged plan.");
            await CustomFirmware.Provision(client, customQuery, offer, targets, directory, http);
            return;
        }
        var phone = OtaDeviceProfile.Collect(client, "Hisuite_14.0.0.370-Linux", "en-us");
        offer.Apply(phone);
        // Stock recovery queries select using installed versions. The signed
        // response must independently authorize the explicitly selected offer.
        var installed = offer with { Versions = client.Session!.GetOtaInstalledVersions() };
        var result = await OtaRecoveryCheck.CheckAsync(client.Session!, phone, installed, http: http, rollback: rollback);
        if (rollback)
            OtaRecoveryCheck.VerifyRollbackAndSave(client.Session!, result, directory,
                selectedOffer: offer, packageTargets: targets);
        else
            OtaRecoveryCheck.VerifyAndSave(client.Session!, result, directory,
                selectedOffer: offer, packageTargets: targets);
    }

    private static void RequireRecoveryOfferForRollback(bool rollback, OtaProxyTarget? offer)
    {
        if (rollback && offer == null)
            throw new ProtocolException("Rollback requires an explicit official recovery offer; legacy authorization cannot authorize a downgrade.");
    }

    private static void ValidateRecoveryTargets(OtaProxyTarget offer, OtaAuthorizationTarget[] targets)
    {
        string[] selected = [offer.Versions.Base, offer.Versions.Cust, offer.Versions.Preload];
        if (targets.Length != 3 || selected.Distinct(StringComparer.Ordinal).Count() != 3 ||
            !targets.Select(t => t.VersionNumber).SequenceEqual(selected, StringComparer.Ordinal))
            throw new ProtocolException("OTA package versions/order do not match the selected recovery offer.");
        if (targets.Any(t => string.IsNullOrWhiteSpace(t.VersionId)))
            throw new ProtocolException("Official recovery packages require their exact Huawei version IDs.");
    }

    private static void Report(Action<OtaProgress>? progress, string message)
    {
        if (progress != null) progress(new(message));
        else Console.WriteLine(message);
    }

    private static void CheckDevice(HiSuiteClient client, string model, string build)
    {
        var device = DeviceSummary.FromFields(client.DeviceInfo());
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(build) || device.Model != model || device.Build != build)
            throw new ProtocolException($"OTA plan does not match the connected phone ({device.Model}, {device.Build}).");
    }
}
