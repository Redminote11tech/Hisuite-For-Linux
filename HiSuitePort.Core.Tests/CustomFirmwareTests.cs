using System.Text;
using System.Text.Json;
namespace HiSuitePort.Core.Tests;

public sealed class CustomFirmwareTests
{
    private static readonly OtaProxyTarget Installed = new("MOCK", "all-cn", "C00", new("MOCK-LGRP 1", "MOCK-CUST 1(C00)", "MOCK-PRELOAD 1(C00R2)"));
    private static readonly string[] Expected = ["MOCK-LGRP 2", "MOCK-CUST 2(C00)", "MOCK-PRELOAD 2(C00R2)"];
    private static CustomFirmwareQuery Selection => new(Installed, Expected);

    [Theory]
    [InlineData("region")]
    [InlineData("base-family")]
    [InlineData("target-region")]
    [InlineData("missing-preload")]
    [InlineData("wrong-route")]
    [InlineData("normal-rollback")]
    public void InvalidSelectionsBlockBeforeNetwork(string fault)
    {
        var q = fault switch
        {
            "region" => Selection with { Selectors = Installed with { VendorCountry = "hw-eu" } },
            "base-family" => Selection with { Selectors = Installed with { Versions = Installed.Versions with { Base = "OTHER 1" } } },
            "target-region" => Selection with { ExpectedVersions = [Expected[0], "MOCK-CUST 2(C10)", Expected[2]] },
            "missing-preload" => Selection with { ExpectedVersions = Expected[..2] },
            "wrong-route" => Selection with { RequestType = 7 },
            _ => Selection with { RequestType = 1, Rollback = true }
        };
        Assert.Throws<ProtocolException>(() => CustomFirmware.Validate(q, Installed));
    }
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void SelectedTargetsRequireExactApprovedVersionsAndIds(bool differentVersion, bool wrongId, bool rejected)
    {
        var versions = differentVersion ? new[] { "MOCK-LGRP 3", "MOCK-CUST 3(C00)", "MOCK-PRELOAD 3(C00R2)" } : Expected;
        string data = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        { approvedVersionList = versions.Select((v, i) => new { versionNumber = v, versionId = (1000+i).ToString(), status = rejected ? "1" : "0" }) })));
        var result = OtaRecoveryCheck.ParseResponse(JsonSerializer.Serialize(new { status = "0", authorizeResult = "data="+data+"&sign=mock&cert=mock",
            versionList = versions.Select((v,i) => new { versionNumber = v, versionId = wrongId ? "wrong" : (1000+i).ToString(), url = "https://update.dbankcdn.com/test/"+i+"/full/" }) }));
        if (differentVersion || wrongId || rejected) Assert.Throws<ProtocolException>(() => CustomFirmware.Select("MOCK", "MOCK 1", Installed, Selection, result));
        else { var offer = CustomFirmware.Select("MOCK", "MOCK 1", Installed, Selection, result); Assert.Equal(Selection, offer.CustomQuery); Assert.Equal(Expected, offer.Packages.Select(p => p.VersionNumber)); }
    }
    [Fact]
    public void CatalogueKeepsTargetsSelectorsAndRouteSeparateAndAcceptsCompleteRowsOnly()
    {
        string row = JsonSerializer.Serialize(new object[] { "MOCK", "C00 - all-cn", Expected[1..], new[] { new[] { Installed.Versions.Base, Installed.Versions.Cust, Installed.Versions.Preload } }, 2, 1 });
        var entries = CustomFirmwareCatalog.ParseDecoded("["+row+",[\"truncated");
        var entry = Assert.Single(entries);
        Assert.Equal(Expected[1..], entry.ExpectedVersions);
        Assert.Equal(Installed.Versions, Assert.Single(entry.Selectors));
        Assert.Equal("full_recovery", entry.PackageType);
        CustomFirmware.Validate(entry.Choose(0), Installed);
        Assert.Equal(2, entry.RequestType);
    }
    [Fact]
    public void CatalogueDictionaryResetMatchesTheWebsiteWorker()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        string Code(int c) => new string([alphabet[c & 63], alphabet[(c >> 6) & 63], alphabet[(c >> 12) & 63]]);
        const int beforeReset = (1 << 18) - 256;
        string input = string.Concat(Enumerable.Repeat(Code('A' + 24), beforeReset)) + Code('B' + 24) + Code(256);
        Assert.Equal(new string('A', beforeReset) + "BAB", FirmwareSearch.LzwDecode(input));
        Assert.Throws<ProtocolException>(() => FirmwareSearch.LzwDecode(input, 100));
    }

    [Fact]
    public void SerializedCustomPlanKeepsSelectorsButContainsNoDeviceSecrets()
    {
        var plan = new OtaBundlePlan("MOCK", "MOCK 1", [], Installed) { CustomQuery = Selection };
        string json = JsonSerializer.Serialize(plan);
        Assert.Equal(Selection.Selectors, JsonSerializer.Deserialize<OtaBundlePlan>(json)!.CustomQuery!.Selectors);
        Assert.DoesNotContain("deviceToken", json);
        Assert.DoesNotContain("Certificate", json);
    }
}
