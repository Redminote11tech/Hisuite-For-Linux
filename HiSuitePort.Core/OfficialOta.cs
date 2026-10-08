using System.Security.Cryptography;
using System.Text.Json;

namespace HiSuitePort.Core;

public sealed record OtaOfferedPackage(string VersionNumber, string VersionId, string Url);
public sealed record OfficialOtaOffer(string Model, string CurrentBuild, bool Rollback,
    OtaProxyTarget Target, OtaOfferedPackage[] Packages)
{ public CustomFirmwareQuery? CustomQuery { get; init; } }

/// <summary>Official offer selection, download and the same native-gated bundle workflow used by the CLI.</summary>
public static class OfficialOta
{
    public static string CacheRoot => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } cache && Path.IsPathRooted(cache)
            ? cache : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache"),
        "hisuite-port", "firmware");
    public static async Task<OfficialOtaOffer?> Query(HiSuiteClient client, bool rollback, CancellationToken ct = default)
    {
        var device = DeviceSummary.FromFields(client.DeviceInfo());
        var phone = OtaDeviceProfile.Collect(client, "Hisuite_14.0.0.370-Linux", "en-us");
        var installed = client.Session!.GetOtaInstalledVersions();
        var target = new OtaProxyTarget(device.Model, phone.CommonRules["VendorCountry"], phone.CommonRules["C_Version"], installed);
        var result = await OtaRecoveryCheck.CheckAsync(client.Session!, phone, target, ct, rollback: rollback);
        return SelectOffer(device.Model, device.Build, target, result, rollback);
    }

    internal static OfficialOtaOffer? SelectOffer(string model, string build, OtaProxyTarget installed,
        OtaRecoveryResult result, bool rollback)
    {
        if (result.Status != "0") throw new ProtocolException("Huawei could not authorize this update query (status " + result.Status + ").");
        if (result.VersionCount == 0 || result.AuthorizationEnvelope.Length == 0) return null;
        var approvals = OtaAuthorization.ReadApprovalSummary(result.AuthorizationEnvelope)
            .Where(a => a.Status == "0").ToArray();
        string[] families = [installed.Versions.Base.Split(' ')[0] + " ", model + "-CUST ", model + "-PRELOAD "];
        var packages = new List<OtaOfferedPackage>();
        foreach (string family in families)
        {
            var matches = new List<OtaOfferedPackage>();
            foreach (var row in result.VersionList.EnumerateArray())
            {
                string Value(string key) => row.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                string version = Value("versionNumber"), id = Value("versionId");
                if (!version.StartsWith(family, StringComparison.Ordinal) ||
                    !approvals.Any(a => a.VersionNumber == version && a.VersionId == id)) continue;
                matches.Add(new(version, id, SecureCdn(Value("url"))));
            }
            if (matches.Count != 1) throw new ProtocolException("Huawei did not offer one complete, unambiguous base/CUST/preload package set.");
            packages.Add(matches[0]);
        }
        var versions = new OtaInstalledVersions(packages[0].VersionNumber, packages[1].VersionNumber, packages[2].VersionNumber);
        if (versions == installed.Versions) return null;
        var selected = installed with { Versions = versions };
        return new(model, build, rollback, selected, packages.ToArray());
    }

    internal static string SecureCdn(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Host is not ("update.dbankcdn.com" or "update.hicloud.com" or "updatessl.dbankcdn.com") ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort)
            throw new ProtocolException("Huawei offer contains an unexpected firmware CDN URL.");
        return new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri;
    }

    public static async Task<string> Download(OfficialOtaOffer offer, string cacheRoot,
        Action<OtaProgress>? progress = null, CancellationToken ct = default)
    {
        // A manifest-bound directory prevents packages with the same filename from mixing across offers.
        string key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(offer.Packages))))[..24];
        string directory = Path.Combine(cacheRoot, key);
        Directory.CreateDirectory(directory);
        var files = new List<OtaBundlePackage>();
        foreach (var package in offer.Packages)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(new("Checking " + package.VersionNumber));
            var info = await Firmware.InspectAsync(SecureCdn(package.Url), ct);
            string name = info.PackageName ?? "";
            if (Path.GetFileName(name) != name || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                name.Contains('\\') || info.Size <= 0 || info.Sha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit))
                throw new ProtocolException("Official package is missing a valid filename, length or SHA-256.");
            string path = Path.Combine(directory, name);
            if (files.Any(f => Path.GetFileName(f.Path).Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ProtocolException("Official packages have duplicate filenames.");
            if (!File.Exists(path) || !await Matches(path, info.Size, hash, ct))
            {
                await Firmware.DownloadPackageAsync(SecureCdn(info.PackageUrl ?? ""), path,
                    (done, total) => progress?.Invoke(new("Downloading " + name, done, total)), ct);
            }
            if (!await Matches(path, info.Size, hash, ct)) throw new ProtocolException("Official package size or SHA-256 does not match.");
            if (OtaAuthorization.ReadTarget(path).VersionNumber != package.VersionNumber)
                throw new ProtocolException("Package VERSION.mbn differs from Huawei's selected offer.");
            files.Add(new(path, info.Size, hash, package.VersionId));
        }
        var plan = new OtaBundlePlan(offer.Model, offer.CurrentBuild, files.ToArray(), offer.Target, offer.Rollback) { CustomQuery = offer.CustomQuery };
        string planPath = Path.Combine(directory, "install-plan.json");
        await File.WriteAllTextAsync(planPath, JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true }), ct);
        return planPath;
    }

    private static async Task<bool> Matches(string path, long size, string hash, CancellationToken ct)
    {
        if (new FileInfo(path).Length != size) return false;
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).Equals(hash, StringComparison.OrdinalIgnoreCase);
    }
}
