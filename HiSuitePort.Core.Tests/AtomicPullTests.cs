namespace HiSuitePort.Core.Tests;

public class AtomicPullTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterruptedPullPreservesDestinationAndCleansTemporaryFile(bool existing)
    {
        using var agent = new MockAgent { TruncatePullAfter = 10 };
        using var transport = Transport.Connect("127.0.0.1", agent.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, "photo.jpg");
        try
        {
            if (existing) File.WriteAllText(destination, "original photo");
            Assert.Throws<ProtocolException>(() => client.PullFile("/storage/emulated/0/photo.jpg", destination));
            if (existing) Assert.Equal("original photo", File.ReadAllText(destination));
            else Assert.False(File.Exists(destination));
            Assert.Empty(Directory.GetFiles(directory, "*.part"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10000)]
    public void CompletePullReplacesDestinationOnlyWithFullContent(int length)
    {
        byte[] content = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        using var agent = new MockAgent { PullData = content };
        using var transport = Transport.Connect("127.0.0.1", agent.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            File.WriteAllText(path, "old");
            client.PullFile("/storage/emulated/0/photo.jpg", path);
            Assert.Equal(content, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }
}
