namespace HiSuitePort.Core.Tests;

public sealed class OtaDeviceProfileTests
{
    private static Dictionary<int, object> Fields() => new()
    {
        [9] = "C00", [10] = "D2", [11] = "WRONG-CUST", [12] = "WRONG-OPERATOR",
        [13] = "EmotionUI", [14] = "cn", [15] = "all", [17] = "IMSI",
        [24] = "8 GB", [25] = "128 GB", [26] = "8", [47] = "PHONE-SERIAL"
    };

    [Fact]
    public void ProfileUsesPhoneSerialRegionAndExactCapacityStrings()
    {
        var profile = OtaDeviceProfile.Create(Fields(), new Dictionary<string, string>(), "NAM-AL00",
            "\"BoardID\":\"BOARD\",\"PLMN\":\"46000\",", "Linux", "en-us");
        Assert.Equal("PHONE-SERIAL", profile.CommonRules["deviceId"]);
        Assert.Equal("all-cn", profile.CommonRules["VendorCountry"]);
        Assert.Equal("NAM-AL00-all-cn:", profile.AuthVendor);
        Assert.Equal("|cn|all|N|EmotionUI|8 GB|128 GB|8", profile.CommonRules["SaleInfo"]);
        Assert.Equal("46000", profile.CommonRules["PLMN"]);
        Assert.Equal("BOARD", profile.CommonRules["BoardID"]);
        Assert.True(profile.IncludePki);
    }

    [Fact]
    public void PropertiesOverrideRegionAndCVersionWithoutChangingSaleInfo()
    {
        var profile = OtaDeviceProfile.Create(Fields(), new Dictionary<string, string>
            { ["ro.product.VendorCountry.rely"] = "vendor/country", ["ro.hw_sc.cversion"] = "C99" },
            "PRODUCT", "", "Linux", "en-us");
        Assert.Equal("vendor-country", profile.CommonRules["VendorCountry"]);
        Assert.Equal("C99", profile.CommonRules["C_Version"]);
        Assert.StartsWith("|cn|all|", profile.CommonRules["SaleInfo"]);
        Assert.Equal("00000", profile.CommonRules["BoardID"]);
        Assert.Equal("00000", profile.CommonRules["PLMN"]);
    }

    [Fact]
    public void EmptyPlmnFallsBackToOemImsiBeforeStockSentinel()
    {
        var profile = OtaDeviceProfile.Create(Fields(), new Dictionary<string, string>(), "PRODUCT",
            "\"PLMN\":\"\",\"IMSI\":\"OEM-NETWORK\",", "Linux", "en-us");
        Assert.Equal("OEM-NETWORK", profile.CommonRules["PLMN"]);
    }

    [Fact]
    public void MissingSerialIsNotReplacedWithModelOrAuthIdentity()
    {
        var fields = Fields(); fields.Remove(47);
        Assert.Throws<ProtocolException>(() => OtaDeviceProfile.Create(fields, new Dictionary<string, string>(),
            "PRODUCT", "", "Linux", "en-us"));
    }

    [Fact]
    public void OemIntegrityHashesExactBytesAndAcceptsUppercaseHex()
    {
        const string raw = "\"BoardID\":\"board\", ";
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)));
        OtaDeviceProfile.VerifyHotaIntegrity(raw, hash);
        OtaDeviceProfile.VerifyHotaIntegrity(raw, hash.ToLowerInvariant());
        Assert.Throws<ProtocolException>(() => OtaDeviceProfile.VerifyHotaIntegrity(raw.TrimEnd(), hash));
        Assert.Throws<ProtocolException>(() => OtaDeviceProfile.VerifyHotaIntegrity(raw, ""));
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("[]")]
    public void MalformedOemMetadataIsRejected(string value) =>
        Assert.Throws<ProtocolException>(() => OtaDeviceProfile.ParseHota(value));
}
