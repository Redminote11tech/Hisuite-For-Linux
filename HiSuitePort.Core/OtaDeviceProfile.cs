using System.Text;
using System.Security.Cryptography;

using System.Text.Json;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("HiSuitePort.Core.Tests")]

namespace HiSuitePort.Core;

/// <summary>Read-only phone metadata used by stock HiSuite's combined update query.
/// OEM metadata integrity is checked using stock SHA256; this does not replace the phone's signed update authorization verifier.</summary>
public static class OtaDeviceProfile
{
    public static string ReadOemInfo(this Session session, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("An OEM key is required.", nameof(key));
        var reply = session.Request(461, PbWriter.Concat(PbWriter.Varint(1, 461), PbWriter.String(2, key)), expect: 462);
        string value = Pim.Str(reply.Body, 2);
        if (value.Length > 4096) throw new ProtocolException("OEM metadata exceeds the size limit.");
        return value == "OEM_INFO_READ_FAILED" ? "" : value;
    }

    public static string ReadProductName(this Session session)
    {
        var reply = session.Request(59, PbWriter.Concat(PbWriter.Varint(1, 59), PbWriter.String(2, "/data/product.bin")), expect: 60);
        if (PbReader.GetVarint(reply.Body, 3) != 0)
            throw new ProtocolException("The phone could not read its stock OTA product name.");
        byte[] content = PbReader.GetBytes(reply.Body, 2) ?? [];
        if (content.Length > 4096) throw new ProtocolException("OTA product name exceeds the size limit.");
        string name = new UTF8Encoding(false, true).GetString(content).TrimEnd('\0', '\r', '\n');
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
            throw new ProtocolException("The phone returned an invalid OTA product name.");
        return name;
    }

    public static OtaCheckProfile Collect(HiSuiteClient client, string desktopOs, string language)
    {
        var session = client.Session ?? throw new InvalidOperationException("Connect the phone first.");
        var fields = client.DeviceInfo();
        var properties = session.GetSystemProperties("ro.product.VendorCountry.rely", "ro.hw_sc.cversion");
        string product = session.ReadProductName();
        string oem = session.ReadOemInfo("FIX_HOTA_INFO");
        string integrity = session.ReadOemInfo("FIX_HOTA_INFO_INTI");
        VerifyHotaIntegrity(oem, integrity);
        return Create(fields, properties, product, oem, desktopOs, language);
    }

    internal static OtaCheckProfile Create(IReadOnlyDictionary<int, object> fields,
        IReadOnlyDictionary<string, string> properties, string product, string oem, string desktopOs, string language)
    {
        string Field(int key) => fields.TryGetValue(key, out var value) && value is string text && text != "null" ? text : "";
        string Property(string key) => properties.TryGetValue(key, out var text) ? text : "";
        var hota = ParseHota(oem);
        string Hota(string key, string fallback = "") => hota.TryGetValue(key, out var text) && text.Length > 0 ? text : fallback;
        string country = Field(14), vendor = Field(15);
        string[] rely = Property("ro.product.VendorCountry.rely").Split('/');
        if (rely.Length == 2 && rely.All(v => !string.IsNullOrWhiteSpace(v)))
            (vendor, country) = (rely[0], rely[1]);
        if (new[] { product, vendor, country, Field(47), desktopOs, language }.Any(string.IsNullOrWhiteSpace))
            throw new ProtocolException("The phone/desktop OTA profile is incomplete; no guessed identifiers will be sent.");
        string c = Property("ro.hw_sc.cversion");
        var common = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VendorCountry"] = vendor + "-" + country,
            ["BoardID"] = Hota("BoardID", "00000"),
            ["Reserved1"] = "", ["Reserved2"] = "",
            ["C_Version"] = c.Length > 0 ? c : Hota("C_version", Field(9)),
            ["D_version"] = Hota("D_version", Field(10)),
            ["DashBoard"] = "41.003.53.00.06", ["DeviceName"] = product,
            ["PLMN"] = Hota("PLMN", Hota("IMSI", "00000")), ["deviceId"] = Field(47),
            ["Language"] = language, ["OS"] = desktopOs,
            ["SaleInfo"] = $"|{Field(14)}|{Field(15)}|N|{Field(13)}|{Field(24)}|{Field(25)}|{Field(26)}"
        };
        return new(common, product + "-" + vendor + "-" + country + ":", true);
    }

    internal static void VerifyHotaIntegrity(string raw, string expected)
    {
        if (raw.Length == 0 && expected.Length == 0) return;
        string actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new ProtocolException("FIX_HOTA_INFO integrity check failed.");
    }

    internal static Dictionary<string, string> ParseHota(string text)
    {
        if (text.Length == 0) return new(StringComparer.Ordinal);
        if (text.Length > 4096) throw new ProtocolException("OEM metadata exceeds the size limit.");
        // Stock OEM content is a member fragment ending in a comma. Its wrapper
        // adds a dummy member; accept a complete object too for explicit fixtures.
        string json = text.TrimStart().StartsWith('{') ? text : "{" + text + "\"key\":\"value\"}";
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            return document.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String)
                .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        }
        catch (JsonException) { throw new ProtocolException("The phone returned invalid FIX_HOTA_INFO metadata."); }
    }
}
