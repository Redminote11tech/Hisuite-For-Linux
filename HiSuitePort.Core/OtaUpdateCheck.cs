using System.Text;
using System.Text.Json;

namespace HiSuitePort.Core;

/// <summary>Explicit inputs for the stock combined query. CommonRules values
/// must come from device/desktop metadata; unknown values must not be invented.</summary>
public sealed record OtaCheckProfile(Dictionary<string, string> CommonRules, string AuthVendor,
    bool IncludePki = false);
public sealed record OtaOfferedComponent(int PackageType, string Status, string VersionId,
    string Version, string Name, string Url);
public sealed record OtaCheckResult(string Status, IReadOnlyList<OtaOfferedComponent> Components,
    string AuthorizationEnvelope)
{
    public IReadOnlyList<OtaPackageCheckStatus> PackageResults { get; init; } = [];
    public IReadOnlyList<string> ResponseFields { get; init; } = [];
    internal UpdateAuthInfo? QueryIdentity { get; init; }
}
public sealed record OtaPackageCheckStatus(int PackageType, string Status, string CheckEnd);

public static class OtaUpdateCheck
{
    public const string Endpoint = "https://query.hicloud.com/sp_ard_common/v2/CheckAndAuthorize.action?latest=true&verType=true";
    private const int MaxResponseBytes = 4 * 1024 * 1024;

    /// <summary>HiSuite.exe 0x82ab10: HTTP ver depends on UDID presence, separately
    /// from the protected cmd453 capability. Current versions are never target versions.</summary>
    public static string BuildRequest(OtaCheckProfile profile, OtaInstalledVersions current,
        UpdateAuthInfo identity, string udid, OtaPki pki)
    {
        if (string.IsNullOrWhiteSpace(profile.AuthVendor) || profile.CommonRules == null ||
            string.IsNullOrWhiteSpace(identity.DeviceId) || string.IsNullOrWhiteSpace(identity.UpdateToken) ||
            string.IsNullOrWhiteSpace(current.Base) || string.IsNullOrWhiteSpace(current.Cust) ||
            string.IsNullOrWhiteSpace(current.Preload))
            throw new ProtocolException("Combined update check needs a complete three-package device profile and current OTA identity.");
        var common = new Dictionary<string, string>(profile.CommonRules, StringComparer.Ordinal)
        { ["productbaseversion"] = current.Base,
          ["PackageType"] = profile.CommonRules.GetValueOrDefault("PackageType", "full") };
        if (common["PackageType"] is not ("full" or "full_recovery"))
            throw new ProtocolException("Unsupported update query package type.");
        if (profile.IncludePki) common["udid"] = udid;
        var root = new Dictionary<string, object>
        {
            ["commonRules"] = common,
            ["versionPackageRules"] = new[] { current.Base, current.Cust, current.Preload }
                .Select((version, i) => new { versionPackageType = i + 2, rules = new { FirmWare = version } }).ToArray(),
            ["ver"] = udid.Length > 0 ? "2" : "1",
            [udid.Length > 0 ? "deviceToken" : "deviceId"] = identity.DeviceId,
            ["updateToken"] = identity.UpdateToken,
            ["authVendor"] = profile.AuthVendor
        };
        if (profile.IncludePki && pki.KeyAttestation.Length > 0 && pki.DeviceCertificate.Length > 0)
        {
            root["keyAttestation"] = pki.KeyAttestation;
            root["deviceCertificate"] = pki.DeviceCertificate;
        }
        return JsonSerializer.Serialize(root);
    }

    public static OtaCheckResult ParseResponse(string body)
    {
        if (Encoding.UTF8.GetByteCount(body) > MaxResponseBytes)
            throw new ProtocolException("Combined update response exceeds the size limit.");
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ProtocolException("Combined update response is not an object.");
        string Text(JsonElement obj, string key) => obj.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        var components = new List<OtaOfferedComponent>();
        var packageResults = new List<OtaPackageCheckStatus>();
        if (root.TryGetProperty("versionPackageCheckResults", out var results))
        {
            if (results.ValueKind != JsonValueKind.Array)
                throw new ProtocolException("Combined update response has invalid package results.");
            foreach (var result in results.EnumerateArray())
            {
                if (result.ValueKind != JsonValueKind.Object ||
                    !result.TryGetProperty("versionPackageType", out var type) ||
                    type.ValueKind != JsonValueKind.Number || !type.TryGetInt32(out int packageType))
                    throw new ProtocolException("Combined update response has an invalid package type.");
                packageResults.Add(new(packageType, Text(result, "status"), Text(result, "checkEnd")));
                if (!result.TryGetProperty("components", out var entries)) continue;
                if (entries.ValueKind != JsonValueKind.Array)
                    throw new ProtocolException("Combined update response has invalid components.");
                foreach (var entry in entries.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                        throw new ProtocolException("Combined update response has an invalid component.");
                    components.Add(new(packageType, Text(result, "status"), Text(entry, "versionID"),
                        Text(entry, "version"), Text(entry, "name"), Text(entry, "url")));
                }
            }
        }
        // Preserve the signed string exactly. Presence is not native acceptance.
        return new(Text(root, "status"), components, Text(root, "authorizeResult"))
        { PackageResults = packageResults, ResponseFields = root.EnumerateObject().Select(p => p.Name).ToArray() };
    }

    /// <summary>Metadata-only operation. Does not save authorization, download,
    /// stage, or install any offered firmware. Returned envelope remains unverified.</summary>
    public static async Task<OtaCheckResult> CheckAsync(Session session, OtaCheckProfile profile,
        CancellationToken ct = default, HttpClient? http = null, OtaProxyTarget? target = null)
    {
        var current = session.GetOtaInstalledVersions();
        if (target != null)
        {
            profile = target.Apply(profile);
            current = target.Versions; // Explicit proxy selectors, not installed-version metadata.
        }
        string udid = session.GetOriginalUdid();
        var pki = profile.IncludePki ? session.GetOtaPki() : new OtaPki("", "");
        bool protectedIdentity = session.GetUpdateParams4() == "1";
        var identity = session.GetUpdateAuthInfo(protectedIdentity);
        string body = BuildRequest(profile, current, identity, udid, pki);
        bool ownsClient = http == null;
        http ??= FirmwareNetwork.CreateClient(TimeSpan.FromSeconds(30), new HttpClientHandler { AllowAutoRedirect = false });
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.UserAgent.ParseAdd(target == null ? "HiSuite_14.0.0.370" : "HiSuite_11.0.0.650");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
                throw new ProtocolException("Combined update response exceeds the size limit.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var data = new MemoryStream();
            byte[] buffer = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(buffer, ct)) != 0)
            {
                if (data.Length + count > MaxResponseBytes)
                    throw new ProtocolException("Combined update response exceeds the size limit.");
                data.Write(buffer, 0, count);
            }
            return ParseResponse(new UTF8Encoding(false, true).GetString(data.ToArray())) with { QueryIdentity = identity };
        }
        finally { if (ownsClient) http.Dispose(); }
    }
}
