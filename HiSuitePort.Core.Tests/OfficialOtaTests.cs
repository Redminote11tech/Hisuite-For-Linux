using System.Text;
using System.Text.Json;

namespace HiSuitePort.Core.Tests;

public sealed class OfficialOtaTests
{
    private static readonly OtaProxyTarget Installed = new("MOCK", "all-cn", "C00",
        new("MOCK-LGRP 1", "MOCK-CUST 1(C00)", "MOCK-PRELOAD 1(C00R2)"));

    private static OtaRecoveryResult Response(bool omitPreload = false, bool wrongId = false, bool duplicate = false)
    {
        string[] versions = ["MOCK-LGRP 2", "MOCK-CUST 2(C00)", "MOCK-PRELOAD 2(C00R2)"];
        var approved = versions.Select((v, i) => new { versionNumber = v, versionId = "id" + i, status = "0" });
        string data = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { approvedVersionList = approved })));
        var rows = versions.Take(omitPreload ? 2 : 3).Select((v, i) => new
        { versionNumber = v, versionId = wrongId ? "wrong" : "id" + i, url = "http://update.dbankcdn.com/test/" + i + "/" }).ToList();
        if (duplicate) rows.Add(rows[0]);
        return OtaRecoveryCheck.ParseResponse(JsonSerializer.Serialize(new
        { status = "0", versionList = rows, authorizeResult = "data=" + data + "&sign=fake&cert=fake" }));
    }

    [Fact]
    public void OnlyExactApprovedTupleIsOfferedAndCdnUsesHttps()
    {
        var offer = OfficialOta.SelectOffer("MOCK", "MOCK 1", Installed, Response(), true)!;
        Assert.True(offer.Rollback);
        Assert.Equal("MOCK-LGRP 2", offer.Target.Versions.Base);
        Assert.Equal(new[] { "id0", "id1", "id2" }, offer.Packages.Select(p => p.VersionId));
        Assert.All(offer.Packages, p => Assert.StartsWith("https://update.dbankcdn.com/", p.Url));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void IncompleteMismatchedOrAmbiguousOffersStopBeforeDownload(bool missing, bool wrongId, bool duplicate) =>
        Assert.Throws<ProtocolException>(() => OfficialOta.SelectOffer("MOCK", "MOCK 1", Installed, Response(missing, wrongId, duplicate), false));

    [Theory]
    [InlineData("https://evil.example/file.zip")]
    [InlineData("https://user@update.dbankcdn.com/file.zip")]
    [InlineData("file:///tmp/test.zip")]
    [InlineData("https://update.dbankcdn.com:8443/file.zip")]
    public void UnexpectedCdnDestinationsAreRejected(string url) =>
        Assert.Throws<ProtocolException>(() => OfficialOta.SecureCdn(url));
}
