using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HiSuitePort.Core;

public sealed record OtaRecoveryResult(string Status, int VersionCount,
    IReadOnlyList<string> ResponseFields, IReadOnlyList<string> CheckResults,
    string AuthorizationEnvelope)
{
    public JsonElement VersionList { get; init; }
    public bool IsRollbackQuery { get; init; }
    internal UpdateAuthInfo? QueryIdentity { get; init; }
    internal OtaInstalledVersions? TargetVersions { get; init; } // Query selectors, not necessarily the server offer.
    internal OtaCheckProfile? PhoneProfile { get; init; }
}

/// <summary>Stock BL recovery query (HiSuite.exe 0x683050), with same-model
/// Proxy V3 selectors. Querying never stages firmware or requests installation.</summary>
public static class OtaRecoveryCheck
{
    public const string Endpoint = "https://query.hicloud.com/BL/v1/CheckAndAuthorize";
    private const int MaxResponseBytes = 4 * 1024 * 1024;

    public static string BuildRequest(OtaCheckProfile phone, OtaProxyTarget target,
        UpdateAuthInfo identity, string udid, OtaPki pki, string customType = "", bool rollback = false, string factoryVersion = "")
    {
        target.Apply(phone); // Enforce same model, region and CUST.
        if (rollback && (string.IsNullOrWhiteSpace(factoryVersion) || factoryVersion.Length > 4096 || factoryVersion.Any(char.IsControl)))
            throw new ProtocolException("Rollback query requires the phone's factory product version.");
        if (customType == "RP")
            throw new ProtocolException("RP recovery requires vendorCota metadata that is not yet supported.");
        string Value(string key) => phone.CommonRules.GetValueOrDefault(key, "");
        if (new[] { identity.DeviceId, identity.UpdateToken, udid, Value("deviceId"),
            pki.DeviceCertificate, pki.KeyAttestation, target.Versions.Base,
            target.Versions.Cust, target.Versions.Preload }.Any(string.IsNullOrWhiteSpace))
            throw new ProtocolException("Recovery query requires this phone's complete identity, UDID, PKI and three package selectors.");
        string plmn = Value("PLMN");
        if (plmn.Length == 0 || plmn.Any(c => c is < '0' or > '9')) plmn = "00000";
        return JsonSerializer.Serialize(new
        {
            ver = "2", deviceToken = identity.DeviceId, updateToken = identity.UpdateToken,
            deviceInfo = new { deviceId = Value("deviceId"), udid },
            deviceCertificate = pki.DeviceCertificate, keyAttestation = pki.KeyAttestation,
            commonRules = new
            {
                updateAction = rollback ? "rollback" : "recovery", clientType = "HiSuite", clientVersion = "11.0.0.650",
                dVersion = Value("D_version"), devModel = target.DeviceName,
                fingerPrint = "UNKNOWN", vendorCountry = target.VendorCountry.Replace('-', '_'),
                boardID = Value("BoardID") is { Length: > 0 } board ? board : "00000",
                factoryProductVersion = rollback ? factoryVersion : "", plmn, customType = "UNKNOWN"
            },
            versionPackageRules = new[] { target.Versions.Base, target.Versions.Cust, target.Versions.Preload }
                .Select((version, i) => new { versionPackageType = i + 2, versionNumber = version }).ToArray(),
            cotaInfo = new { vendorCota = "DEFAULT", country = "DEFAULT", vendorExpiredTime = "0" }
        });
    }

    public static OtaRecoveryResult ParseResponse(string body)
    {
        if (Encoding.UTF8.GetByteCount(body) > MaxResponseBytes)
            throw new ProtocolException("Recovery query response exceeds the size limit.");
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ProtocolException("Recovery query response is not an object.");
        string Text(JsonElement obj, string key)
        {
            if (!obj.TryGetProperty(key, out var value)) return "";
            if (value.ValueKind == JsonValueKind.String) return value.GetString()!;
            if (value.ValueKind == JsonValueKind.Number) return value.GetRawText();
            throw new ProtocolException("Recovery query has an invalid " + key + ".");
        }
        int versions = 0;
        if (root.TryGetProperty("versionList", out var list))
        {
            if (list.ValueKind != JsonValueKind.Array)
                throw new ProtocolException("Recovery query has an invalid version list.");
            versions = list.GetArrayLength();
            if (versions > 64 || list.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.Object))
                throw new ProtocolException("Recovery query has an invalid version entry.");
        }
        var summaries = new List<string>();
        if (root.TryGetProperty("blVersionCheckResults", out var checks))
        {
            if (checks.ValueKind != JsonValueKind.Array)
                throw new ProtocolException("Recovery query has invalid check results.");
            foreach (var check in checks.EnumerateArray())
            {
                if (check.ValueKind != JsonValueKind.Object)
                    throw new ProtocolException("Recovery query has an invalid check result.");
                summaries.Add("status=" + Text(check, "status") + "; fields=" +
                    string.Join(",", check.EnumerateObject().Select(p => p.Name)));
            }
        }
        string envelope = "";
        if (root.TryGetProperty("authorizeResult", out var auth))
        {
            if (auth.ValueKind != JsonValueKind.String)
                throw new ProtocolException("Recovery query has an invalid authorization envelope.");
            envelope = auth.GetString()!; // Never decode/re-encode signed bytes.
        }
        return new(Text(root, "status"), versions, root.EnumerateObject().Select(p => p.Name).ToArray(), summaries, envelope)
        { VersionList = root.TryGetProperty("versionList", out var metadata) ? metadata.Clone() : default };
    }

    public static async Task<OtaRecoveryResult> CheckAsync(Session session, OtaCheckProfile phone,
        OtaProxyTarget target, CancellationToken ct = default, HttpClient? http = null, bool rollback = false)
    {
        target.Apply(phone);
        if (session.GetUpdateParams4() == "1")
            throw new ProtocolException("Protected ASI recovery queries are not yet supported.");
        string customType = session.ReadOemInfo("POST_CUSTOM_TYPE").TrimEnd('\0');
        if (customType == "RP")
            throw new ProtocolException("RP recovery queries are not yet supported.");
        string factoryVersion = rollback
            ? NormalizeFactoryVersion(session.ReadOemInfo("OEMINFO_FACTORY_PRODUCT_VERSION_TYPE")) : "";
        if (rollback && string.IsNullOrWhiteSpace(factoryVersion))
            throw new ProtocolException("Phone did not supply its factory product version; rollback query not sent.");
        string udid = session.GetOriginalUdid();
        var pki = session.GetOtaPki();
        // Obtain the rotating token last; do not query it again before provisioning.
        var identity = session.GetUpdateAuthInfo(false);
        string body = BuildRequest(phone, target, identity, udid, pki, customType, rollback, factoryVersion);
        bool ownsClient = http == null;
        http ??= FirmwareNetwork.CreateClient(TimeSpan.FromSeconds(30), new HttpClientHandler { AllowAutoRedirect = false });
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.UserAgent.ParseAdd("HiSuite_11.0.0.650");
            request.Headers.Add("x-productId", "SmartPhone");
            request.Headers.Add("x-deviceDescId", phone.CommonRules["deviceId"]);
            request.Headers.Add("x-devModel", target.DeviceName);
            request.Headers.Add("x-requestId", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
                throw new ProtocolException("Recovery query response exceeds the size limit.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var data = new MemoryStream();
            byte[] buffer = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(buffer, ct)) != 0)
            {
                if (data.Length + count > MaxResponseBytes)
                    throw new ProtocolException("Recovery query response exceeds the size limit.");
                data.Write(buffer, 0, count);
            }
            string responseBody = new UTF8Encoding(false, true).GetString(data.ToArray());
            if (!response.IsSuccessStatusCode)
                throw new ProtocolException(DescribeHttpFailure((int)response.StatusCode, responseBody));
            return ParseResponse(responseBody) with
            { QueryIdentity = identity, TargetVersions = target.Versions, PhoneProfile = phone, IsRollbackQuery = rollback };
        }
        finally { if (ownsClient) http.Dispose(); }
    }

    internal static string NormalizeFactoryVersion(string raw)
    {
        // Stock 0x6c4080 reads command461, removes literal 0000, then adds
        // a UI underscore. BL builder 0x683ba0 removes that underscore again.
        string value = raw.TrimEnd('\0');
        if (value.Length > 4096 || value.Any(char.IsControl))
            throw new ProtocolException("Invalid factory product version metadata.");
        return value.Replace("0000", "", StringComparison.Ordinal);
    }

    internal static string DescribeHttpFailure(int httpStatus, string body)
    {
        // Retain bounded server codes without logging tokens/certificates or an
        // arbitrary error message that may echo the sensitive request payload.
        string details = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (string key in new[] { "status", "errorCode" })
                {
                    if (!doc.RootElement.TryGetProperty(key, out var value)) continue;
                    string code = value.ValueKind == JsonValueKind.String ? value.GetString()! :
                        value.ValueKind == JsonValueKind.Number ? value.GetRawText() : "";
                    if (code.Length is > 0 and <= 64 && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                        details += $"; {key}={code}";
                }
            }
        }
        catch (JsonException) { }
        return $"Huawei recovery query returned HTTP {httpStatus}{details}; no authorization saved or installation requested.";
    }

    /// <summary>Validate the exact query binding, then ask the phone's native
    /// verifier to save the unchanged signed envelope. No firmware/reboot.</summary>
    public static void VerifyAndSave(Session session, OtaRecoveryResult result, string otaDirectory, OtaProxyTarget? selectedOffer = null, IReadOnlyList<OtaAuthorizationTarget>? packageTargets = null)
    {
        if (result.IsRollbackQuery)
            throw new ProtocolException("Rollback queries require the explicit rollback provisioning workflow; recovery provisioning is read-only for rollback.");
        VerifyAndSaveCore(session, result, otaDirectory, selectedOffer, packageTargets);
    }

    /// <summary>Explicit rollback authorization only. Does not transfer packages,
    /// set the rollback recovery flag, erase data or reboot.</summary>
    public static void VerifyRollbackAndSave(Session session, OtaRecoveryResult result,
        string otaDirectory, OtaProxyTarget selectedOffer, IReadOnlyList<OtaAuthorizationTarget> packageTargets)
    {
        if (!result.IsRollbackQuery)
            throw new ProtocolException("Rollback provisioning requires a rollback query, not recovery authorization.");
        if (selectedOffer == null || packageTargets == null || packageTargets.Count != 3 ||
            packageTargets.Any(t => string.IsNullOrWhiteSpace(t.VersionId)))
            throw new ProtocolException("Rollback requires an explicit three-package offer and exact Huawei IDs.");
        VerifyAndSaveCore(session, result, otaDirectory, selectedOffer, packageTargets);
    }

    private static void VerifyAndSaveCore(Session session, OtaRecoveryResult result,
        string otaDirectory, OtaProxyTarget? selectedOffer, IReadOnlyList<OtaAuthorizationTarget>? packageTargets)
    {
        var identity = result.QueryIdentity ?? throw new ProtocolException("Authorization has no query identity.");
        var versions = result.TargetVersions ?? throw new ProtocolException("Authorization has no query targets.");
        if (selectedOffer != null)
        {
            selectedOffer.Apply(result.PhoneProfile ?? throw new ProtocolException("Query has no phone profile."));
            // Stock query selectors are installed versions; the server chooses
            // different offered versions. Only an explicit same-device selection
            // changes the expected package tuple, never the signed envelope.
            versions = selectedOffer.Versions;
        }
        OtaAuthorizationTarget[] targets = [new(versions.Base), new(versions.Cust), new(versions.Preload)];
        if (packageTargets != null)
        {
            if (packageTargets.Count != 3 || !packageTargets.Select(t => t.VersionNumber).Order(StringComparer.Ordinal)
                    .SequenceEqual(targets.Select(t => t.VersionNumber).Order(StringComparer.Ordinal)))
                throw new ProtocolException("Local package versions differ from the selected server offer.");
            targets = packageTargets.ToArray();
        }
        OtaAuthorization.ValidateResponse(result.AuthorizationEnvelope, identity, targets);
        session.SaveUpdateAuth(result.AuthorizationEnvelope, OtaAuthorization.RecoveryAuthDirectory(otaDirectory));
    }
}
