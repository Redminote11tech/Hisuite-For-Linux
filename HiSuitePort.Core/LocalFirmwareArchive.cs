using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HiSuitePort.Core;

public sealed record LocalFirmwarePackage(string Version, string Url, string Model, string Region)
{
    public override string ToString() => $"{Version} · {Region}";
}

/// <summary>Public CDN archive downloads, including already-installed versions. No device/session or installation dependency.</summary>
public sealed record LocalFirmwareSearchResult(LocalFirmwarePackage[] Packages, bool ModelListed, int ListedPackages);

public static class LocalFirmwareArchive
{
    public static async Task<LocalFirmwarePackage[]> Search(string model, string version = "", string region = "",
        CancellationToken ct = default) => (await SearchDetailed(model, version, region, ct)).Packages;

    public static async Task<LocalFirmwareSearchResult> SearchDetailed(string model, string version = "", string region = "",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(model)) throw new ArgumentException("Enter the exact model, such as NOH-AN00 or P7-L10.");
        string cache = Path.Combine(OfficialOta.CacheRoot, "archive-catalogues");
        var users = await UserSubmissions.LoadAsync(Path.Combine(cache, "user.hash"), ct: ct, refresh: true);
        var entries = users.Where(r => r.Model.Equals(model.Trim(), StringComparison.OrdinalIgnoreCase))
            .SelectMany(r => r.Packages.Select(p => new LocalFirmwarePackage(p.Name, p.FilelistUrl, r.Model, r.CustVendor.Split(" - ")[0])));
        var legacy = await FirmwareSearch.SearchAsync(model, Path.Combine(cache, "archive.hash"), ct: ct, refresh: true);
        entries = entries.Concat(legacy.Select(r => new LocalFirmwarePackage(r.BuildName, r.FilelistUrl,
            r.ModelCust.Split(" - ")[0].Trim(), r.ModelCust.Split(" - ").Last().Trim())));
        return Filter(entries, model, version, region);
    }

    internal static LocalFirmwareSearchResult Filter(IEnumerable<LocalFirmwarePackage> entries, string model, string version, string region)
    {
        var listed = entries.Where(p => p.Model.Equals(model.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        var packages = listed.Where(p => IsBase(p.Version) && (version.Trim().Length == 0 || p.Version.Contains(version.Trim(), StringComparison.OrdinalIgnoreCase)) &&
            (region.Trim().Length == 0 || p.Region.Equals(region.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Distinct().OrderByDescending(p => p.Version, StringComparer.Ordinal).ToArray();
        return new(packages, listed.Length > 0, listed.Length);
    }

    internal static bool IsBase(string version)
    {
        if (version.Contains("-CUST", StringComparison.OrdinalIgnoreCase) || version.Contains("-PRELOAD", StringComparison.OrdinalIgnoreCase)) return false;
        return version.Contains("-LGRP", StringComparison.OrdinalIgnoreCase) ||
            System.Text.RegularExpressions.Regex.IsMatch(version, @"^[A-Z0-9]+-[A-Z0-9]+(?:V\d{3}R\d{3})?C\d{2,3}B\d{3}(?:$|[\s(])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    public static async Task<FirmwareArchiveResult> DownloadBase(LocalFirmwarePackage package, string destination,
        bool keepZip = false, Action<OtaProgress>? progress = null, CancellationToken ct = default)
    {
        if (!IsBase(package.Version)) throw new ProtocolException("Select a full base package with its exact VERSION.mbn version.");
        FirmwareArchive.ValidateDestination(destination);
        string url = OfficialOta.SecureCdn(package.Url);
        var info = await Firmware.InspectAsync(url, ct);
        ValidateMetadata(info);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(package.Version + "\n" + url)))[..24];
        string directory = Path.Combine(destination, "base-" + key);
        Directory.CreateDirectory(directory);
        string zip = Path.Combine(directory, info.PackageName!);
        if (!File.Exists(zip) || !await Matches(zip, info, ct))
            await Firmware.DownloadPackageAsync(OfficialOta.SecureCdn(info.PackageUrl!), zip,
                (done, total) => progress?.Invoke(new("Downloading base package to computer", done, total)), ct);
        return await CompleteArchive(zip, info, package, keepZip, progress, ct);
    }

    internal static async Task<FirmwareArchiveResult> CompleteArchive(string zip, FirmwareInfo info,
        LocalFirmwarePackage package, bool keepZip, Action<OtaProgress>? progress = null, CancellationToken ct = default)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(zip))!;
        progress?.Invoke(new("Verifying downloaded base package on computer"));
        await ValidateComplete(zip, info, package.Version, ct);
        var plan = new OtaBundlePlan(package.Model, "Archive only", [new(zip, info.Size, info.Sha256!)]);
        var apps = await FirmwareArchive.ExtractUpdateApps(plan, progress, ct);
        if (apps.Length != 1)
            throw new ProtocolException($"This ZIP has no UPDATE.APP; it cannot supply a full base container. Verified ZIP retained at {zip}.");
        string app = Path.Combine(directory, "base.UPDATE.APP");
        ct.ThrowIfCancellationRequested();
        File.Move(apps[0], app, overwrite: true);
        // Archive evidence is not an install plan and carries no phone identity/authorization.
        await File.WriteAllTextAsync(Path.Combine(directory, "archive-manifest.json"), JsonSerializer.Serialize(new
        { purpose = "computer-only-base-archive", package.Version, package.Model, package.Region, source = OfficialOta.SecureCdn(package.Url),
          zipSize = info.Size, zipSha256 = info.Sha256, updateApp = Path.GetFileName(app), zipRetained = keepZip },
          new JsonSerializerOptions { WriteIndented = true }), ct);
        if (!keepZip) File.Delete(zip); // Only this verified archive's own ZIP, after complete extraction.
        return new(directory, keepZip ? [zip] : [], [app]);
    }

    internal static void ValidateMetadata(FirmwareInfo info)
    {
        string name = info.PackageName ?? "";
        if (Path.GetFileName(name) != name || name.Contains('\\') || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            info.Size <= 0 || info.Sha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit))
            throw new ProtocolException("Base archive needs a valid ZIP filename, length and full SHA-256 from the CDN listing.");
        _ = OfficialOta.SecureCdn(info.PackageUrl ?? "");
    }
    private static async Task<bool> Matches(string path, FirmwareInfo info, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return stream.Length == info.Size && Convert.ToHexString(await SHA256.HashDataAsync(stream, ct))
            .Equals(info.Sha256, StringComparison.OrdinalIgnoreCase);
    }
    internal static async Task ValidateComplete(string path, FirmwareInfo info, string expected, CancellationToken ct = default)
    {
        ValidateMetadata(info);
        if (!await Matches(path, info, ct)) throw new ProtocolException("Base archive length or SHA-256 mismatch.");
        if (OtaAuthorization.ReadTarget(path).VersionNumber != expected)
            throw new ProtocolException("Base archive VERSION.mbn differs from the selected exact version.");
    }
}
