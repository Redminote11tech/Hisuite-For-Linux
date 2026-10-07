using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace HiSuitePort.Core;

/// <summary>Firmware discovery and approval — port of huite/firmware.py
/// (originally from HISuite-Proxy RomDetails.cs). Huawei's public CDN layout:
/// https://update.dbankcdn.com/TDS/data/files/p3/s15/Gxxxx/v<versionID>/full/
/// exposes filelist.xml naming the actual OTA package. The device agent
/// verifies official Huawei signatures itself.</summary>
public sealed record FirmwareInfo(
    string Url, string? VersionId, string? PackageUrl, string? PackageName,
    long Size, string? Md5, string? Sha256);

public static class Firmware
{
    private const string UserAgent = "HiSuitePort/0.1";
    private const string AuthorizeUrl = "https://query.hicloud.com/sp_ard_common/v1/authorize.action";

    private static async Task<string> HttpGetAsync(string url, CancellationToken ct = default)
    {
        // dbankcdn edges rotate and some die temporarily — retry with backoff
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var client = FirmwareNetwork.CreateClient(TimeSpan.FromSeconds(45));
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
                return await client.GetStringAsync(url, ct);
            }
            catch (HttpRequestException)
            {
                if (attempt < 2) await Task.Delay(2000 * (attempt + 1), ct);
            }
        }
        return await HttpGetAsyncHttps(url, ct);
    }

    private static async Task<string> HttpGetAsyncHttps(string url, CancellationToken ct = default)
    {
        string https = url.StartsWith("http://", StringComparison.Ordinal)
            ? "https://" + url[7..] : url;
        using var client = FirmwareNetwork.CreateClient(TimeSpan.FromSeconds(45));
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return await client.GetStringAsync(https, ct);
    }

    /// <summary>RomDetails.GetVersionID: the '/v<id>/' segment; null for update.* hosts.</summary>
    public static string? VersionIdFromUrl(string url)
    {
        int where = url.IndexOf("/v", StringComparison.Ordinal);
        while (where != -1)
        {
            int end = url.IndexOf('/', where + 2);
            if (end == -1) break;
            string seg = url[(where + 2)..end];
            // real versionIDs are long numeric IDs (e.g. v386379); short
            // segments like /v3/ in user-submission URLs are package-kind
            // paths, not versions
            if (seg.Length >= 5 && seg.All(char.IsDigit)) return seg;
            where = url.IndexOf("/v", where + 2);
        }
        return null;   // user-submission dirs have no numeric version segment
    }

    /// <summary>RomDetails.GetPackageURL: resolve <base>/filelist.xml -> package URL.
    /// Accepts both Team MT archive URLs (…/v<id>/full/) and user-submission
    /// package directories (any URL pointing at a directory with filelist.xml).</summary>
    public static string PackageBaseUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https"))
            throw new ArgumentException("Enter an absolute HTTP or HTTPS firmware URL.", nameof(url));
        if (uri.AbsolutePath.EndsWith("filelist.xml", StringComparison.OrdinalIgnoreCase))
            return new Uri(uri, ".").AbsoluteUri;
        int cut = url.IndexOf("/full/", StringComparison.Ordinal);
        if (cut != -1) return url[..(cut + "/full/".Length)];
        return url.EndsWith("/") ? url : url + "/";
    }

    /// <summary>User-submission rows point at a package GROUP directory whose
    /// filelist lives in a /full/ sub-path (base/cust/preload style).</summary>
    public static async Task<string> ResolveFilelistUrlAsync(string url,
        CancellationToken ct = default)
    {
        string baseUrl = PackageBaseUrl(url);
        // already ends with /full/ (Team MT style)?
        if (baseUrl.EndsWith("/full/")) return baseUrl;
        try
        {
            var r = await HttpGetAsync(baseUrl + "filelist.xml", ct);
            if (r.Contains("package=", StringComparison.Ordinal)) return baseUrl;
        }
        catch (HttpRequestException) { /* fall through to /full/ */ }
        return baseUrl + "full/";
    }

    public static async Task<string> FetchPackageUrlAsync(string url, CancellationToken ct = default)
    {
        string baseUrl = await ResolveFilelistUrlAsync(url, ct);
        string listing = await HttpGetAsync(baseUrl + "filelist.xml", ct);
        return PackageUrlFromListing(baseUrl, listing);
    }

    public static string PackageUrlFromListing(string baseUrl, string listing)
    {
        var root = XDocument.Parse(listing);
        string? package = root.Root?.DescendantsAndSelf()
            .Attributes("package").Select(a => a.Value).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(package))
            throw new ProtocolException("filelist.xml has no package entry");
        if (!Uri.TryCreate(new Uri(baseUrl), package, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https"))
            throw new ProtocolException("filelist.xml has an invalid package URL");
        return uri.AbsoluteUri;
    }

    public static async Task<FirmwareInfo> InspectAsync(string url, CancellationToken ct = default)
    {
        string pkg = await FetchPackageUrlAsync(url, ct);
        var info = new FirmwareInfo(url, VersionIdFromUrl(url), pkg, null, 0, null, null);
        try
        {
            string listing = await HttpGetAsync(
                await ResolveFilelistUrlAsync(url, ct) + "filelist.xml", ct);
            var root = XDocument.Parse(listing);
            foreach (var f in root.Descendants("file"))
            {
                string? dpath = f.Element("dpath")?.Value;
                if (!string.IsNullOrEmpty(dpath) && pkg.Contains(dpath))
                {
                    info = info with
                    {
                        PackageName = dpath,
                        Size = long.TryParse(f.Element("size")?.Value, out long sz) ? sz : 0,
                        Md5 = f.Element("md5")?.Value.ToUpperInvariant(),
                        Sha256 = f.Element("sha256")?.Value.ToUpperInvariant(),
                    };
                    break;
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or System.Xml.XmlException) { /* checksums optional */ }
        return info;
    }

    /// <summary>RomDetails.ApprovedForInstallation: POST the romapprovedjson
    /// template with VersionID substituted; response is form-encoded
    /// data=<base64 json>. Template ships in HiSuitePort.Core/templates/.</summary>
    public static async Task<bool> ApprovedForInstallationAsync(string versionId,
        string templateJson, CancellationToken ct = default)
    {
        // substitute the literal "VersionID" like the python byte replace
        string tpl = templateJson.Replace("VersionID", versionId);
        using var client = FirmwareNetwork.CreateClient(TimeSpan.FromSeconds(20));
        using var content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(tpl));
        content.Headers.ContentType = new("application/json");
        string text;
        try
        {
            using var resp = await client.PostAsync(AuthorizeUrl, content, ct);
            resp.EnsureSuccessStatusCode();
            text = await resp.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException) { return false; }
        return IsApprovalResponse(text);
    }

    public static bool IsApprovalResponse(string text)
    {
        var value = text.Split('&').FirstOrDefault(p => p.StartsWith("data=", StringComparison.Ordinal));
        if (value == null) return false;
        string b64 = Uri.UnescapeDataString(value[5..]).Replace(' ', '+');
        try
        {
            var decoded = Convert.FromBase64String(b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '='));
            using var doc = System.Text.Json.JsonDocument.Parse(decoded);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("status", out var status) &&
                ((status.ValueKind == System.Text.Json.JsonValueKind.String && status.GetString() == "0") ||
                 (status.ValueKind == System.Text.Json.JsonValueKind.Number && status.TryGetInt32(out var code) && code == 0));
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { return false; }
    }

    /// <summary>Streaming download with resume (.part file + Range header).</summary>
    public static async Task<string> DownloadPackageAsync(string pkgUrl, string dest,
        Action<long, long?>? progress = null, CancellationToken ct = default)
    {
        string tmp = dest + ".part";
        long done = File.Exists(tmp) ? new FileInfo(tmp).Length : 0;
        using var client = FirmwareNetwork.CreateClient(TimeSpan.FromMinutes(30));
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        using var req = new HttpRequestMessage(HttpMethod.Get, pkgUrl);
        if (done > 0) req.Headers.Range = new(done, null);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        if (resp.StatusCode == System.Net.HttpStatusCode.PartialContent)
        {
            var range = resp.Content.Headers.ContentRange;
            if (range?.From != done || range.Unit != "bytes")
                throw new ProtocolException("Download server returned an unexpected byte range.");
        }
        else done = 0; // The server ignored Range: replace the partial file.
        long? total = resp.Content.Headers.ContentRange?.Length ??
            (resp.Content.Headers.ContentLength is { } cl ? cl + done : null);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dest))!);
        long got = done;
        await using (var outp = new FileStream(tmp, done > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write))
        await using (var inp = await resp.Content.ReadAsStreamAsync(ct))
        {
            var buf = new byte[1 << 20];
            int n;
            while ((n = await inp.ReadAsync(buf, ct)) > 0)
            {
                await outp.WriteAsync(buf.AsMemory(0, n), ct);
                got += n;
                progress?.Invoke(got, total);
            }
            if (total.HasValue && got != total.Value)
                throw new ProtocolException($"Incomplete package: received {got} of {total} bytes.");
        }
        ct.ThrowIfCancellationRequested();
        File.Move(tmp, dest, overwrite: true);
        return dest;
    }
}

public static class FirmwareExtras
{
    /// <summary>Read SOFTWARE_VER_LIST.mbn from the START of a package zip via
    /// ranged HTTP (RomDetails.GetFirmwareDetails reads the first entries; the
    /// file is written early in the archive). Returns the model list, e.g.
    /// "NAM-AL00;NAM-L29;...".</summary>
    public static async Task<IReadOnlyList<string>> SupportedModelsAsync(string pkgUrl,
        CancellationToken ct = default)
    {
        const int probeBytes = 4 * 1024 * 1024;
        using var client = FirmwareNetwork.CreateClient(TimeSpan.FromSeconds(60));
        client.DefaultRequestHeaders.UserAgent.ParseAdd("HiSuitePort/0.1");
        using var req = new HttpRequestMessage(HttpMethod.Get, pkgUrl);
        req.Headers.Range = new(0, probeBytes - 1);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var buffered = new MemoryStream();
        var buffer = new byte[65536];
        while (buffered.Length < probeBytes)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(0,
                (int)Math.Min(buffer.Length, probeBytes - buffered.Length)), ct);
            if (n == 0) break;
            await buffered.WriteAsync(buffer.AsMemory(0, n), ct);
        }
        buffered.Position = 0;
        return await Task.Run(() => ScanVerList(buffered, ct), ct);
    }

    private static List<string> ScanVerList(Stream stream, CancellationToken ct)
    {
        var models = new List<string>();
        var header = new byte[30];
        while (stream.Position + 30 <= stream.Length)
        {
            long headerPos = stream.Position;
            int n = ReadFull(stream, header);
            if (n < 30) break;
            if (header[0] != 'P' || header[1] != 'K' || header[2] != 3 || header[3] != 4)
            {
                stream.Position = headerPos + 1;   // resync byte-by-byte
                continue;
            }
            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8));
            uint compSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(18));
            ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26));
            ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
            if (nameLen > 256) { stream.Position = headerPos + 1; continue; }
            if (stream.Position + nameLen + extraLen + compSize > stream.Length) break;
            var nameBytes = new byte[nameLen];
            ReadFull(stream, nameBytes);
            string name = System.Text.Encoding.ASCII.GetString(nameBytes);
            long dataPos = stream.Position + extraLen;
            if (name.EndsWith("SOFTWARE_VER_LIST.mbn", StringComparison.OrdinalIgnoreCase)
                && compSize > 0 && compSize < 16_000_000)
            {
                var payload = new byte[compSize];
                stream.Position = dataPos;
                ReadFull(stream, payload);
                string text = method == 0
                    ? System.Text.Encoding.ASCII.GetString(payload)
                    : DecompressDeflate(payload);
                models.AddRange(text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Trim()).Where(l => l.Length > 0));
                break;
            }
            stream.Position = dataPos + compSize;
            ct.ThrowIfCancellationRequested();
        }
        return models;
    }

    private static string DecompressDeflate(byte[] payload)
    {
        try
        {
            using var raw = new MemoryStream(payload);   // ZIP entries contain raw deflate data
            using var deflate = new System.IO.Compression.DeflateStream(raw,
                System.IO.Compression.CompressionMode.Decompress);
            using var outp = new MemoryStream();
            deflate.CopyTo(outp);
            return System.Text.Encoding.ASCII.GetString(outp.ToArray());
        }
        catch (InvalidDataException) { return ""; }
    }

    private static int ReadFull(Stream s, byte[] buf)
    {
        int off = 0;
        while (off < buf.Length)
        {
            int n = s.Read(buf, off, buf.Length - off);
            if (n == 0) break;
            off += n;
        }
        return off;
    }

    /// <summary>Attempt the device-identity firmware update check against
    /// Huawei's CheckNewVersion endpoints (v2 then v1). This legacy experimental
    /// request shape has not been verified against stock HiSuite; it must not
    /// be treated as an authoritative catalogue or authorization implementation.
    /// Returns the raw response body, or null if every endpoint
    /// rejected the request. Never throws for HTTP-level failures.</summary>
    public static async Task<string?> CheckNewVersionAsync(string vendor, string deviceId,
        string updateToken, string model, string currentVersion, CancellationToken ct = default)
    {
        string[] endpoints =
        {
            "https://query.hicloud.com/sp_ard_common/v2/CheckNewVersion.action",
            "https://query.hicloud.com/sp_ard_common/v1/CheckNewVersion.action",
        };
        string body = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["vendor"] = vendor,
            ["deviceId"] = deviceId,
            ["updateToken"] = updateToken,
            ["model"] = model,
            ["version"] = currentVersion,
            ["ver"] = "1",
        });
        using var client = FirmwareNetwork.CreateClient(TimeSpan.FromSeconds(20));
        foreach (var url in endpoints)
        {
            try
            {
                using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
                using var resp = await client.PostAsync(url, content, ct);
                resp.EnsureSuccessStatusCode();
                string text = await resp.Content.ReadAsStringAsync(ct);
                if (text.Length > 0) return text;
            }
            catch (HttpRequestException) { /* try next endpoint */ }
        }
        return null;
    }
}

public static class PackageVerify
{
    /// <summary>Verify a downloaded OTA zip against the filelist.xml hashes
    /// BEFORE it is handed to the device — a mismatch means a corrupted or
    /// tampered download that recovery would refuse anyway.</summary>
    public static async Task<(bool Ok, string Md5, string Sha256)> VerifyAsync(
        string zipPath, string? expectedMd5, string? expectedSha256,
        CancellationToken ct = default)
    {
        await using var fs = File.OpenRead(zipPath);
        using var md5 = System.Security.Cryptography.MD5.Create();
        using var sha = System.Security.Cryptography.SHA256.Create();
        byte[] md5h = await md5.ComputeHashAsync(fs, ct);
        fs.Position = 0;
        byte[] shah = await sha.ComputeHashAsync(fs, ct);
        string md5s = Convert.ToHexString(md5h);
        string shaS = Convert.ToHexString(shah);
        bool ok = true;
        if (!string.IsNullOrEmpty(expectedMd5) &&
            !md5s.Equals(expectedMd5, StringComparison.OrdinalIgnoreCase)) ok = false;
        if (!string.IsNullOrEmpty(expectedSha256) &&
            !shaS.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase)) ok = false;
        return (ok, md5s, shaS);
    }
}
