using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HiSuitePort.Core.Tests;

public class FirmwareTransferTests
{
    [Theory]
    [InlineData("{\"status\": \"0\"}", true)]
    [InlineData("{\"status\": 0}", true)]
    [InlineData("{\"status\": \"1\", \"versionNumber\": \"test\"}", false)]
    [InlineData("{\"versionNumber\": \"test\"}", false)]
    public void ApprovalRequiresExplicitSuccess(string json, bool expected)
    {
        string encoded = Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(expected, Firmware.IsApprovalResponse("data=" + encoded + "&signature=test"));
    }

    [Theory]
    [InlineData("https://example.com/v123456/full/", "https://example.com/v123456/full/")]
    [InlineData("https://example.com/v123456/full/filelist.xml", "https://example.com/v123456/full/")]
    public void ListingDirectoryIsNormalized(string url, string expected) =>
        Assert.Equal(expected, Firmware.PackageBaseUrl(url));

    [Fact]
    public void ParsesXmlInsteadOfAssumingDoubleQuotes()
    {
        Assert.Equal("https://example.com/full/update.zip", Firmware.PackageUrlFromListing(
            "https://example.com/full/", "<files package = 'update.zip'/>"));
        Assert.Throws<ProtocolException>(() => Firmware.PackageUrlFromListing(
            "https://example.com/full/", "<files/>"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumeHandlesServersWithAndWithoutRange(bool supportsRange)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/update.zip";
        string dest = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".zip");
        await File.WriteAllTextAsync(dest + ".part", "abc");
        var serve = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            await using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            string headers = "";
            for (string? line; !string.IsNullOrEmpty(line = await reader.ReadLineAsync());)
                headers += line + "\n";
            Assert.Contains("Range: bytes=3-", headers);
            string reply = supportsRange
                ? "HTTP/1.1 206 Partial Content\r\nContent-Range: bytes 3-5/6\r\nContent-Length: 3\r\nConnection: close\r\n\r\ndef"
                : "HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nabcdef";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply));
        });
        try
        {
            await Firmware.DownloadPackageAsync(url, dest);
            await serve;
            Assert.Equal("abcdef", await File.ReadAllTextAsync(dest));
            Assert.False(File.Exists(dest + ".part"));
        }
        finally { File.Delete(dest); File.Delete(dest + ".part"); }
    }

    [Fact]
    public void MissingThumbnailReturnsNull() => Assert.Null(Media.ThumbPathFor(
        new MediaListResult(Media.Images, Array.Empty<MediaEntry>(), Array.Empty<MediaThumb>()), 42));
}
