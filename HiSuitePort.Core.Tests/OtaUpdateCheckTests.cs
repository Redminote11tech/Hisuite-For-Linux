using System.Text.Json;

namespace HiSuitePort.Core.Tests;

public sealed class OtaUpdateCheckTests
{
    [Theory]
    [InlineData(0, "MOCK-UDID")]
    [InlineData(1, "MOCK-UDID")]
    [InlineData(2, "")]
    public void UdidStatusSelectionMatchesStock(long status, string expected)
    {
        using var device = new MockAgent { UdidStatus = status };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        Assert.Equal(expected, client.Session!.GetOriginalUdid());
    }

    private sealed class Handler : HttpMessageHandler
    {
        public string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(OtaUpdateCheck.Endpoint, request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"0\",\"authorizeResult\":\"UNVERIFIED\",\"versionPackageCheckResults\":[]}") };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataCheckUsesSeparatePkiCommandsAndDoesNotProvisionOrInstall(bool targeted)
    {
        string[] keys = ["base_version", "cust_version", "preload_version", "base_version.real", "cust_version.real", "preload_version.real"];
        using var device = new MockAgent
        {
            PropertyReply = PbWriter.Concat(new[] { "BASE2", "CUST2", "PRELOAD2", "BASE102", "CUST102", "PRELOAD102" }
                .Select(v => PbWriter.String(2, v)).Concat(keys.Select(k => PbWriter.String(3, "ro.comp.hl.product_" + k))).ToArray())
        };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        using var handler = new Handler();
        using var http = new HttpClient(handler);
        var profile = new OtaCheckProfile(new() { ["DeviceName"] = "MOCK", ["VendorCountry"] = "all-cn", ["C_Version"] = "C00", ["deviceId"] = "PHONE-SERIAL" }, "MOCK-all-cn:", true);
        var target = targeted ? new OtaProxyTarget("MOCK", "all-cn", "C00", new("TARGET-BASE", "TARGET-CUST", "TARGET-PRELOAD")) : null;
        var result = await OtaUpdateCheck.CheckAsync(client.Session!, profile, http: http, target: target);
        Assert.Equal("UNVERIFIED", result.AuthorizationEnvelope);
        using var doc = JsonDocument.Parse(handler.Body!);
        Assert.Equal("2", doc.RootElement.GetProperty("ver").GetString());
        Assert.Equal("MOCK-PKI-CERT", doc.RootElement.GetProperty("deviceCertificate").GetString());
        Assert.Equal("PHONE-SERIAL", doc.RootElement.GetProperty("commonRules").GetProperty("deviceId").GetString());
        Assert.Equal(targeted ? "TARGET-BASE" : "BASE102", doc.RootElement.GetProperty("versionPackageRules")[0].GetProperty("rules").GetProperty("FirmWare").GetString());
        Assert.Equal(targeted ? "MOCK-all-cn" : "MOCK-all-cn:", doc.RootElement.GetProperty("authVendor").GetString());
        Assert.False(device.ProtectedIdentityRequested);
        Assert.Null(device.SavedAuthEnvelope);
        Assert.Equal(0, device.OtaInstallRequests);
        Assert.Empty(device.ReceivedPush);
    }

    [Theory]
    [InlineData("")]
    [InlineData("PHONE-UDID")]
    public void CombinedQueryUsesCurrentVersionsAndSeparatesHttpVersionFromIdentityApi(string udid)
    {
        var profile = new OtaCheckProfile(new() { ["productbaseversion"] = "wrong-display-version" }, "MOCK-all-cn:", true);
        var current = new OtaInstalledVersions("BASE 102.0", "CUST 102.0", "PRELOAD 102.0");
        string body = OtaUpdateCheck.BuildRequest(profile, current, OtaAuthorizationTests.Identity, udid, new("attestation", "certificate"));
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal(udid.Length > 0 ? "2" : "1", root.GetProperty("ver").GetString());
        Assert.Equal(OtaAuthorizationTests.Identity.DeviceId, root.GetProperty(udid.Length > 0 ? "deviceToken" : "deviceId").GetString());
        Assert.Equal("BASE 102.0", root.GetProperty("commonRules").GetProperty("productbaseversion").GetString());
        Assert.Equal("full", root.GetProperty("commonRules").GetProperty("PackageType").GetString());
        var rules = root.GetProperty("versionPackageRules");
        Assert.Equal(3, rules.GetArrayLength());
        Assert.Equal(4, rules[2].GetProperty("versionPackageType").GetInt32());
        Assert.Equal("PRELOAD 102.0", rules[2].GetProperty("rules").GetProperty("FirmWare").GetString());
        Assert.Equal("certificate", root.GetProperty("deviceCertificate").GetString());
        Assert.Equal("wrong-display-version", profile.CommonRules["productbaseversion"]);
    }

    [Fact]
    public void CombinedResponseKeepsServerIdsSeparateFromOpaqueUrlAndPreservesEnvelope()
    {
        string envelope = "data=SIGNED+DATA==&sign=SIGNATURE&cert=CERT";
        string body = JsonSerializer.Serialize(new
        {
            status = "0", authorizeResult = envelope,
            versionPackageCheckResults = new[] { new { status = "hasfullpackage", versionPackageType = 2,
                components = new[] { new { versionID = "987654", version = "BASE 103.0", name = "base", url = "https://update.dbankcdn.com/download/data/pub/v3/opaque/" } } } }
        });
        var result = OtaUpdateCheck.ParseResponse(body);
        Assert.Equal(envelope, result.AuthorizationEnvelope);
        Assert.Equal("987654", Assert.Single(result.Components).VersionId);
    }

    [Fact]
    public void EmptyOffersRetainEachServerPackageStatus()
    {
        var result = OtaUpdateCheck.ParseResponse("{\"status\":\"1\",\"versionPackageCheckResults\":[{\"status\":\"1\",\"versionPackageType\":2},{\"status\":\"1\",\"versionPackageType\":3,\"checkEnd\":\"1\"}]}");
        Assert.Empty(result.Components);
        Assert.Equal(2, result.PackageResults.Count);
        Assert.Equal("1", result.PackageResults[1].CheckEnd);
        Assert.Equal(new[] { "status", "versionPackageCheckResults" }, result.ResponseFields);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"versionPackageCheckResults\":{}}")]
    [InlineData("{\"versionPackageCheckResults\":[{\"versionPackageType\":\"2\"}]}")]
    public void MalformedResponseIsRejected(string body) =>
        Assert.Throws<ProtocolException>(() => OtaUpdateCheck.ParseResponse(body));
}
