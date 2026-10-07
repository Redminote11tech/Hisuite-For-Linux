namespace HiSuitePort.Core.Tests;

public sealed class OtaPkiTests
{
    [Theory]
    [InlineData("0004QUJD", "QUJD")]
    [InlineData("0004QUJD\0\0", "QUJD")]
    [InlineData("000a0123456789padding", "0123456789")]
    [InlineData("", "")]
    [InlineData("OEM_INFO_READ_FAILED", "")]
    public void DecodeMatchesStockLengthPrefixAndExcludesOemPadding(string frame, string expected) =>
        Assert.Equal(expected, OtaAuth.DecodePkiFrame(frame));

    [Theory]
    [InlineData("0004ABC")]
    [InlineData("GGGGQUJD")]
    [InlineData("0000QUJD")]
    [InlineData("0004")]
    [InlineData("FFFFQUJD")]
    [InlineData("MOCK-PKI-CERT")]
    public void InvalidFramingStopsBeforeTheHttpQuery(string frame) =>
        Assert.Throws<ProtocolException>(() => OtaAuth.DecodePkiFrame(frame));

    [Fact]
    public void AgentPkiResponseIsUnframedBeforeEitherQueryUsesIt()
    {
        using var device = new MockAgent();
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        var pki = client.Session!.GetOtaPki();
        Assert.Equal("MOCK-ATTESTATION", pki.KeyAttestation);
        Assert.Equal("MOCK-PKI-CERT", pki.DeviceCertificate);
        Assert.Null(device.SavedAuthEnvelope);
        Assert.Equal(0, device.OtaInstallRequests);
    }
}
