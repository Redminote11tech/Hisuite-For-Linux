using System.Text.Json;

namespace HiSuitePort.Core;

/// <summary>Explicit HiSuite Proxy V3 normal-query selectors. These select a
/// target in the server query; they are not claims about installed versions.</summary>
public sealed record OtaProxyTarget(string DeviceName, string VendorCountry, string CustC,
    OtaInstalledVersions Versions, string PackageType = "full")
{
    public static OtaProxyTarget Parse(string json)
    {
        if (json.Length > 65536) throw new ProtocolException("OTA target selection exceeds the size limit.");
        var target = JsonSerializer.Deserialize<OtaProxyTarget>(json)
            ?? throw new ProtocolException("Invalid OTA target selection.");
        if (target.Versions == null || new[] { target.DeviceName, target.VendorCountry, target.CustC,
            target.Versions.Base, target.Versions.Cust, target.Versions.Preload }.Any(string.IsNullOrWhiteSpace))
            throw new ProtocolException("OTA target selection needs all three package versions and the model/region.");
        if (target.PackageType is not ("full" or "full_recovery"))
            throw new ProtocolException("Unsupported target query package type.");
        if (!target.Versions.Cust.StartsWith(target.DeviceName + "-CUST ", StringComparison.Ordinal) ||
            !target.Versions.Preload.StartsWith(target.DeviceName + "-PRELOAD ", StringComparison.Ordinal))
            throw new ProtocolException("Target CUST/preload package names do not match the selected model.");
        return target;
    }

    public OtaCheckProfile Apply(OtaCheckProfile phone)
    {
        // This diagnostic implements only same-model/same-region targeting.
        // Preserve actual phone identities, OEM board data, UDID and PKI.
        if (phone.CommonRules.GetValueOrDefault("DeviceName") != DeviceName ||
            phone.CommonRules.GetValueOrDefault("VendorCountry") != VendorCountry ||
            phone.CommonRules.GetValueOrDefault("C_Version") != CustC)
            throw new ProtocolException("Target selection differs from the phone model/region; rebranding is not supported.");
        var common = new Dictionary<string, string>(phone.CommonRules, StringComparer.Ordinal) { ["PackageType"] = PackageType };
        return phone with { CommonRules = common,
            AuthVendor = DeviceName + "-" + VendorCountry };
    }
}
