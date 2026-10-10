namespace HiSuitePort.Core.Tests;

public sealed class DeviceFilesTests
{
    [Fact]
    public void NativeFileDefaultsAndMutationStatusAsymmetryArePreserved()
    {
        using var agent = new MockAgent { FileListing = PbWriter.Bytes(2, PbWriter.Concat(PbWriter.String(2, "Documents"), PbWriter.Varint(3, 1), PbWriter.Varint(5, 1))) };
        using var transport = Transport.Connect("127.0.0.1", agent.Port);
        var client = new HiSuiteClient(transport); client.Connect(MockAgent.DeviceCode);
        var entry = Assert.Single(client.Session!.ListFiles(DeviceFiles.StorageRoot));
        Assert.Equal("Documents", entry.Name); Assert.True(entry.IsDirectory); Assert.True(entry.IsWritable); Assert.Equal(0, entry.Size);
        client.Session!.CreateFolder(DeviceFiles.StorageRoot + "/New");
        client.Session!.RenameFile(DeviceFiles.StorageRoot + "/New", DeviceFiles.StorageRoot + "/Other");
        client.Session!.DeleteFile(DeviceFiles.StorageRoot + "/Other");
        Assert.Equal(3, agent.FileMutationRequests);
    }
    [Theory]
    [InlineData("../escape")]
    [InlineData("sub/file")]
    [InlineData("sub\\file")]
    [InlineData(".")]
    [InlineData("")]
    public void UnsafePhoneNamesCannotEscapeChosenLocalOrRemoteFolder(string name)
    {
        using var agent = new MockAgent { FileListing = PbWriter.Bytes(2, PbWriter.String(2, name)) };
        using var transport = Transport.Connect("127.0.0.1", agent.Port);
        var client = new HiSuiteClient(transport); client.Connect(MockAgent.DeviceCode);
        Assert.Throws<ProtocolException>(() => client.Session!.ListFiles(DeviceFiles.StorageRoot));
        Assert.Throws<ProtocolException>(() => DeviceFiles.ChildPath(DeviceFiles.StorageRoot, name));
        Assert.Equal(0, agent.FileMutationRequests);
    }
    [Fact]
    public void RejectionAndConnectionLossNeverReturnSuccessfulEmptyFolder()
    {
        using var agent = new MockAgent { FileListStatus = 2, CreateFolderStatus = 2, RenameFileStatus = 5, DeleteFileStatus = 2 };
        using var transport = Transport.Connect("127.0.0.1", agent.Port);
        var client = new HiSuiteClient(transport); client.Connect(MockAgent.DeviceCode);
        Assert.Throws<ProtocolException>(() => client.Session!.ListFiles(DeviceFiles.StorageRoot));
        Assert.Throws<ProtocolException>(() => client.Session!.CreateFolder(DeviceFiles.StorageRoot + "/New"));
        Assert.Throws<ProtocolException>(() => client.Session!.RenameFile(DeviceFiles.StorageRoot + "/Old", DeviceFiles.StorageRoot + "/New"));
        Assert.Throws<ProtocolException>(() => client.Session!.DeleteFile(DeviceFiles.StorageRoot + "/Old"));
        agent.CloseOnCommand = 551;
        Assert.Throws<ProtocolException>(() => client.Session!.ListFiles(DeviceFiles.StorageRoot));
    }
    [Theory]
    [InlineData("/storage/emulated/0/../secret")]
    [InlineData("/storage/emulated/01/file")]
    [InlineData("/data/update/cloud_rom/file")]
    [InlineData("relative/path")]
    public void SharedStorageActionsRejectPathsOutsideTheirScope(string path) => Assert.Throws<ArgumentException>(() => DeviceFiles.ValidatePath(path));
}
