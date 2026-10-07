using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace HiSuitePort.Core;

public sealed record OtaAuthorizationTarget(string VersionNumber, string? VersionId = null);
public sealed record OtaApprovalSummary(string VersionNumber, string VersionId, string Status);

/// <summary>Device-bound Huawei authorization. Raw signed envelopes must reach
/// HwOucNative.saveUpdateAuth unchanged; its native signature check is authoritative.</summary>
public static class OtaAuthorization
{
    public const string Endpoint = "https://query.hicloud.com/sp_ard_common/v1/authorize.action";
    private const int MaxResponseBytes = 1024 * 1024;

    public static OtaAuthorizationTarget ReadTarget(string zipPath, string? versionId = null)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entries = zip.Entries.Where(e => e.FullName == "VERSION.mbn").ToArray();
        if (entries.Length != 1 || entries[0].Length is <= 0 or > 4096)
            throw new ProtocolException("Firmware ZIP must contain exactly one bounded VERSION.mbn.");
        using var reader = new StreamReader(entries[0].Open(), new UTF8Encoding(false, true));
        string version = reader.ReadToEnd().Trim();
        if (version.Length == 0 || version.Any(char.IsControl))
            throw new ProtocolException("Firmware VERSION.mbn is invalid.");
        return new(version, versionId);
    }

    public static string BuildRequest(UpdateAuthInfo identity, string vendor,
        IReadOnlyList<OtaAuthorizationTarget> targets)
    {
        if (string.IsNullOrWhiteSpace(identity.DeviceId) || string.IsNullOrWhiteSpace(identity.UpdateToken))
            throw new ProtocolException("The phone did not provide its OTA identity and update token.");
        ValidateTargets(targets);
        var versions = targets.Select(t =>
        {
            var entry = new Dictionary<string, string> { ["versionNumber"] = t.VersionNumber };
            if (!string.IsNullOrWhiteSpace(t.VersionId)) entry["versionId"] = t.VersionId;
            return entry;
        }).ToArray();
        return JsonSerializer.Serialize(new
        {
            IMEI = "", deviceId = identity.DeviceId, updateToken = identity.UpdateToken,
            vendor, ver = "1", version = versions
        });
    }

    private static void ValidateTargets(IReadOnlyList<OtaAuthorizationTarget> targets)
    {
        if (targets.Count == 0 || targets.Any(t => string.IsNullOrWhiteSpace(t.VersionNumber)) ||
            targets.Select(t => t.VersionNumber).Distinct(StringComparer.Ordinal).Count() != targets.Count)
            throw new ProtocolException("Authorization requires distinct, exact package versions.");
    }

    /// <summary>Check envelope structure and device/package coverage, without
    /// modifying signed bytes or claiming host-side cryptographic verification.</summary>
    public static void ValidateResponse(string raw, UpdateAuthInfo identity,
        IReadOnlyList<OtaAuthorizationTarget> targets)
    {
        ValidateTargets(targets);
        if (Encoding.UTF8.GetByteCount(raw) > MaxResponseBytes)
            throw new ProtocolException("Huawei authorization response exceeds the size limit.");
        string[] fields = raw.Split('&');
        if (fields.Length != 3 || !fields[0].StartsWith("data=", StringComparison.Ordinal) ||
            !fields[1].StartsWith("sign=", StringComparison.Ordinal) || !fields[2].StartsWith("cert=", StringComparison.Ordinal))
            throw new ProtocolException("Huawei did not return a data/sign/cert authorization envelope.");
        if (fields[0].Length == 5 || fields[1].Length == 5 || fields[2].Length == 5)
            throw new ProtocolException("Huawei returned an empty authorization envelope without a rejection reason. Check the request format and firmware version IDs; no installation was requested.");
        JsonDocument document;
        try
        {
            // The native departAuthString consumes literal base64; do not URL-decode/re-encode signed data.
            string data = fields[0][5..];
            byte[] decoded = Convert.FromBase64String(data.PadRight(data.Length + (4 - data.Length % 4) % 4, '='));
            document = JsonDocument.Parse(decoded);
        }
        catch (Exception e) when (e is FormatException or JsonException)
        { throw new ProtocolException("Huawei authorization data is not valid base64 JSON."); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                (root.TryGetProperty("status", out var overall) && !IsZero(overall)))
                throw new ProtocolException("Huawei declined firmware authorization.");
            // Native analyzeAuthString reads deviceToken (or legacy deviceId) and
            // updateToken as root-level strings, not a nested token object.
            string? boundDevice = Text(root, "deviceToken") ?? Text(root, "deviceId");
            if (boundDevice != identity.DeviceId || Text(root, "updateToken") != identity.UpdateToken)
                throw new ProtocolException("Authorization is not bound to this phone's current OTA token.");
            if (!root.TryGetProperty("approvedVersionList", out var approved) || approved.ValueKind != JsonValueKind.Array)
                throw new ProtocolException("Huawei authorization has no approved version list.");
            foreach (var target in targets)
            {
                var matches = approved.EnumerateArray().Where(e => Text(e, "versionNumber") == target.VersionNumber).ToArray();
                if (matches.Length != 1 || !matches[0].TryGetProperty("status", out var status) || !IsZero(status) ||
                    string.IsNullOrWhiteSpace(Text(matches[0], "versionId")) ||
                    (target.VersionId is { Length: > 0 } && Text(matches[0], "versionId") != target.VersionId))
                    throw new ProtocolException("Huawei did not authorize package " + target.VersionNumber + ".");
            }
        }
    }

    /// <summary>Diagnostic metadata only: decoding is not signature verification.
    /// Never return device tokens, certificates or arbitrary server fields.</summary>
    public static IReadOnlyList<OtaApprovalSummary> ReadApprovalSummary(string raw)
    {
        if (Encoding.UTF8.GetByteCount(raw) > MaxResponseBytes)
            throw new ProtocolException("Huawei authorization response exceeds the size limit.");
        string[] fields = raw.Split('&');
        if (fields.Length != 3 || !fields[0].StartsWith("data=", StringComparison.Ordinal) ||
            !fields[1].StartsWith("sign=", StringComparison.Ordinal) || !fields[2].StartsWith("cert=", StringComparison.Ordinal))
            throw new ProtocolException("Huawei did not return a data/sign/cert authorization envelope.");
        try
        {
            string data = fields[0][5..];
            using var document = JsonDocument.Parse(Convert.FromBase64String(data.PadRight(data.Length + (4 - data.Length % 4) % 4, '=')));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("approvedVersionList", out var list) ||
                list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 64)
                throw new ProtocolException("Huawei authorization has no bounded approved version list.");
            string SafeText(JsonElement item, string key)
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(key, out var value)) return "";
                string text = value.ValueKind == JsonValueKind.String ? value.GetString()! :
                    value.ValueKind == JsonValueKind.Number ? value.GetRawText() : "";
                if (text.Length > 512 || text.Any(char.IsControl))
                    throw new ProtocolException("Authorization package metadata is invalid.");
                return text;
            }
            return list.EnumerateArray().Select(item => new OtaApprovalSummary(SafeText(item, "versionNumber"),
                SafeText(item, "versionId"), SafeText(item, "status"))).ToArray();
        }
        catch (Exception e) when (e is FormatException or JsonException)
        { throw new ProtocolException("Huawei authorization data is not valid base64 JSON."); }
    }

    private static bool IsZero(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() == "0" :
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int status) && status == 0;
    private static string? Text(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    public static string RecoveryAuthDirectory(string otaDirectory)
    {
        const string suffix = "/HiSuiteOUC";
        string path = otaDirectory.TrimEnd('/');
        if (!path.StartsWith('/') || !path.EndsWith(suffix, StringComparison.Ordinal) ||
            path.Split('/').Any(p => p is "." or "..") || path.Length <= suffix.Length)
            throw new ProtocolException("Cannot determine the recovery authorization root from the agent's OTA directory.");
        // Recovery selected /data/update, not /data/update/HiSuiteOUC, in the Nova 9 log.
        return path[..^suffix.Length] + "/";
    }

    public static async Task ProvisionAsync(Session session, string vendor,
        IReadOnlyList<OtaAuthorizationTarget> targets, string otaDirectory,
        CancellationToken ct = default, HttpClient? http = null)
    {
        string authDirectory = RecoveryAuthDirectory(otaDirectory);
        ct.ThrowIfCancellationRequested();
        var identity = await Task.Run(() => session.GetUpdateAuthInfo(), ct);
        string request = BuildRequest(identity, vendor, targets);
        bool ownsClient = http == null;
        http ??= FirmwareNetwork.CreateClient(TimeSpan.FromSeconds(30), new HttpClientHandler { AllowAutoRedirect = false });
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            { Content = new StringContent(request, Encoding.UTF8, "application/json") };
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
                throw new ProtocolException("Huawei authorization response exceeds the size limit.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var bytes = new MemoryStream();
            byte[] buffer = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(buffer, ct)) != 0)
            {
                if (bytes.Length + count > MaxResponseBytes) throw new ProtocolException("Huawei authorization response exceeds the size limit.");
                bytes.Write(buffer, 0, count);
            }
            string envelope = new UTF8Encoding(false, true).GetString(bytes.ToArray());
            ValidateResponse(envelope, identity, targets);
            ct.ThrowIfCancellationRequested();
            // Native saveUpdateAuth verifies Huawei's certificate/signature before creating updateauth/update_auth.sa.
            await Task.Run(() => session.SaveUpdateAuth(envelope, authDirectory), ct);
        }
        finally { if (ownsClient) http.Dispose(); }
    }
}
