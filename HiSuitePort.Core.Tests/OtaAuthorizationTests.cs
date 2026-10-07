using System.Net;
using System.Text;
using System.Text.Json;

namespace HiSuitePort.Core.Tests;

public sealed class OtaAuthorizationTests
{
    internal static readonly UpdateAuthInfo Identity = new(0, "MOCK-DEVICE-ID", "MOCK-UPDATE-TOKEN");
    internal static readonly OtaAuthorizationTarget[] Targets = [new("MOCK 2.0", "123456")];

    internal static string Envelope(string? device = null, string? token = null, string status = "0", string version = "MOCK 2.0")
    {
        string json = JsonSerializer.Serialize(new
        {
            deviceToken = device ?? Identity.DeviceId, updateToken = token ?? Identity.UpdateToken,
            approvedVersionList = new[] { new { status, versionId = "123456", versionNumber = version } }
        });
        // Deliberately fake cryptographic material: mocks test plumbing, not Huawei's cryptography.
        return "data=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)) + "&sign=TEST-SIGNATURE&cert=TEST-CERTIFICATE";
    }

    internal sealed class Handler(Func<string> response) : HttpMessageHandler
    {
        public string? RequestBody;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(OtaAuthorization.Endpoint, request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            RequestBody = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK) { Content = new StringContent(response()) };
        }
    }

    [Fact]
    public void ApprovalDiagnosticsExposeOnlyPackageFieldsAndRemainUnverified()
    {
        var entries = OtaAuthorization.ReadApprovalSummary(Envelope(token: "SECRET", status: "2", version: "OTHER 3.0"));
        var entry = Assert.Single(entries);
        Assert.Equal("OTHER 3.0", entry.VersionNumber);
        Assert.Equal("123456", entry.VersionId);
        Assert.Equal("2", entry.Status);
        Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(entries));
        Assert.Throws<ProtocolException>(() => OtaAuthorization.ValidateResponse(Envelope(status: "2"), Identity, Targets));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("unsigned")]
    [InlineData("device")]
    [InlineData("token")]
    [InlineData("denied")]
    [InlineData("version")]
    [InlineData("missing-package")]
    public void InvalidAuthorizationIsRejected(string scenario)
    {
        string raw = scenario switch
        {
            "empty" => "data=&sign=&cert=",
            "unsigned" => "{\"status\":\"0\"}",
            "device" => Envelope(device: "another-phone"),
            "token" => Envelope(token: "stale-token"),
            "denied" => Envelope(status: "1"),
            "version" => Envelope(version: "OTHER 3.0"),
            _ => Envelope()
        };
        var targets = scenario == "missing-package" ? Targets.Concat(new[] { new OtaAuthorizationTarget("CUST 2.0") }).ToArray() : Targets;
        Assert.Throws<ProtocolException>(() => OtaAuthorization.ValidateResponse(raw, Identity, targets));
    }

    [Fact]
    public void RequestUsesRealIdentityAndNeverTreatsV3AsVersionId()
    {
        using var doc = JsonDocument.Parse(OtaAuthorization.BuildRequest(Identity, "MOCK", [new("MOCK 2.0")]));
        Assert.Equal(Identity.DeviceId, doc.RootElement.GetProperty("deviceId").GetString());
        Assert.Equal("MOCK 2.0", doc.RootElement.GetProperty("version")[0].GetProperty("versionNumber").GetString());
        Assert.False(doc.RootElement.GetProperty("version")[0].TryGetProperty("versionId", out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task SignedEnvelopeIsForwardedUnchangedAndNativeFailurePropagates(long nativeStatus)
    {
        using var device = new MockAgent { SaveAuthStatus = nativeStatus };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        string raw = Envelope();
        using var http = new HttpClient(new Handler(() => raw));
        var task = OtaAuthorization.ProvisionAsync(client.Session!, "MOCK", Targets, "/data/update/HiSuiteOUC", http: http);
        if (nativeStatus == 0) await task;
        else await Assert.ThrowsAsync<PimStatusException>(() => task);
        Assert.Equal(raw, device.SavedAuthEnvelope);
        Assert.Equal("/data/update/", device.SavedAuthPath);
        Assert.Equal(0, device.OtaInstallRequests);
    }

    [Fact]
    public async Task EmptyServerResponseDoesNotWriteAuthOrReboot()
    {
        using var device = new MockAgent();
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        using var http = new HttpClient(new Handler(() => "data=&sign=&cert="));
        await Assert.ThrowsAsync<ProtocolException>(() => OtaAuthorization.ProvisionAsync(client.Session!, "MOCK", Targets, "/data/update/HiSuiteOUC", http: http));
        Assert.Null(device.SavedAuthEnvelope);
        Assert.Equal(0, device.OtaInstallRequests);
    }

    [Theory]
    [InlineData("/sdcard/../HiSuiteOUC")]
    [InlineData("/HiSuiteOUC")]
    [InlineData("/data/update/cloud_rom")]
    public void UnknownAuthorizationLayoutRejected(string path) =>
        Assert.Throws<ProtocolException>(() => OtaAuthorization.RecoveryAuthDirectory(path));
}
