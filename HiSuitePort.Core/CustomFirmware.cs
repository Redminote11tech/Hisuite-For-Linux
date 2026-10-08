using System.Text.Json;
namespace HiSuitePort.Core;

// Public catalogue selectors contain no device identity or authorization material.
public sealed record CustomFirmwareQuery(OtaProxyTarget Selectors, string[] ExpectedVersions,
    int RequestType = 2, bool Rollback = false);
public sealed record CustomFirmwareContext(string Model, string Build, OtaProxyTarget Installed);

public static class CustomFirmware
{
    public static CustomFirmwareContext Context(HiSuiteClient client)
    {
        var device = DeviceSummary.FromFields(client.DeviceInfo());
        var phone = OtaDeviceProfile.Collect(client, "Hisuite_14.0.0.370-Linux", "en-us");
        return new(device.Model, device.Build, new(device.Model, phone.CommonRules["VendorCountry"],
            phone.CommonRules["C_Version"], client.Session!.GetOtaInstalledVersions()));
    }

    internal static void Validate(CustomFirmwareQuery query, OtaProxyTarget installed)
    {
        if (query.RequestType is not (1 or 2) || query.Rollback && query.RequestType != 2)
            throw new ProtocolException("Custom rollback requires the BL rollback query; normal-query rollback is unsupported.");
        var t = OtaProxyTarget.Parse(JsonSerializer.Serialize(query.Selectors));
        if (t.DeviceName != installed.DeviceName || t.VendorCountry != installed.VendorCountry || t.CustC != installed.CustC)
            throw new ProtocolException("Custom firmware must match this phone's model, vendor/country and CUST region.");
        string family = installed.Versions.Base.Split(' ')[0] + " ";
        if (!t.Versions.Base.StartsWith(family, StringComparison.Ordinal))
            throw new ProtocolException("Custom base selector does not match this phone's installed package family.");
        if (query.ExpectedVersions is not { Length: >= 2 and <= 3 } ||
            query.ExpectedVersions.Distinct(StringComparer.Ordinal).Count() != query.ExpectedVersions.Length)
            throw new ProtocolException("Select an exact CUST/preload pair, optionally with an exact base version.");
        foreach (var v in new[] { t.Versions.Base, t.Versions.Cust, t.Versions.Preload }.Concat(query.ExpectedVersions))
        {
            if (string.IsNullOrWhiteSpace(v) || v.Length > 512 || v.Any(char.IsControl))
                throw new ProtocolException("Invalid custom package version.");
            if (v.StartsWith(family, StringComparison.Ordinal)) continue;
            if (!(v.StartsWith(t.DeviceName + "-CUST ", StringComparison.Ordinal) && v.Contains("(" + t.CustC + ")", StringComparison.Ordinal)) &&
                !(v.StartsWith(t.DeviceName + "-PRELOAD ", StringComparison.Ordinal) && v.Contains("(" + t.CustC + "R", StringComparison.Ordinal)))
                throw new ProtocolException("Custom CUST/preload version does not match this model and region.");
        }
        if (!query.ExpectedVersions.Any(v => v.StartsWith(t.DeviceName + "-CUST ", StringComparison.Ordinal)) ||
            !query.ExpectedVersions.Any(v => v.StartsWith(t.DeviceName + "-PRELOAD ", StringComparison.Ordinal)))
            throw new ProtocolException("Custom selection requires both CUST and preload target versions.");
    }

    public static async Task<OfficialOtaOffer> Query(HiSuiteClient client, CustomFirmwareQuery query, CancellationToken ct = default, HttpClient? http = null)
    {
        var context = Context(client);
        Validate(query, context.Installed);
        var phone = OtaDeviceProfile.Collect(client, "Hisuite_14.0.0.370-Linux", "en-us");
        var result = await Check(client.Session!, phone, query, ct, http);
        var offer = Select(context.Model, context.Build, context.Installed, query, result);
        ct.ThrowIfCancellationRequested();
        var (status, directory) = client.ModuleRomDir(ProtocolConsts.RomDirOta, 0);
        if (status != 1 || string.IsNullOrWhiteSpace(directory)) throw new ProtocolException("Phone refused its authorization directory.");
        ct.ThrowIfCancellationRequested();
        Save(client.Session!, result, offer, directory);
        return offer; // Native acceptance occurred; no firmware transfer or install request.
    }

    private static async Task<OtaRecoveryResult> Check(Session session, OtaCheckProfile phone,
        CustomFirmwareQuery query, CancellationToken ct = default, HttpClient? http = null)
    {
        if (query.RequestType == 2)
            return await OtaRecoveryCheck.CheckAsync(session, phone, query.Selectors, ct, http, query.Rollback);
        var result = await OtaUpdateCheck.CheckAsync(session, phone, ct, http, query.Selectors);
        // Adapt metadata only; the signed envelope remains byte-for-byte unchanged.
        var rows = result.Components.Where(c => c.Status == "0").Select(c =>
            new { versionNumber = c.Version, versionId = c.VersionId, url = c.Url }).ToArray();
        return new(result.Status, rows.Length, result.ResponseFields, [], result.AuthorizationEnvelope)
        { VersionList = JsonSerializer.SerializeToElement(rows), QueryIdentity = result.QueryIdentity,
          TargetVersions = query.Selectors.Versions, PhoneProfile = phone };
    }

    internal static OfficialOtaOffer Select(string model, string build, OtaProxyTarget installed,
        CustomFirmwareQuery query, OtaRecoveryResult result)
    {
        Validate(query, installed);
        var offer = OfficialOta.SelectOffer(model, build, installed, result, query.Rollback)
            ?? throw new ProtocolException("Huawei returned no eligible custom package set. Catalogue availability is not authorization.");
        if (query.ExpectedVersions.Any(v => !offer.Packages.Any(p => p.VersionNumber == v)))
            throw new ProtocolException("Huawei authorized different firmware from the custom selection. Nothing was downloaded.");
        // Validate the offered base/model/region too, independently of query selectors.
        Validate(new(offer.Target, offer.Packages.Select(p => p.VersionNumber).ToArray(), query.RequestType, query.Rollback), installed);
        return offer with { CustomQuery = query };
    }

    private static void Save(Session session, OtaRecoveryResult result, OfficialOtaOffer offer, string directory)
    {
        var targets = offer.Packages.Select(p => new OtaAuthorizationTarget(p.VersionNumber, p.VersionId)).ToArray();
        if (offer.Rollback) OtaRecoveryCheck.VerifyRollbackAndSave(session, result, directory, offer.Target, targets);
        else OtaRecoveryCheck.VerifyAndSave(session, result, directory, offer.Target, targets);
    }

    internal static async Task Provision(HiSuiteClient client, CustomFirmwareQuery query,
        OtaProxyTarget selected, OtaAuthorizationTarget[] targets, string directory, HttpClient? http)
    {
        var context = Context(client);
        Validate(query, context.Installed);
        var phone = OtaDeviceProfile.Collect(client, "Hisuite_14.0.0.370-Linux", "en-us");
        var result = await Check(client.Session!, phone, query, http: http);
        var fresh = Select(context.Model, context.Build, context.Installed, query, result);
        if (fresh.Target.Versions != selected.Versions || !fresh.Packages.Select(p => (p.VersionNumber, p.VersionId))
            .SequenceEqual(targets.Select(t => (t.VersionNumber, t.VersionId!))))
            throw new ProtocolException("Custom firmware authorization changed. Select and stage the package set again.");
        Save(client.Session!, result, fresh, directory);
    }
}
