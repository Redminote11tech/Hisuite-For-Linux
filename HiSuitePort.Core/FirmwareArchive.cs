using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
namespace HiSuitePort.Core;

public sealed record FirmwareArchiveResult(string Directory, string[] Packages, string[] UpdateApps);

/// <summary>PC-only firmware retention. This service has no phone/session dependency.</summary>
public static class FirmwareArchive
{
    public static async Task<FirmwareArchiveResult> Download(OfficialOtaOffer offer, string destination,
        bool extractUpdateApp = false, Action<OtaProgress>? progress = null, CancellationToken ct = default)
    {
        ValidateDestination(destination);
        string planPath = await OfficialOta.Download(offer, destination, progress, ct);
        var plan = JsonSerializer.Deserialize<OtaBundlePlan>(await File.ReadAllTextAsync(planPath, ct))
            ?? throw new ProtocolException("Invalid downloaded package manifest.");
        var apps = extractUpdateApp ? await ExtractUpdateApps(plan, progress, ct) : [];
        return new(Path.GetDirectoryName(planPath)!, plan.Packages.Select(p => p.Path).ToArray(), apps);
    }

    internal static void ValidateDestination(string destination)
    {
        if (string.IsNullOrWhiteSpace(destination) || !Path.IsPathRooted(destination))
            throw new ArgumentException("Choose an absolute firmware archive directory.");
        string fullDestination = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar);
        string cache = Path.GetFullPath(OfficialOta.CacheRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (fullDestination == cache || fullDestination.StartsWith(cache + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Choose a folder outside the managed firmware cache to keep this archive.");
    }

    internal static async Task<string[]> ExtractUpdateApps(OtaBundlePlan plan,
        Action<OtaProgress>? progress = null, CancellationToken ct = default)
    {
        var output = new List<string>();
        foreach (var package in plan.Packages)
        {
            ct.ThrowIfCancellationRequested();
            await using (var file = File.OpenRead(package.Path))
            {
                if (file.Length != package.Size || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
                    .Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ProtocolException("Archive package size or SHA-256 does not match.");
            }
            using var zip = ZipFile.OpenRead(package.Path);
            // Never extract arbitrary ZIP paths. Each package gets its own UPDATE.APP directory.
            var entries = zip.Entries.Where(e => e.FullName.Replace('\\', '/').Split('/').Last()
                .Equals("UPDATE.APP", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (entries.Length > 1) throw new ProtocolException("Package contains ambiguous UPDATE.APP entries.");
            if (entries.Length == 0) continue;
            var entry = entries[0];
            if (entry.Length <= 0) throw new ProtocolException("Package has an empty UPDATE.APP.");
            string directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(package.Path))!,
                Path.GetFileNameWithoutExtension(package.Path) + "-contents");
            Directory.CreateDirectory(directory);
            var drive = DriveInfo.GetDrives().Where(d => directory == d.Name.TrimEnd(Path.DirectorySeparatorChar) ||
                directory.StartsWith(d.Name.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .OrderByDescending(d => d.Name.Length).First();
            long available = drive.AvailableFreeSpace;
            if (available < entry.Length)
                throw new IOException($"Insufficient desktop space to extract UPDATE.APP ({entry.Length:N0} bytes required). The verified ZIP is retained.");
            string path = Path.Combine(directory, "UPDATE.APP"), part = path + ".part";
            try
            {
                await using var input = entry.Open();
                await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                {
                    var buffer = new byte[1024 * 1024]; long done = 0, reportAt = 0; int count;
                    while ((count = await input.ReadAsync(buffer, ct)) != 0)
                    {
                        done += count;
                        if (done > entry.Length) throw new ProtocolException("UPDATE.APP exceeds its declared length.");
                        await file.WriteAsync(buffer.AsMemory(0, count), ct);
                        if (done >= reportAt || done == entry.Length)
                        { progress?.Invoke(new("Extracting UPDATE.APP on computer", done, entry.Length)); reportAt = done + 16L * 1024 * 1024; }
                    }
                    if (done != entry.Length) throw new ProtocolException("UPDATE.APP extraction was truncated.");
                }
                ct.ThrowIfCancellationRequested();
                File.Move(part, path, overwrite: true);
                output.Add(path);
            }
            catch
            {
                File.Delete(part); // Incomplete output is never presented as a valid archive.
                throw;
            }
        }
        return output.ToArray();
    }
}
