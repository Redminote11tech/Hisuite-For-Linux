using System.Security.Cryptography;
using Xunit;

namespace HiSuitePort.Core.Tests;

public class SessionTests
{
    private static (MockAgent Device, HiSuiteClient Client) MakeClient()
    {
        var device = new MockAgent();
        var t = Transport.Connect("127.0.0.1", device.Port);
        return (device, new HiSuiteClient(t));
    }

    [Fact]
    public void FullSession_KeysDeriveIdentically()
    {
        var (device, cl) = MakeClient();
        using (device)
        {
            cl.Connect(MockAgent.DeviceCode);
            Assert.Equal(device.AesKey, cl.Session!.AesKey);
            Assert.Equal(device.Token1, cl.Session!.Token1);
        }
    }

    [Fact]
    public void WrongCode_Rejected()
    {
        var (device, cl) = MakeClient();
        using (device)
            Assert.Throws<AuthRejected>(() => cl.Connect("00000000"));
    }

    [Fact]
    public void CommandBeforeAuth_Fails()
    {
        using var device = new MockAgent();
        var t = Transport.Connect("127.0.0.1", device.Port);
        var s = new Session(t);
        t.AtCommand(ProtocolConsts.AtSetProto);
        Assert.Throws<ProtocolException>(() =>
            s.SendFrame(48, Array.Empty<byte>(), encrypt: true, auth: true));
    }

    [Fact]
    public void Heartbeat_And_DeviceInfo()
    {
        var (device, cl) = MakeClient();
        using (device)
        {
            cl.Connect(MockAgent.DeviceCode);
            cl.Session!.Heartbeat();
            var info = cl.DeviceInfo();
            Assert.Contains(info.Values, v => v as string == "MOCK-TEST");
        }
    }

    [Fact]
    public void ClosedCommandSocketNotifiesOwnerWithoutMaskingOriginalFailure()
    {
        using var device = new MockAgent();
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        Exception? observed = null;
        client.Session!.ConnectionLost += error => { observed = error; transport.Dispose(); };
        device.CloseOnCommand = ProtocolConsts.CmdStorageInfo;
        var failure = Assert.Throws<ProtocolException>(() => client.DeviceInfo());
        Assert.Same(failure, observed);
    }

    [Fact]
    public async Task DesktopHeartbeatAndCommandChannelsShareAuthenticationAndReplayCounter()
    {
        var (device, client) = MakeClient();
        using (device)
        {
            client.Connect(MockAgent.DeviceCode);
            using var transport = Transport.Connect("127.0.0.1", device.Port);
            var heartbeat = client.AttachDesktopState(transport);
            Assert.Same(client.Session!._seq, heartbeat._seq);
            for (int i = 0; i < 4; i++)
            {
                await Task.WhenAll(Task.Run(() => heartbeat.Heartbeat()), Task.Run(() => client.DeviceInfo()));
            }
        }
    }

    [Fact]
    public void ClosedDesktopChannelCanBeReattachedWithoutReplacingAuthentication()
    {
        var (device, client) = MakeClient();
        using (device)
        {
            client.Connect(MockAgent.DeviceCode);
            var original = client.Session;
            using var first = Transport.Connect("127.0.0.1", device.Port);
            var heartbeat = client.AttachDesktopState(first);
            device.CloseOnCommand = ProtocolConsts.CmdHeartbeat;
            Assert.Throws<ProtocolException>(() => heartbeat.Heartbeat());
            device.CloseOnCommand = null;
            Assert.NotEmpty(client.DeviceInfo());
            using var replacement = Transport.Connect("127.0.0.1", device.Port);
            var restored = client.AttachDesktopState(replacement, retry: true);
            restored.Heartbeat();
            Assert.Equal("AT^SETAPKPUSHRETRY", device.LastDesktopMode);
            Assert.Equal(1, device.DesktopInitializations); // Retry must not initialize modules again.
            Assert.Same(original, client.Session);
            Assert.Same(original!._seq, restored._seq);
            Assert.NotEmpty(client.DeviceInfo());
        }
    }

    [Fact]
    public void ReadBackHashConsumesEveryByteWithoutWritingAnotherFirmwareFile()
    {
        var (device, client) = MakeClient();
        using (device)
        {
            device.PullData = RandomNumberGenerator.GetBytes(200_013);
            client.Connect(MockAgent.DeviceCode);
            using var sha = SHA256.Create();
            using var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
            long count = client.PullToStream("/data/update/test.zip", sink);
            sink.FlushFinalBlock();
            Assert.Equal(device.PullData.Length, count);
            Assert.Equal(SHA256.HashData(device.PullData), sha.Hash);
        }
    }

    [Fact]
    public void TruncatedReadBackCannotProduceAnAcceptedHash()
    {
        var (device, client) = MakeClient();
        using (device)
        {
            device.PullData = RandomNumberGenerator.GetBytes(100_013);
            device.TruncatePullAfter = 1234;
            client.Connect(MockAgent.DeviceCode);
            Assert.Throws<ProtocolException>(() => client.PullToStream("/data/update/test.zip", Stream.Null));
        }
    }

    [Fact]
    public void StreamPush_And_Ota()
    {
        var (device, cl) = MakeClient();
        using (device)
        {
            cl.Connect(MockAgent.DeviceCode);
            string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            byte[] payload = RandomNumberGenerator.GetBytes(100 * 1024 + 37);
            File.WriteAllBytes(path, payload);
            try
            {
                cl.PushFile(path, "/data/update/cloud_rom/update.zip");
                Assert.Equal(payload, device.ReceivedPush);
                Assert.Equal("/data/update/cloud_rom/update.zip", device.PushPath);

                var result = cl.OtaInstall(new[] { "/data/update/cloud_rom/update.zip" });
                Assert.Equal(1L, result["status"]);
            }
            finally { File.Delete(path); }
        }
    }

    [Fact]
    public void StreamPull_Roundtrip()
    {
        var (device, cl) = MakeClient();
        using (device)
        {
            cl.Connect(MockAgent.DeviceCode);
            string pushPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            string pullPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            byte[] payload = RandomNumberGenerator.GetBytes(4096);
            File.WriteAllBytes(pushPath, payload);
            try
            {
                cl.PushFile(pushPath, "/data/update/cloud_rom/pull_me.bin");
                cl.PullFile("/data/update/cloud_rom/pull_me.bin", pullPath);
                Assert.Equal(payload, File.ReadAllBytes(pullPath));
            }
            finally
            {
                File.Delete(pushPath);
                File.Delete(pullPath);
            }
        }
    }

    [Fact]
    public void MainAndStream_SessionsShareSeqCounter()
    {
        // The agent's replay window is global: a seq reused by the stream
        // session must not be generated. (Regression for the live-device bug.)
        var (device, cl) = MakeClient();
        using (device)
        {
            cl.Connect(MockAgent.DeviceCode);
            string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(2048));
            try
            {
                cl.PushFile(path, "/data/update/cloud_rom/seq.bin");
                cl.OtaInstall(new[] { "/data/update/cloud_rom/seq.bin" }); // still accepted
            }
            finally { File.Delete(path); }
        }
    }
}
