using System.Text;
using System.Text.Json;

namespace HiSuitePort.Core.Tests;

public sealed class OtaRecoveryCheckTests
{
    private static readonly OtaCheckProfile Phone = new(new()
    {
        ["DeviceName"] = "MOCK", ["VendorCountry"] = "all-cn", ["C_Version"] = "C00",
        ["deviceId"] = "PHONE-SERIAL", ["D_version"] = "D260", ["BoardID"] = "8554", ["PLMN"] = "bad"
    }, "MOCK-all-cn:", true);
    private static readonly OtaProxyTarget Target = new("MOCK", "all-cn", "C00", new("BASE 103", "MOCK-CUST 103(C00)", "MOCK-PRELOAD 103(C00R2)"));

    private sealed class Handler(string reply) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(OtaRecoveryCheck.Endpoint, request.RequestUri!.AbsoluteUri);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            Assert.Equal("PHONE-SERIAL", Assert.Single(request.Headers.GetValues("x-deviceDescId")));
            Assert.Equal("MOCK", Assert.Single(request.Headers.GetValues("x-devModel")));
            Assert.Equal("SmartPhone", Assert.Single(request.Headers.GetValues("x-productId")));
            Assert.Matches("^[A-F0-9]{32}$", Assert.Single(request.Headers.GetValues("x-requestId")));
            using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
            Assert.Equal("MOCK-PKI-CERT", doc.RootElement.GetProperty("deviceCertificate").GetString());
            Assert.Equal("PHONE-SERIAL", doc.RootElement.GetProperty("deviceInfo").GetProperty("deviceId").GetString());
            Assert.Equal("MOCK-UDID", doc.RootElement.GetProperty("deviceInfo").GetProperty("udid").GetString());
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(reply) };
        }
    }

    [Fact]
    public void HttpFailureRetainsServerCodesWithoutEchoingSensitivePayload()
    {
        string message = OtaRecoveryCheck.DescribeHttpFailure(401,
            "{\"status\":\"-1\",\"errorCode\":\"42\",\"errMsg\":\"token=SECRET\",\"authorizeResult\":\"SECRET\"}");
        Assert.Contains("HTTP 401; status=-1; errorCode=42", message);
        Assert.DoesNotContain("SECRET", message);
        Assert.DoesNotContain("errMsg", message);
    }

    [Fact]
    public void RecoverySchemaUsesTargetSelectorsAndStockDefaults()
    {
        using var doc = JsonDocument.Parse(OtaRecoveryCheck.BuildRequest(Phone, Target,
            OtaAuthorizationTests.Identity, "own-udid", new("own-attestation", "own-cert")));
        var root = doc.RootElement;
        Assert.Equal(OtaAuthorizationTests.Identity.DeviceId, root.GetProperty("deviceToken").GetString());
        Assert.False(root.TryGetProperty("authVendor", out _));
        var common = root.GetProperty("commonRules");
        Assert.Equal("recovery", common.GetProperty("updateAction").GetString());
        Assert.Equal("all_cn", common.GetProperty("vendorCountry").GetString());
        Assert.Equal("", common.GetProperty("factoryProductVersion").GetString());
        Assert.Equal("00000", common.GetProperty("plmn").GetString());
        Assert.Equal("8554", common.GetProperty("boardID").GetString());
        Assert.Equal("BASE 103", root.GetProperty("versionPackageRules")[0].GetProperty("versionNumber").GetString());
        Assert.False(root.GetProperty("versionPackageRules")[0].TryGetProperty("rules", out _));
        Assert.Equal("DEFAULT", root.GetProperty("cotaInfo").GetProperty("vendorCota").GetString());
    }

    [Fact]
    public void RollbackQueryUsesFactoryMetadataAndSeparateAction()
    {
        string factory = OtaRecoveryCheck.NormalizeFactoryVersion("NAM-AL00 102.0.1.0000156\0");
        Assert.Equal("NAM-AL00 102.0.1.156", factory);
        using var doc = JsonDocument.Parse(OtaRecoveryCheck.BuildRequest(Phone, Target,
            OtaAuthorizationTests.Identity, "own-udid", new("own-attestation", "own-cert"),
            rollback: true, factoryVersion: factory));
        var common = doc.RootElement.GetProperty("commonRules");
        Assert.Equal("rollback", common.GetProperty("updateAction").GetString());
        Assert.Equal(factory, common.GetProperty("factoryProductVersion").GetString());
    }

    [Fact]
    public void MissingFactoryVersionCannotProduceRollbackRequest()
    {
        Assert.Throws<ProtocolException>(() => OtaRecoveryCheck.BuildRequest(Phone, Target,
            OtaAuthorizationTests.Identity, "own-udid", new("own-attestation", "own-cert"), rollback: true));
        Assert.Throws<ProtocolException>(() => OtaRecoveryCheck.NormalizeFactoryVersion("bad\nvalue"));
    }

    [Fact]
    public void RollbackResultCannotBeProvisionedByRecoveryWorkflow()
    {
        var result = OtaRecoveryCheck.ParseResponse("{}") with { IsRollbackQuery = true };
        var error = Assert.Throws<ProtocolException>(() => OtaRecoveryCheck.VerifyAndSave(null!, result, "/data/update/HiSuiteOUC"));
        Assert.Contains("read-only", error.Message);
    }

    [Fact]
    public void RollbackProvisioningRejectsRecoveryQueryBeforeWriting()
    {
        var result = OtaRecoveryCheck.ParseResponse("{}");
        Assert.Throws<ProtocolException>(() => OtaRecoveryCheck.VerifyRollbackAndSave(null!, result,
            "/data/update/HiSuiteOUC", Target, []));
    }

    [Fact]
    public void RollbackProvisioningRequiresExactPackageIdsBeforeWriting()
    {
        var result = OtaRecoveryCheck.ParseResponse("{}") with { IsRollbackQuery = true };
        Assert.Throws<ProtocolException>(() => OtaRecoveryCheck.VerifyRollbackAndSave(null!, result,
            "/data/update/HiSuiteOUC", Target,
            [new(Target.Versions.Base), new(Target.Versions.Cust), new(Target.Versions.Preload)]));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"versionList\":{}}") ]
    [InlineData("{\"versionList\":[1]}")]
    [InlineData("{\"blVersionCheckResults\":[1]}")]
    [InlineData("{\"authorizeResult\":1}")]
    public void InvalidResponsesAreRejected(string json) =>
        Assert.Throws<ProtocolException>(() => OtaRecoveryCheck.ParseResponse(json));

    [Fact]
    public void ExportableFirmwareMetadataSurvivesParserLifetimeWithoutAuthorization()
    {
        var result = OtaRecoveryCheck.ParseResponse("{\"versionList\":[{\"versionId\":\"public-id\",\"url\":\"https://update.dbankcdn.com/path/\"}],\"authorizeResult\":\"SECRET-ENVELOPE\"}");
        string export = JsonSerializer.Serialize(new { versionList = result.VersionList });
        Assert.Contains("public-id", export);
        Assert.DoesNotContain("SECRET", export);
        Assert.Equal(JsonValueKind.Array, result.VersionList.ValueKind);
    }

    [Fact]
    public void RecoveryResponsePreservesEnvelopeAndSeparateResultArrays()
    {
        var result = OtaRecoveryCheck.ParseResponse("{\"status\":\"0\",\"versionList\":[{}],\"blVersionCheckResults\":[{\"status\":\"1\",\"blVersionInfo\":{}}],\"authorizeResult\":\"data=a+b==&sign=s&cert=c\"}");
        Assert.Equal(1, result.VersionCount);
        Assert.Contains("blVersionInfo", Assert.Single(result.CheckResults));
        Assert.Equal("data=a+b==&sign=s&cert=c", result.AuthorizationEnvelope);
    }

    [Theory]
    [InlineData("RP", "")]
    [InlineData("", "1")]
    public async Task UnsupportedPhoneCapabilitiesStopBeforeHttpOrWrites(string custom, string asi)
    {
        using var device = new MockAgent { PostCustomType = custom, UpdateParams4 = asi };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        using var handler = new Handler("{}");
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<ProtocolException>(() => OtaRecoveryCheck.CheckAsync(client.Session!, Phone, Target, http: http));
        Assert.Equal(0, handler.Calls);
        Assert.Null(device.SavedAuthEnvelope);
        Assert.Equal(0, device.OtaInstallRequests);
    }

    [Fact]
    public async Task StockInstalledSelectorsRequireExplicitSelectionOfDifferentServerOffer()
    {
        using var device = new MockAgent();
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        var installed = Target with { Versions = new("BASE 102", "MOCK-CUST 102(C00)", "MOCK-PRELOAD 102(C00R2)") };
        string data = JsonSerializer.Serialize(new
        {
            deviceToken = OtaAuthorizationTests.Identity.DeviceId, updateToken = OtaAuthorizationTests.Identity.UpdateToken,
            approvedVersionList = new[] { Target.Versions.Base, Target.Versions.Cust, Target.Versions.Preload }
                .Select((v, i) => new { versionNumber = v, versionId = (1000 + i).ToString(), status = "0" })
        });
        string envelope = "data=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(data)) + "&sign=FAKE&cert=FAKE";
        using var handler = new Handler(JsonSerializer.Serialize(new { status = "0", authorizeResult = envelope }));
        using var http = new HttpClient(handler);
        var result = await OtaRecoveryCheck.CheckAsync(client.Session!, Phone, installed, http: http);
        Assert.Throws<ProtocolException>(() => OtaRecoveryCheck.VerifyAndSave(client.Session!, result, "/data/update/HiSuiteOUC"));
        Assert.Throws<ProtocolException>(() => OtaRecoveryCheck.VerifyAndSave(client.Session!, result, "/data/update/HiSuiteOUC", Target with { VendorCountry = "hw-eu" }));
        Assert.Null(device.SavedAuthEnvelope);
        OtaRecoveryCheck.VerifyAndSave(client.Session!, result, "/data/update/HiSuiteOUC", Target);
        Assert.Equal(envelope, device.SavedAuthEnvelope);
        Assert.Equal(0, device.OtaInstallRequests);
        Assert.Empty(device.ReceivedPush);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryIsReadOnlyAndProvisioningChecksExactThreePackageBinding(bool valid)
    {
        using var device = new MockAgent();
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        var versions = new[] { Target.Versions.Base, Target.Versions.Cust, Target.Versions.Preload };
        string data = JsonSerializer.Serialize(new
        {
            deviceToken = OtaAuthorizationTests.Identity.DeviceId,
            updateToken = valid ? OtaAuthorizationTests.Identity.UpdateToken : "STALE-TOKEN",
            approvedVersionList = versions.Select((v, i) => new { versionNumber = v, versionId = (1000 + i).ToString(), status = "0" })
        });
        string envelope = "data=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(data)) + "&sign=FAKE&cert=FAKE";
        using var handler = new Handler(JsonSerializer.Serialize(new { status = "0", authorizeResult = envelope, versionList = Array.Empty<object>() }));
        using var http = new HttpClient(handler);
        var result = await OtaRecoveryCheck.CheckAsync(client.Session!, Phone, Target, http: http);
        Assert.Null(device.SavedAuthEnvelope);
        if (valid)
        {
            OtaRecoveryCheck.VerifyAndSave(client.Session!, result, "/data/update/HiSuiteOUC/");
            Assert.Equal(envelope, device.SavedAuthEnvelope);
            Assert.Equal("/data/update/", device.SavedAuthPath);
        }
        else
        {
            Assert.Throws<ProtocolException>(() => OtaRecoveryCheck.VerifyAndSave(client.Session!, result, "/data/update/HiSuiteOUC/"));
            Assert.Null(device.SavedAuthEnvelope);
        }
        Assert.False(device.ProtectedIdentityRequested);
        Assert.Equal(0, device.OtaInstallRequests);
        Assert.Empty(device.ReceivedPush);
    }
}
