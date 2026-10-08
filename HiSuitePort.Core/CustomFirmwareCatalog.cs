using System.Text;
using System.Text.Json;
namespace HiSuitePort.Core;

public sealed record CustomFirmwareCatalogRow(string Model, string Region, string VendorCountry,
    string[] ExpectedVersions, OtaInstalledVersions[] Selectors, int RequestType, string PackageType)
{
    public override string ToString() => string.Join(" / ", ExpectedVersions);
    public CustomFirmwareQuery Choose(int selector, bool rollback = false) => new(
        new(Model, VendorCountry, Region, Selectors[selector], PackageType), ExpectedVersions, RequestType, rollback);
}

public static class CustomFirmwareCatalog
{
    public const string V2Url = "https://professorjtj.github.io/v2/firmwards.hash";
    public static async Task<IReadOnlyList<CustomFirmwareCatalogRow>> Load(bool userSubmissions, CancellationToken ct = default)
    {
        string raw;
        if (userSubmissions)
        {
            // Only public catalogue requests reach the submission site; no phone identity is sent.
            var rows = await UserSubmissions.LoadAsync(Path.Combine(OfficialOta.CacheRoot, "catalog-user.hash"), ct: ct);
            return rows.Select(r => FromUser(r)).Where(r => r != null).Cast<CustomFirmwareCatalogRow>().ToArray();
        }
        using var http = FirmwareNetwork.CreateClient(TimeSpan.FromSeconds(60));
        using var response = await http.GetAsync(V2Url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var bytes = new MemoryStream();
        byte[] buffer = new byte[65536]; int count;
        while ((count = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (bytes.Length + count > 8 * 1024 * 1024) throw new ProtocolException("Firmware catalogue exceeds the size limit.");
            bytes.Write(buffer, 0, count);
        }
        raw = Encoding.ASCII.GetString(bytes.ToArray()).Trim();
        return ParseDecoded(FirmwareSearch.LzwDecode(raw, 32 * 1024 * 1024));
    }

    internal static IReadOnlyList<CustomFirmwareCatalogRow> ParseDecoded(string json)
    {
        if (json.Length > 32 * 1024 * 1024) throw new ProtocolException("Firmware catalogue exceeds the size limit.");
        var rows = new List<CustomFirmwareCatalogRow>();
        foreach (string text in FirmwareSearch.ParseRows(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(text); var a = doc.RootElement;
                if (a.GetArrayLength() < 6) continue;
                string model = a[0].GetString()!, regionVendor = a[1].GetString()!;
                string[] region = regionVendor.Split(" - ", 2);
                if (region.Length != 2) continue;
                string[] expected = a[2].EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String
                    ? v.GetString()! : v[0].GetString()!).ToArray();
                var selectors = a[3].EnumerateArray().Where(v => v.GetArrayLength() == 3)
                    .Select(v => new OtaInstalledVersions(v[0].GetString()!, v[1].GetString()!, v[2].GetString()!)).Distinct().ToArray();
                int request = a[4].GetInt32(), mode = a[5].GetInt32();
                if (expected.Length is < 2 or > 3 || selectors.Length == 0 || request is not (1 or 2) || mode is not (0 or 1)) continue;
                rows.Add(new(model, region[0], region[1], expected, selectors, request, mode == 1 ? "full_recovery" : "full"));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or IndexOutOfRangeException or FormatException) { }
        }
        // Complete rows are useful even when the published archive ends mid-row.
        if (rows.Count == 0) throw new ProtocolException("No supported firmware entries were found in this catalogue.");
        return rows;
    }

    private static CustomFirmwareCatalogRow? FromUser(UserSubmissionRow r)
    {
        string[] region = r.CustVendor.Split(" - ", 2);
        var selectors = r.Compatibility.Where(v => v.Count == 3).Select(v => new OtaInstalledVersions(v[0], v[1], v[2])).Distinct().ToArray();
        if (region.Length != 2 || selectors.Length == 0 || r.Packages.Count is < 2 or > 3) return null;
        // UserSubmissions historically discarded route metadata: do not guess it.
        return r.RequestType is 1 or 2 && r.QueryMode is 0 or 1
            ? new(r.Model, region[0], region[1], r.Packages.Select(p => p.Name).ToArray(), selectors,
                r.RequestType, r.QueryMode == 1 ? "full_recovery" : "full") : null;
    }
}
