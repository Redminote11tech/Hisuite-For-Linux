using System.Text;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Net;
using System.Net.Http;

namespace HiSuitePort.Core;

public sealed record UserSubmissionRow(string Model, string CustVendor,
    IReadOnlyList<(string Name, string FilelistUrl)> Packages,
    IReadOnlyList<IReadOnlyList<string>> Compatibility)
{ public int RequestType { get; init; }
  public int QueryMode { get; init; } = -1; }

/// <summary>User-submitted firmware database (ffusersubmission.byethost17.com,
/// the Firm Finder v2 submission service). Format: same LZW compression as
/// the Team MT hash, but rows are
/// [model, "CUST - vendor", [[name, filelistUrl]…], [[compatible sets]…], …].
/// The free host sits behind an AES JavaScript cookie challenge and a TLS
/// stack that chokes on post-quantum key shares — both handled here.</summary>
public static class UserSubmissions
{
    public const string BaseUrl = "https://ffusersubmission.byethost17.com";
    private const string HashPath = "/firmwards.hash";

    private static List<UserSubmissionRow>? _rows;
    private static readonly object Gate = new();
    public static string DebugDecoded = "";

    public static async Task<List<UserSubmissionRow>> SearchAsync(string model,
        string cachePath, Action<string>? log = null, CancellationToken ct = default)
    {
        var all = await LoadAsync(cachePath, log, ct);
        var hits = new List<UserSubmissionRow>();
        string q = model.Trim();
        foreach (var r in all)
            if (r.Model.Contains(q, StringComparison.OrdinalIgnoreCase))
                hits.Add(r);
        return hits;
    }

    public static async Task<List<UserSubmissionRow>> LoadAsync(string cachePath,
        Action<string>? log = null, CancellationToken ct = default, bool refresh = false)
    {
        lock (Gate)
        {
            if (_rows != null && !refresh) return _rows;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        string raw;
        if (File.Exists(cachePath) && !refresh)
        {
            raw = Encoding.ASCII.GetString(File.ReadAllBytes(cachePath)).Trim();
        }
        else
        {
            log?.Invoke("downloading user-submission database…");
            byte[] downloaded = await FetchFileAsync(BaseUrl + HashPath, ct);
            await File.WriteAllBytesAsync(cachePath, downloaded, ct);
            raw = Encoding.ASCII.GetString(downloaded).Trim();
        }

        string decoded = FirmwareSearch.LzwDecode(raw);
        DebugDecoded = decoded;
        var rows = new List<UserSubmissionRow>();
        foreach (var rowText in FirmwareSearch.ParseRows(decoded))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(rowText);
                var a = doc.RootElement;
                if (a.GetArrayLength() < 3) continue;
                string model = a[0].GetString() ?? "";
                string custVendor = a[1].GetString() ?? "";
                var packages = new List<(string, string)>();
                foreach (var pkg in a[2].EnumerateArray())
                    if (pkg.GetArrayLength() >= 2)
                        packages.Add((pkg[0].GetString() ?? "", pkg[1].GetString() ?? ""));
                if (packages.Count == 0) continue;
                var compat = new List<IReadOnlyList<string>>();
                if (a.GetArrayLength() > 3 && a[3].ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var c in a[3].EnumerateArray())
                        compat.Add(c.EnumerateArray().Select(x => x.GetString() ?? "").ToList());
                rows.Add(new UserSubmissionRow(model, custVendor, packages, compat)
                { RequestType = a.GetArrayLength() > 4 && a[4].TryGetInt32(out int route) ? route : 0,
                  QueryMode = a.GetArrayLength() > 5 && a[5].TryGetInt32(out int mode) ? mode : -1 });
            }
            catch (System.Text.Json.JsonException) { /* skip malformed row */ }
        }
        lock (Gate) { _rows = rows; }
        return rows;
    }

    // -- transport: AES cookie challenge + TLS 1.2 -----------------------------

    private static HttpClient? _client;

    private static HttpClient Client()
    {
        if (_client != null) return _client;
        var handler = new HttpClientHandler
        {
            SslProtocols = System.Security.Authentication.SslProtocols.Tls12,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
        };
        _client = FirmwareNetwork.CreateClient(TimeSpan.FromMinutes(3), handler);
        _client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        return _client;
    }

    private static async Task EnsureChallengeCookie(CancellationToken ct)
    {
        var client = Client();
        using var resp = await client.GetAsync(BaseUrl + "/?i=1", ct);
        string html = await resp.Content.ReadAsStringAsync(ct);
        var m = Regex.Match(html,
            "toNumbers\\(\"([0-9a-f]+)\"\\).*toNumbers\\(\"([0-9a-f]+)\"\\).*toNumbers\\(\"([0-9a-f]+)\"\\)",
            RegexOptions.Singleline);
        if (!m.Success) return;   // no challenge — already cookied
        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString(m.Groups[1].Value);
        aes.IV = Convert.FromHexString(m.Groups[2].Value);
        aes.Padding = PaddingMode.None;
        aes.Mode = CipherMode.CBC;
        byte[] plain = aes.DecryptCbc(
            Convert.FromHexString(m.Groups[3].Value), aes.IV, PaddingMode.None);
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", "__test=" + Convert.ToHexString(plain).ToLower());
    }

    private static async Task<byte[]> FetchFileAsync(string url, CancellationToken ct)
    {
        var client = Client();
        await EnsureChallengeCookie(ct);
        return await client.GetByteArrayAsync(url, ct);
    }
}
