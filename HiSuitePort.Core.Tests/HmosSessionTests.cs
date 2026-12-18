using System.Security.Cryptography;
using Xunit;

namespace HiSuitePort.Core.Tests;

public class HmosSessionTests
{
    private static (MockAgent Device, HiSuiteClient Client, Transport Transport) MakeHmosClient()
    {
        var device = new MockAgent { HmosMode = true };
        var t = Transport.Connect("127.0.0.1", device.Port, isHdc: true);
        return (device, new HiSuiteClient(t), t);
    }

    [Fact]
    public void HmosAuthExchange_KeysDeriveIdentically_AndEnablesGcm()
    {
        var (device, cl, t) = MakeHmosClient();
        using (device)
        using (t)
        {
            cl.Connect(MockAgent.DeviceCode);
            Assert.True(cl.Session!.UseGcm);
            Assert.Equal(device.AesKey, cl.Session.AesKey);
            Assert.Equal(device.Token1, cl.Session.Token1);
        }
    }

    [Fact]
    public void HmosAuthExchange_WrongCode_ThrowsAuthRejected()
    {
        var (device, cl, t) = MakeHmosClient();
        using (device)
        using (t)
            Assert.Throws<AuthRejected>(() => cl.Connect("00000000"));
    }

    [Fact]
    public void HmosAuthExchange_BadPeerMac_ThrowsProtocolException()
    {
        var (device, cl, t) = MakeHmosClient();
        device.CorruptAuthExchangeMac = true;
        using (device)
        using (t)
            Assert.Throws<ProtocolException>(() => cl.Connect(MockAgent.DeviceCode));
    }

    [Fact]
    public void HmosHeartbeat_And_DesktopChannel_UseConnectionAuthRandom()
    {
        var (device, cl, t) = MakeHmosClient();
        using (device)
        using (t)
        {
            cl.Connect(MockAgent.DeviceCode);
            cl.Session!.Heartbeat();
            var info = cl.DeviceInfo();
            Assert.Contains(info.Values, v => v as string == "MOCK-TEST");

            using var desktopTransport = Transport.Connect("127.0.0.1", device.Port, isHdc: true);
            var desktop = cl.AttachDesktopState(desktopTransport);
            Assert.True(desktop.UseGcm);
            desktop.Heartbeat();
            Assert.Equal(1, device.SecondaryRandomCodeChecks);
            Assert.Equal("AT^SETAPKPUSH", device.LastDesktopMode);
        }
    }

    [Fact]
    public void HmosStreamPushAndPull_UseConnectionAuthRandomAndGcm()
    {
        var (device, cl, t) = MakeHmosClient();
        using (device)
        using (t)
        {
            cl.Connect(MockAgent.DeviceCode);
            string pushPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            string pullPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            byte[] payload = RandomNumberGenerator.GetBytes(32 * 1024 + 19);
            File.WriteAllBytes(pushPath, payload);
            try
            {
                cl.PushFile(pushPath, "/data/update/cloud_rom/hmos.bin");
                Assert.Equal(payload, device.ReceivedPush);
                cl.PullFile("/data/update/cloud_rom/hmos.bin", pullPath);
                Assert.Equal(payload, File.ReadAllBytes(pullPath));
                Assert.Equal(2, device.SecondaryRandomCodeChecks);
            }
            finally
            {
                File.Delete(pushPath);
                File.Delete(pullPath);
            }
        }
    }

    [Fact]
    public void HmosRollback_ReturnsReportCodeAndMessage()
    {
        var (device, cl, t) = MakeHmosClient();
        device.HmosRollbackCode = 0;
        device.HmosRollbackMessage = "rollback accepted";
        using (device)
        using (t)
        {
            cl.Connect(MockAgent.DeviceCode);
            var result = cl.RequestHmosRollback();
            Assert.Equal(1, device.HmosRollbackRequests);
            Assert.Equal(ProtocolConsts.CmdHmosRollbackReport, result.ReplyType);
            Assert.Equal(0, result.Code);
            Assert.Equal("rollback accepted", result.Message);
        }
    }
}
