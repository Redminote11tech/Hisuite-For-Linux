namespace HiSuitePort.Core.Tests;

public sealed class OtaProxyTargetTests
{
    private static OtaProxyTarget Target() => new("NAM-AL00", "all-cn", "C00",
        new("NAM-LGRP1-CHN 103.0.0.308", "NAM-AL00-CUST 103.0.0.300(C00)", "NAM-AL00-PRELOAD 103.0.0.7(C00R2)"));
    private static OtaCheckProfile Phone() => new(new() { ["DeviceName"] = "NAM-AL00",
        ["VendorCountry"] = "all-cn", ["C_Version"] = "C00", ["deviceId"] = "SERIAL", ["BoardID"] = "8554" }, "NAM-AL00-all-cn:", true);

    [Fact]
    public void TargetQueryPreservesPhoneIdentityAndDoesNotChangeDefaultProfile()
    {
        var phone = Phone();
        var profile = Target().Apply(phone);
        Assert.Equal("SERIAL", profile.CommonRules["deviceId"]);
        Assert.Equal("8554", profile.CommonRules["BoardID"]);
        Assert.Equal("NAM-AL00-all-cn", profile.AuthVendor);
        Assert.Equal("NAM-AL00-all-cn:", phone.AuthVendor);
        Assert.NotSame(phone.CommonRules, profile.CommonRules);
    }

    [Fact]
    public void RecoverySelectionIsPreservedInQuery()
    {
        var target = Target() with { PackageType = "full_recovery" };
        string body = OtaUpdateCheck.BuildRequest(target.Apply(Phone()), target.Versions,
            OtaAuthorizationTests.Identity, "PHONE-UDID", new("PKI", "CERT"));
        using var json = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal("full_recovery", json.RootElement.GetProperty("commonRules").GetProperty("PackageType").GetString());
        Assert.Equal(target.Versions.Base, json.RootElement.GetProperty("commonRules").GetProperty("productbaseversion").GetString());
        Assert.Equal("SERIAL", json.RootElement.GetProperty("commonRules").GetProperty("deviceId").GetString());
        Assert.Throws<ProtocolException>(() => OtaProxyTarget.Parse(System.Text.Json.JsonSerializer.Serialize(target with { PackageType = "made-up" })));
    }

    [Fact]
    public void RebrandingIsRejected()
    {
        var phone = Phone(); phone.CommonRules["VendorCountry"] = "hw-eu";
        Assert.Throws<ProtocolException>(() => Target().Apply(phone));
    }

    [Fact]
    public void MissingVersionsAndMismatchedPackageModelsAreRejected()
    {
        Assert.Throws<ProtocolException>(() => OtaProxyTarget.Parse("{}"));
        var target = Target() with { DeviceName = "OTHER" };
        Assert.Throws<ProtocolException>(() => OtaProxyTarget.Parse(System.Text.Json.JsonSerializer.Serialize(target)));
    }
}
