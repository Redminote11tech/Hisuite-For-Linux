using System.Security.Cryptography;
using System.IO.Compression;
using System.Text.Json;
using System.Text;

namespace HiSuitePort.Core.Tests;

public sealed class OtaBundleTests
{
    [Fact]
    public void RecoveryResponseCannotAuthorizeRollbackThroughTheRollbackVerifier()
    {
        using var device = new MockAgent();
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        var offer = new OtaProxyTarget("MOCK-TEST", "all-cn", "C00",
            new("MOCK-LGRP 0.5", "MOCK-TEST-CUST 0.5(C00)", "MOCK-TEST-PRELOAD 0.5(C00R2)"));
        var targets = new[] { offer.Versions.Base, offer.Versions.Cust, offer.Versions.Preload }
            .Select((v, i) => new OtaAuthorizationTarget(v, (1000 + i).ToString())).ToArray();
        var response = new OtaRecoveryResult("0", 3, [], [], "") { IsRollbackQuery = false };
        Assert.Throws<ProtocolException>(() => OtaRecoveryCheck.VerifyRollbackAndSave(client.Session!, response,
            "/data/update/HiSuiteOUC", offer, targets));
        Assert.Null(device.SavedAuthEnvelope);
        Assert.Empty(device.ReceivedPush);
        Assert.Equal(0, device.OtaInstallRequests);
    }

    private sealed class RecoveryHandler(MockAgent device, string envelope) : HttpMessageHandler
    {
        public int Calls;
        public bool RejectRefresh;
        public bool Rollback;
        public bool Custom;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(OtaRecoveryCheck.Endpoint, request.RequestUri!.AbsoluteUri);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("MOCK-TEST", body.RootElement.GetProperty("commonRules").GetProperty("devModel").GetString());
            Assert.Equal(Rollback ? "rollback" : "recovery", body.RootElement.GetProperty("commonRules").GetProperty("updateAction").GetString());
            Assert.Equal(Rollback ? "MOCK-LGRP 0.1" : "", body.RootElement.GetProperty("commonRules").GetProperty("factoryProductVersion").GetString());
            Assert.Equal(Custom ? Rollback ? "MOCK-LGRP 0.5" : "MOCK-LGRP 2.0" : "MOCK-LGRP 1.0", body.RootElement.GetProperty("versionPackageRules")[0].GetProperty("versionNumber").GetString());
            if (Calls == 1)
            {
                Assert.Empty(device.ReceivedPush);
                Assert.Null(device.SavedAuthEnvelope);
            }
            Assert.Equal(0, device.OtaInstallRequests);
            return new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                { status = "0", authorizeResult = RejectRefresh && Calls > 1 ? "data=&sign=&cert=" : envelope,
                  versionList = Custom ? OtaAuthorization.ReadApprovalSummary(envelope).Select((a,i) => new { versionNumber = a.VersionNumber, versionId = (1000+i).ToString(), url = "https://update.dbankcdn.com/test/" + i + "/full/" }).ToArray() : [] }))
            };
        }
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("custom-valid")]
    [InlineData("custom-valid-rollback")]
    [InlineData("custom-refresh-rejected")]
    [InlineData("wrong-package-version")]
    [InlineData("wrong-version-id")]
    [InlineData("missing-version-id")]
    [InlineData("native-rejected")]
    [InlineData("refresh-rejected")]
    [InlineData("valid-rollback")]
    [InlineData("rollback-no-offer")]
    [InlineData("rollback-no-factory-version")]
    public async Task OfficialRecoveryAuthorizesExactPackagesBeforePushAndRefreshesBeforeInstall(string scenario)
    {
        bool custom = scenario.StartsWith("custom-", StringComparison.Ordinal);
        bool rollback = scenario == "custom-valid-rollback" || scenario.StartsWith("rollback-", StringComparison.Ordinal) || scenario == "valid-rollback";
        using var device = new MockAgent
        {
            FactoryProductVersion = scenario == "rollback-no-factory-version" ? "" : "0000MOCK-LGRP 0.1",
            PropertyValues = new()
            {
                ["ro.product.VendorCountry.rely"] = "all/cn", ["ro.hw_sc.cversion"] = "C00",
                ["ro.comp.hl.product_base_version.real"] = "MOCK-LGRP 1.0",
                ["ro.comp.hl.product_cust_version.real"] = "MOCK-TEST-CUST 1.0(C00)",
                ["ro.comp.hl.product_preload_version.real"] = "MOCK-TEST-PRELOAD 1.0(C00R2)"
            },
            DeviceInfoReply = PbWriter.Concat(PbWriter.String(2, "MOCK-TEST"), PbWriter.String(8, "MOCK 1.0"),
                PbWriter.String(14, "cn"), PbWriter.String(15, "all"), PbWriter.String(47, "MOCK-SERIAL"))
        };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        string dir = Path.Combine(Path.GetTempPath(), "hisuite-recovery-bundle-test-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            string target = rollback ? "0.5" : "2.0";
            string[] versions = ["MOCK-LGRP " + target, "MOCK-TEST-CUST " + target + "(C00)", "MOCK-TEST-PRELOAD " + target + "(C00R2)"];
            var offer = new OtaProxyTarget("MOCK-TEST", "all-cn", "C00", new(versions[0], versions[1], versions[2]));
            var packages = versions.Select((v, i) =>
            {
                string path = Path.Combine(dir, "package" + i + ".zip");
                using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    using var writer = new StreamWriter(archive.CreateEntry("VERSION.mbn").Open());
                    writer.Write(scenario == "wrong-package-version" && i == 0 ? "MOCK-LGRP 3.0" : v);
                }
                byte[] data = File.ReadAllBytes(path);
                return new OtaBundlePackage(path, data.Length, Convert.ToHexString(SHA256.HashData(data)),
                    scenario == "missing-version-id" && i == 0 ? null : (1000 + i).ToString());
            }).ToArray();
            string approved = JsonSerializer.Serialize(new
            {
                deviceToken = OtaAuthorizationTests.Identity.DeviceId, updateToken = OtaAuthorizationTests.Identity.UpdateToken,
                approvedVersionList = versions.Select((v, i) => new
                { versionNumber = v, versionId = (scenario == "wrong-version-id" && i == 0 ? 2000 : 1000 + i).ToString(), status = "0" })
            });
            string envelope = "data=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(approved)) + "&sign=FAKE&cert=FAKE";
            using var handler = new RecoveryHandler(device, envelope) { RejectRefresh = scenario.EndsWith("refresh-rejected"), Rollback = rollback, Custom = custom };
            using var http = new HttpClient(handler);
            string planPath = Path.Combine(dir, "plan.json");
            File.WriteAllText(planPath, JsonSerializer.Serialize(new OtaBundlePlan("MOCK-TEST", "MOCK 1.0", packages,
                scenario == "rollback-no-offer" ? null : offer, rollback)
                { CustomQuery = custom ? new(offer, versions, 2, rollback) : null }));
            if (scenario == "native-rejected") device.SaveAuthStatus = 7;
            if (custom || scenario is "valid" or "valid-rollback" or "refresh-rejected")
            {
                var staged = await OtaBundle.Stage(client, planPath, http);
                Assert.Equal(offer, staged.RecoveryOffer);
                Assert.Equal(rollback, staged.Rollback);
                Assert.Equal(envelope, device.SavedAuthEnvelope);
                Assert.Equal("/data/update/", device.SavedAuthPath);
                Assert.Equal(1, handler.Calls);
                if (scenario is "valid" or "valid-rollback" or "custom-valid" or "custom-valid-rollback")
                {
                    await OtaBundle.Install(client, staged, http);
                    Assert.Equal(1, device.OtaInstallRequests);
                    Assert.Equal(rollback, device.OtaInstallRollbackRequested);
                }
                else
                {
                    await Assert.ThrowsAsync<ProtocolException>(() => OtaBundle.Install(client, staged, http));
                    Assert.Equal(0, device.OtaInstallRequests);
                }
                Assert.Equal(2, handler.Calls);
            }
            else
            {
                if (scenario == "native-rejected")
                    await Assert.ThrowsAsync<PimStatusException>(() => OtaBundle.Stage(client, planPath, http));
                else
                    await Assert.ThrowsAsync<ProtocolException>(() => OtaBundle.Stage(client, planPath, http));
                Assert.Empty(device.ReceivedPush);
                Assert.Equal(0, device.OtaInstallRequests);
                Assert.Equal(scenario is "wrong-package-version" or "missing-version-id" or "rollback-no-offer" or "rollback-no-factory-version" ? 0 : 1, handler.Calls);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("wrong-device")]
    [InlineData("local-corrupt")]
    [InlineData("remote-corrupt")]
    [InlineData("native-unavailable")]
    [InlineData("hash-disconnected")]
    [InlineData("full-readback")]
    [InlineData("readback-corrupt")]
    [InlineData("valid")]
    [InlineData("directory-refused")]
    [InlineData("auth-rejected")]
    [InlineData("native-auth-rejected")]
    public async Task StagingVerifiesDeviceAndBothCopiesBeforeInstall(string scenario)
    {
        using var device = new MockAgent();
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        string dir = Path.Combine(Path.GetTempPath(), "hisuite-bundle-test-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            byte[] data = RandomNumberGenerator.GetBytes(4096);
            string zip = Path.Combine(dir, "update.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("VERSION.mbn").Open())) writer.Write("MOCK 2.0");
                using (var stream = archive.CreateEntry("payload").Open()) stream.Write(data);
            }
            data = File.ReadAllBytes(zip);
            using var http = new HttpClient(new OtaAuthorizationTests.Handler(() => OtaAuthorizationTests.Envelope(status: scenario == "auth-rejected" ? "1" : "0")));
            var package = new OtaBundlePackage(zip, data.Length, scenario == "local-corrupt" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(data)));
            var plan = new OtaBundlePlan(scenario == "wrong-device" ? "OTHER" : "MOCK-TEST", "MOCK 1.0", [package]);
            string path = Path.Combine(dir, "plan.json");
            File.WriteAllText(path, JsonSerializer.Serialize(plan));
            if (scenario == "native-auth-rejected") device.SaveAuthStatus = 7;
            if (scenario == "directory-refused") device.DirectoryStatus = 2;
            if (scenario is "remote-corrupt" or "readback-corrupt") device.PullData = new byte[data.Length];
            if (scenario == "native-unavailable") device.HashReplyOverride = "";
            if (scenario == "hash-disconnected") device.CloseOnCommand = 578;
            if (scenario is "valid" or "full-readback")
            {
                var staged = await OtaBundle.Stage(client, path, http, fullReadBackVerification: scenario == "full-readback");
                Assert.Equal(scenario == "full-readback" ? 0 : 1, device.HashRequests);
                Assert.Equal(scenario == "full-readback" ? 1 : 0, device.PullRequests);
                Assert.Equal(0, device.OtaInstallRequests);
                Assert.Equal(data, device.ReceivedPush);
                await OtaBundle.Install(client, staged, http);
                Assert.Equal(1, device.OtaInstallRequests);
            }
            else
            {
                await Assert.ThrowsAnyAsync<Exception>(() => OtaBundle.Stage(client, path, http, fullReadBackVerification: scenario == "readback-corrupt"));
                Assert.Equal(0, device.OtaInstallRequests);
                if (scenario is not ("remote-corrupt" or "native-unavailable" or "readback-corrupt" or "hash-disconnected")) Assert.Empty(device.ReceivedPush);
            }
        }
        finally { Directory.Delete(dir, true); }
    }
}
