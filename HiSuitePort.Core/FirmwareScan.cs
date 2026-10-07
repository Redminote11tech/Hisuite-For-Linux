using System.Text.RegularExpressions;

namespace HiSuitePort.Core;

/// <summary>Huawei OTA CDN version scanner. The firmware tree has no directory
/// listing — builds live at
///   …/TDS/data/files/p{P}/s{S}/G{G}/g{g}/v{N}/f{F}/full/filelist.xml
/// where G is a per-device-family bucket and v an increasing per-build id
/// (the URL components were originally found by brute-forcing them — see
/// ValdikSS's gist and the community firmware scanners). Given ONE seed URL
/// for a model we can therefore enumerate neighbouring v values and probe
/// filelist.xml directly, discovering builds that are in no Firmware Finder
/// database at all.</summary>
public static class FirmwareScan
{
    public sealed record ScanHit(
        string FilelistUrl, string VersionId, string Package,
        long Size, string? Md5, string? Sha256);

    // p3/s15/G1018/v386379/full/  ·  p9/s115/G345/g0/v10149/f1/full/
    // g- and f-segments are optional; probes reproduce the seed's own shape
    private static readonly Regex PrefixRe = new(
        @"^(?<prefix>.*/p\d+/s\d+/G\d+/(?:g\d+/)?)(?:v(?<seed>\d+)/)?(?:(?<f>f\d+)/)?full/",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Split a known firmware URL into the probe prefix
    /// (…/G…/[g…/]) plus optional f-segment and the seed version. Null when
    /// the URL is a user-submission package dir with no numeric v segment.</summary>
    public static (string Prefix, int SeedVersion, string FSeg)? SeedFromUrl(string url)
    {
        var m = PrefixRe.Match(url);
        if (!m.Success) return null;
        string f = m.Groups["f"].Success ? m.Groups["f"].Value : "";
        int seedV = m.Groups["seed"].Success ? int.Parse(m.Groups["seed"].Value) : 0;
        return (m.Groups["prefix"].Value, seedV, f);
    }

    /// <summary>Probe <paramref name="count"/> v-numbers starting at
    /// <paramref name="startVersion"/>. Every hit is a live firmware build
    /// under the same G-family as the seed. Non-200 answers are misses and
    /// are not retried — probing must stay fast and gentle on the CDN.</summary>
    public static async Task<List<ScanHit>> ScanAsync(string seedUrl,
        int startVersion, int count, int concurrency = 6,
        Action<string>? log = null, CancellationToken ct = default)
    {
        var seed = SeedFromUrl(seedUrl)
            ?? throw new ProtocolException(
                "seed URL has no numeric /v<id>/ segment — scan from an archive " +
                "(Team MT) URL or any dbankcdn build URL");
        if (startVersion <= 0 && seed.SeedVersion > 0) startVersion = seed.SeedVersion;
        log?.Invoke($"scanning v{startVersion}…v{startVersion + count - 1} under " +
                    $"{seed.Prefix} ({concurrency} parallel probes)");

        var hits = new List<ScanHit>();
        var gate = new SemaphoreSlim(concurrency);
        using var client = FirmwareNetwork.CreateClient(TimeSpan.FromSeconds(15));
        client.DefaultRequestHeaders.UserAgent.ParseAdd("HiSuitePort/0.1");

        var tasks = Enumerable.Range(startVersion, count).Select(async v =>
        {
            ct.ThrowIfCancellationRequested();
            await gate.WaitAsync(ct);
            try
            {
                string url = $"{seed.Prefix}v{v}/" +
                             (seed.FSeg.Length > 0 ? seed.FSeg + "/" : "") +
                             "full/filelist.xml";
                using var resp = await client.GetAsync(url,
                    HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.StatusCode != System.Net.HttpStatusCode.OK) return;
                string body = await resp.Content.ReadAsStringAsync(ct);
                if (!body.Contains("package=", StringComparison.Ordinal) &&
                    !body.Contains("<file", StringComparison.Ordinal)) return;
                var hit = ParseFilelist(body, url);
                if (hit != null)
                {
                    lock (hits) hits.Add(hit);
                    log?.Invoke($"  hit: v{v} — {hit.Package} ({hit.Size / 1048576.0:F0} MB)");
                }
            }
            catch (Exception) { /* timeout / reset / cancelled — a miss */ }
            finally { gate.Release(); }
        }).ToList();

        await Task.WhenAll(tasks);
        log?.Invoke($"scan done: {hits.Count} build(s) found in {count} probes");
        return hits.OrderByDescending(h => h.VersionId).ToList();
    }

    private static ScanHit? ParseFilelist(string body, string filelistUrl)
    {
        try
        {
            string baseDir = filelistUrl[..(filelistUrl.LastIndexOf('/') + 1)];
            string package = "";
            int p = body.IndexOf("package=\"", StringComparison.Ordinal);
            if (p >= 0)
            {
                p += "package=\"".Length;
                package = body[p..body.IndexOf('"', p)];
            }
            long size = 0; string? md5 = null, sha = null, first = null;
            var root = System.Xml.Linq.XDocument.Parse(body);
            foreach (var f in root.Descendants("file"))
            {
                string? dpath = f.Element("dpath")?.Value;
                if (string.IsNullOrEmpty(dpath)) continue;
                first ??= dpath;
                if (dpath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                    dpath.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ||
                    (package.Length > 0 && dpath.Contains(package)))
                {
                    first = dpath;
                    size = long.TryParse(f.Element("size")?.Value, out long s) ? s : 0;
                    md5 = f.Element("md5")?.Value.ToUpperInvariant();
                    sha = f.Element("sha256")?.Value.ToUpperInvariant();
                    break;
                }
            }
            return new ScanHit(baseDir, VersionOf(filelistUrl),
                first is { Length: > 0 } ? first : package, size, md5, sha);
        }
        catch { return null; }
    }

    private static string VersionOf(string url)
    {
        var m = Regex.Match(url, @"/v(\d+)/");
        return m.Success ? m.Groups[1].Value : "?";
    }
}
