using System.Security.Cryptography;
namespace HiSuitePort.Core.Tests;
public sealed class DeviceFileHashTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("wrong-echo")]
    public void NativeHashAcceptsOnlyAValidDigestOrExplicitUnavailable(string scenario)
    {
        using var device = new MockAgent { ReceivedPush = [1, 2, 3], HashEchoOverride = scenario == "wrong-echo" ? "wrong" : null, HashReplyOverride = scenario == "missing" ? "" : scenario == "invalid" ? "garbage" : null };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport); client.Connect(MockAgent.DeviceCode);
        if (scenario is "invalid" or "wrong-echo") Assert.Throws<ProtocolException>(() => client.Session!.GetSha256("/test.zip"));
        else Assert.Equal(scenario == "missing" ? null : Convert.ToHexString(SHA256.HashData(device.ReceivedPush)), client.Session!.GetSha256("/test.zip"));
        Assert.Equal(0, device.PullRequests);
    }
}
