namespace HiSuitePort.Core.Tests;

public sealed class DevicePropertiesTests
{
    [Fact]
    public void OtaVersionsPreferInternalVersionAndFallbackPerComponent()
    {
        string[] names = ["base_version", "cust_version", "preload_version",
            "base_version.real", "cust_version.real", "preload_version.real"];
        string[] values = ["BASE 2.0", "CUST 2.0", "PRELOAD 2.0", "BASE 102.0", "", "PRELOAD 102.0"];
        using var device = new MockAgent
        {
            PropertyReply = PbWriter.Concat(values.Select(v => PbWriter.String(2, v))
                .Concat(names.Select(n => PbWriter.String(3, "ro.comp.hl.product_" + n))).ToArray())
        };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        var result = client.Session!.GetOtaInstalledVersions();
        Assert.Equal(new OtaInstalledVersions("BASE 102.0", "CUST 2.0", "PRELOAD 102.0"), result);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("missing-value")]
    [InlineData("wrong-name")]
    [InlineData("wrong-wire-type")]
    public void PropertyRepliesPreserveEmptyValuesAndRejectMisalignment(string scenario)
    {
        using var device = new MockAgent
        {
            PropertyReply = PbWriter.Concat(
                PbWriter.String(2, "NAM-LGRP1-CHN 102.0.1.272"),
                scenario == "missing-value" ? Array.Empty<byte>() :
                    scenario == "wrong-wire-type" ? PbWriter.Varint(2, 1) : PbWriter.String(2, ""),
                PbWriter.String(3, "ro.comp.hl.product_base_version.real"),
                PbWriter.String(3, scenario == "wrong-name" ? "other" : "ro.product.VendorCountry.rely"))
        };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        string[] names = ["ro.comp.hl.product_base_version.real", "ro.product.VendorCountry.rely"];
        if (scenario == "valid")
        {
            var result = client.Session!.GetSystemProperties(names);
            Assert.Equal("NAM-LGRP1-CHN 102.0.1.272", result[names[0]]);
            Assert.Equal("", result[names[1]]);
        }
        else Assert.Throws<ProtocolException>(() => client.Session!.GetSystemProperties(names));
        Assert.Equal(PbWriter.Concat(PbWriter.Varint(1, 57),
            PbWriter.String(2, names[0]), PbWriter.String(2, names[1])), device.PropertyRequest);
        Assert.Equal(0, device.OtaInstallRequests);
    }
}
