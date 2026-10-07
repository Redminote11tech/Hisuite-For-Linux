namespace HiSuitePort.Core.Tests;

public class ProtocolRobustnessTests
{
    [Theory]
    [InlineData(new byte[] { 0 })]
    [InlineData(new byte[] { 9, 1 })]
    [InlineData(new byte[] { 10, 10, 1 })]
    [InlineData(new byte[] { 13, 1 })]
    public void RejectsMalformedUnknownFields(byte[] bytes)
    {
        var reader = new PbReader(bytes);
        Assert.Throws<ProtocolException>(() => { while (reader.Next()) reader.Skip(); });
    }

    [Fact]
    public async Task ConcurrentHeartbeatAndInfoKeepRepliesTogether()
    {
        using var agent = new MockAgent();
        using var transport = Transport.Connect("127.0.0.1", agent.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() =>
        {
            if (i % 2 == 0) client.Session!.Heartbeat();
            else Assert.Contains(client.DeviceInfo().Values, v => v as string == "MOCK-TEST");
        })));
    }
}
