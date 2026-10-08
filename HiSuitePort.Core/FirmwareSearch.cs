using System.Text;

namespace HiSuitePort.Core;

public sealed record FirmwareRow(int RomId, string ModelCust, string Vendor,
    string BuildName, string FilelistUrl, string Date);

/// <summary>Automatic firmware search against the Team MT firmware database
/// (professorjtj.github.io/firmwards.hash) — the same database the Firm Finder
/// website searches. The hash file is LZW-compressed JSON (URL-safe base64
/// alphabet, 18-bit codes); each row is
/// [romId, "MODEL - CUST", vendor, "build name", filelistUrl, "date"].</summary>
public static class FirmwareSearch
{
    public const string HashUrl = "https://professorjtj.github.io/firmwards.hash";
    private const string Alphabet =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    private static Dictionary<string, List<FirmwareRow>>? _byModel;
    internal static string DebugDecoded = "";

    /// <summary>Download (with caching) and decode the database, grouping rows
    /// by the model part of "MODEL - CUST".</summary>
    public static async Task<Dictionary<string, List<FirmwareRow>>> LoadDatabaseAsync(
        string cachePath, Action<string>? log = null, CancellationToken ct = default, bool refresh = false)
    {
        if (_byModel != null && !refresh) return _byModel;
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        if (!File.Exists(cachePath) || refresh)
        {
            log?.Invoke("downloading firmware database (2.5 MB)…");
            using var client = FirmwareNetwork.CreateClient(TimeSpan.FromMinutes(5));
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HiSuitePort/0.1");
            var data = await client.GetByteArrayAsync(HashUrl, ct);
            await File.WriteAllBytesAsync(cachePath, data, ct);
        }
        var raw = Encoding.ASCII.GetString(File.ReadAllBytes(cachePath)).Trim();
        log?.Invoke("decoding firmware database…");
        string decoded = LzwDecode(raw);
        DebugDecoded = decoded;

        var result = new Dictionary<string, List<FirmwareRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rowText in ParseRows(decoded))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(rowText);
                var a = doc.RootElement;
                if (a.GetArrayLength() < 5) continue;
                int romId = a[0].ValueKind == System.Text.Json.JsonValueKind.Number
                    ? a[0].GetInt32() : 0;
                string modelCust = a[1].GetString() ?? "";
                string model = modelCust.Split(" - ")[0].Trim();
                var fw = new FirmwareRow(romId, modelCust,
                    a[2].GetString() ?? "", a[3].GetString() ?? "",
                    a[4].GetString() ?? "",
                    a.GetArrayLength() > 5 ? a[5].GetString() ?? "" : "");
                if (fw.FilelistUrl.Length == 0) continue;
                if (!result.TryGetValue(model, out var list))
                    result[model] = list = new List<FirmwareRow>();
                list.Add(fw);
            }
            catch (System.Text.Json.JsonException) { /* skip malformed row */ }
        }
        _byModel = result;
        return result;
    }

    public static async Task<List<FirmwareRow>> SearchAsync(string model,
        string cachePath, Action<string>? log = null, CancellationToken ct = default, bool refresh = false)
    {
        var db = await LoadDatabaseAsync(cachePath, log, ct, refresh);
        var hits = new List<FirmwareRow>();
        foreach (var (key, rows) in db)
            if (key.Contains(model.Trim(), StringComparison.OrdinalIgnoreCase))
                hits.AddRange(rows);
        return hits;
    }

    /// <summary>LZW decode: URL-safe base64 alphabet, 18-bit codes (3 chars
    /// per code), literal chars &lt; 256 carry a +24 offset. Faithful port of
    /// the Firm Finder worker (js/jquery.js).</summary>
    public static string LzwDecode(string data, int maxDecodedCharacters = 32 * 1024 * 1024)
    {
        var outp = new StringBuilder();
        int Code(int i) =>
            i + 2 < data.Length
                ? D(data[i]) + (D(data[i + 1]) << 6) + (D(data[i + 2]) << 12)
                : -1;
        int first = Code(0);
        if (first < 0) return "";
        string last = char.ToString((char)(first - 24));
        outp.Append(last);
        var dict = new Dictionary<int, string>();
        int dictSize = 256;
        int i = 3;
        while (i + 2 < data.Length)
        {
            int code = Code(i);
            if (code < 0) break;
            string entry;
            if (code < 256) entry = char.ToString((char)(code - 24));
            else if (dict.TryGetValue(code, out var e)) entry = e;
            else if (code == dictSize) entry = last + last[0];
            else break;
            if (outp.Length + entry.Length > maxDecodedCharacters) throw new ProtocolException("Firmware catalogue exceeds the decoded size limit.");
            outp.Append(entry);
            dict[dictSize] = last + entry[0];
            dictSize++;
            // The website worker resets before the maximum 18-bit code.
            if (dictSize == (1 << 18) - 1) { dict.Clear(); dictSize = 256; }
            last = entry;
            i += 3;
        }
        return outp.ToString();
    }

    private static int D(char c)
    {
        int v = Alphabet.IndexOf(c);
        return v;
    }

    /// <summary>Tolerant top-level row scanner: the decoded stream can end
    /// mid-row, so strict JSON parsing is skipped.</summary>
    public static List<string> ParseRows(string decoded)
    {
        var rows = new List<string>();
        int depth = 0, start = -1;
        bool inStr = false, esc = false;
        for (int i = 0; i < decoded.Length; i++)
        {
            char ch = decoded[i];
            if (esc) { esc = false; continue; }
            if (inStr)
            {
                if (ch == '\\') { esc = true; continue; }
                if (ch == '"') inStr = false;
                continue;
            }
            if (ch == '"') { inStr = true; continue; }
            if (ch == '[')
            {
                depth++;
                if (depth == 2) start = i;
            }
            else if (ch == ']')
            {
                depth--;
                if (depth == 1 && start >= 0)
                {
                    rows.Add(decoded.Substring(start, i - start + 1));
                    start = -1;
                }
                if (depth == 0) break;
            }
        }
        return rows;
    }

    // rows are parsed with System.Text.Json by callers (each row is a valid
    // JSON array; the outer stream may end mid-row, hence the scanner above)
}
