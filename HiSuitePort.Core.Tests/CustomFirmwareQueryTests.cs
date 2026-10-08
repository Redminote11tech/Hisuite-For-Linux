using System.Text;
using System.Text.Json;
namespace HiSuitePort.Core.Tests;

public sealed class CustomFirmwareQueryTests
{
    private sealed class Handler(int route, string fault) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(route == 1 ? OtaUpdateCheck.Endpoint : OtaRecoveryCheck.Endpoint, request.RequestUri!.AbsoluteUri);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("MOCK-SERIAL", route == 1 ? json.RootElement.GetProperty("commonRules").GetProperty("deviceId").GetString() : json.RootElement.GetProperty("deviceInfo").GetProperty("deviceId").GetString());
            string[] versions = ["MOCK-LGRP 2.0", "MOCK-TEST-CUST 2.0(C00)", "MOCK-TEST-PRELOAD 2.0(C00R2)"];
            string envelope = "data="+Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {
                deviceToken = fault == "wrong-token" ? "OTHER" : OtaAuthorizationTests.Identity.DeviceId,
                updateToken = OtaAuthorizationTests.Identity.UpdateToken,
                approvedVersionList = versions.Select((v,i) => new { versionNumber=v, versionId=(1000+i).ToString(), status="0" }) })))+"&sign=FAKE&cert=FAKE";
            object result = route == 1 ? new {
                status="0", authorizeResult=envelope,
                versionPackageCheckResults=versions.Select((v,i) => new { versionPackageType=i+2,status="0",components=new[]{new{version=v,versionID=(1000+i).ToString(),name=v,url="https://update.dbankcdn.com/test/"+i+"/full/"}} })
            } : (object)new {
                status="0", authorizeResult=envelope,
                versionList=versions.Select((v,i) => new{versionNumber=v,versionId=(1000+i).ToString(),url="https://update.dbankcdn.com/test/"+i+"/full/"})
            };
            return new(System.Net.HttpStatusCode.OK) { Content=new StringContent(JsonSerializer.Serialize(result)) };
        }
    }
    [Theory]
    [InlineData(1,"valid")]
    [InlineData(2,"valid")]
    [InlineData(1,"wrong-token")]
    [InlineData(2,"wrong-token")]
    [InlineData(1,"native-rejected")]
    [InlineData(2,"native-rejected")]
    public async Task BothRoutesVerifyDeviceBindingAndNativeAcceptanceBeforeDownload(int route,string fault)
    {
        using var device=new MockAgent {
            SaveAuthStatus=fault=="native-rejected" ? 7 : 0,
            PropertyValues=new(){["ro.product.VendorCountry.rely"]="all/cn",["ro.hw_sc.cversion"]="C00",
                ["ro.comp.hl.product_base_version.real"]="MOCK-LGRP 1.0",["ro.comp.hl.product_cust_version.real"]="MOCK-TEST-CUST 1.0(C00)",["ro.comp.hl.product_preload_version.real"]="MOCK-TEST-PRELOAD 1.0(C00R2)"},
            DeviceInfoReply=PbWriter.Concat(PbWriter.String(2,"MOCK-TEST"),PbWriter.String(8,"MOCK 1.0"),PbWriter.String(14,"cn"),PbWriter.String(15,"all"),PbWriter.String(47,"MOCK-SERIAL"))
        };
        using var transport=Transport.Connect("127.0.0.1",device.Port);
        var client=new HiSuiteClient(transport);client.Connect(MockAgent.DeviceCode);
        using var handler=new Handler(route,fault);using var http=new HttpClient(handler);
        var selectors=new OtaProxyTarget("MOCK-TEST","all-cn","C00",new("MOCK-LGRP 1.0","MOCK-TEST-CUST 1.0(C00)","MOCK-TEST-PRELOAD 1.0(C00R2)"));
        var query=new CustomFirmwareQuery(selectors,["MOCK-LGRP 2.0","MOCK-TEST-CUST 2.0(C00)","MOCK-TEST-PRELOAD 2.0(C00R2)"],route);
        if(fault=="native-rejected") await Assert.ThrowsAsync<PimStatusException>(()=>CustomFirmware.Query(client,query,http:http));
        else if(fault=="wrong-token") await Assert.ThrowsAsync<ProtocolException>(()=>CustomFirmware.Query(client,query,http:http));
        else { var offer=await CustomFirmware.Query(client,query,http:http);Assert.NotNull(device.SavedAuthEnvelope);Assert.Equal(query,offer.CustomQuery); }
        Assert.Equal(1,handler.Calls);Assert.Empty(device.ReceivedPush);Assert.Equal(0,device.OtaInstallRequests);
    }
}
