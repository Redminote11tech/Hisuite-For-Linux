namespace HiSuitePort.Core.Tests;

public class ContactPreservationTests
{
    [Fact]
    public void EditingNameKeepsOtherContactDataAndPhoneLabels()
    {
        var phone = PbWriter.Concat(PbWriter.Varint(1, 172), PbWriter.Varint(2, 3),
            PbWriter.String(3, "Work"), PbWriter.String(4, "+123"));
        var original = PbWriter.Concat(PbWriter.Varint(1, 170), PbWriter.Varint(2, 42),
            PbWriter.Bytes(5, PbWriter.Concat(PbWriter.Varint(1, 171),
                PbWriter.String(2, "Ada"), PbWriter.String(3, "Lovelace"), PbWriter.String(4, "preserve"))),
            PbWriter.Bytes(6, phone), PbWriter.String(20, "custom field"));
        var edited = PimWrite.BuildD1(42, new NewContact("Augusta", "Lovelace",
            new[] { "+123" }, Array.Empty<string>(), OriginalData: original));
        Assert.Equal("custom field", Pim.Str(edited, 20));
        Assert.Equal(phone, PbReader.GetBytes(edited, 6));
        var name = PbReader.GetBytes(edited, 5)!;
        Assert.Equal("Augusta", Pim.Str(name, 2));
        Assert.Equal("preserve", Pim.Str(name, 4));
    }

    [Theory]
    [InlineData("http://127.0.0.1:7777", "http://127.0.0.1:7777/")]
    [InlineData("", null)]
    public void ValidatesProxyAddress(string value, string? expected) =>
        Assert.Equal(expected, FirmwareNetwork.ValidateProxy(value));

    [Theory]
    [InlineData("file:///tmp/proxy")]
    [InlineData("http://127.0.0.1:7777/path")]
    [InlineData("not a proxy")]
    public void RejectsInvalidProxyAddress(string value) =>
        Assert.Throws<ArgumentException>(() => FirmwareNetwork.ValidateProxy(value));
}
