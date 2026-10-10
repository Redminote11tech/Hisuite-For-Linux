using System.Security.Cryptography;
using System.Text;
namespace HiSuitePort.Core.Tests;

public class NativeBackupTransferTests
{
    private static byte[] Inventory => PbWriter.Bytes(4, PbWriter.Concat(PbWriter.String(3, "clock"), PbWriter.Varint(4, 1), PbWriter.Varint(5, 16), PbWriter.Varint(6, 1)));
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedRestoreRequiresSuccessfulManagedDirectoryPreparation(bool rejectDirectory)
    {
        string root = Path.Combine(Path.GetTempPath(), "hisuite-nested-test-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(root, "clock"));
        var data = Encoding.UTF8.GetBytes("<backup>mock metadata</backup>");
        foreach (string name in new[] { "info.xml", "clock/alarms.db" }) File.WriteAllBytes(Path.Combine(root, name), data);
        var manifest = new NativeBackupManifest(1, "MOCK-TEST", "", DateTimeOffset.UtcNow, NativeBackup.ParseModules(Inventory),
            [new("info.xml", data.Length, Convert.ToHexString(SHA256.HashData(data))), new("clock/alarms.db", data.Length, Convert.ToHexString(SHA256.HashData(data)))]);
        NativeBackupArchive.Write(root, manifest);
        using var agent = new MockAgent { BackupModules = Inventory, CreateFolderStatus = rejectDirectory ? 1 : 0 };
        using var transport = Transport.Connect("127.0.0.1", agent.Port);
        var client = new HiSuiteClient(transport); client.Connect(MockAgent.DeviceCode);
        try
        {
            if (rejectDirectory)
            {
                await Assert.ThrowsAsync<ProtocolException>(() => client.Backup.Restore(root, "TestPassword123"));
                Assert.Equal(0, agent.RestoreRequests); Assert.Equal(0, agent.BackupCleanupRequests);
            }
            else
            {
                await client.Backup.Restore(root, "TestPassword123");
                Assert.Equal(1, agent.RestoreRequests); Assert.Equal(1, agent.BackupCleanupRequests);
                Assert.Equal(data, agent.ReceivedPush);
            }
            Assert.Equal(1, agent.FileMutationRequests);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("success")]
    [InlineData("missing-module")]
    [InlineData("native-error")]
    [InlineData("hash-mismatch")]
    [InlineData("truncated")]
    public async Task BackupCompletesOnlyAfterNativeResultsAndVerifiedFiles(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "hisuite-backup-test-" + Guid.NewGuid());
        using var device = new MockAgent { BackupModules = Inventory, PullData = Encoding.UTF8.GetBytes("<backup>encrypted mock metadata</backup>"),
            IncompleteBackup = scenario == "missing-module", FailBackupOperation = scenario == "native-error",
            HashReplyOverride = scenario == "hash-mismatch" ? new string('0', 64) : null,
            TruncatePullAfter = scenario == "truncated" ? 2 : null };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        try
        {
            await client.Backup.Query();
            if (scenario == "success")
            {
                var saved = await client.Backup.Save(["clock"], root, "TestPassword123");
                Assert.True(saved.PhoneCleanupAcknowledged);
                var manifest = NativeBackupArchive.Verify(saved.Directory);
                Assert.Equal(2, manifest.Files.Length);
                Assert.Equal("clock", manifest.Modules.Single().Name);
                Assert.DoesNotContain("TestPassword123", File.ReadAllText(Path.Combine(saved.Directory, NativeBackupArchive.ManifestName)));
                Assert.Equal(1, device.BackupCleanupRequests);
                await client.Backup.Restore(saved.Directory, "TestPassword123");
                Assert.Equal(1, device.RestoreRequests);
            }
            else
            {
                await Assert.ThrowsAsync<ProtocolException>(() => client.Backup.Save(["clock"], root, "TestPassword123"));
                Assert.Empty(Directory.GetFiles(root, NativeBackupArchive.ManifestName, SearchOption.AllDirectories));
                Assert.Equal(0, device.BackupCleanupRequests);
                Assert.Equal(0, device.RestoreRequests);
            }
            client.Session!.Heartbeat();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("bad-password")]
    [InlineData("wrong-model")]
    [InlineData("modified-file")]
    [InlineData("unsafe-path")]
    [InlineData("wrong-module")]
    [InlineData("transfer-hash")]
    public async Task RestorePreflightAndTransferFailuresNeverIssueRestoreRequest(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "hisuite-restore-test-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        using var device = new MockAgent { BackupModules = Inventory };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        try
        {
            var module = NativeBackup.ParseModules(Inventory).Single();
            var data = Encoding.UTF8.GetBytes("<backup>mock</backup>");
            File.WriteAllBytes(Path.Combine(root, "info.xml"), data);
            string name = scenario == "unsafe-path" ? "../outside" : "info.xml";
            var manifest = new NativeBackupManifest(1, scenario == "wrong-model" ? "OTHER" : "MOCK-TEST", "", DateTimeOffset.UtcNow,
                [scenario == "wrong-module" ? module with { Name = "sms" } : module],
                [new(name, data.Length, Convert.ToHexString(SHA256.HashData(data)))]);
            NativeBackupArchive.Write(root, manifest);
            if (scenario == "modified-file") File.WriteAllText(Path.Combine(root, "info.xml"), "changed");
            if (scenario == "transfer-hash") device.HashReplyOverride = new string('0', 64);
            if (scenario == "bad-password") await Assert.ThrowsAsync<ArgumentException>(() => client.Backup.Restore(root, "weak"));
            else await Assert.ThrowsAsync<ProtocolException>(() => client.Backup.Restore(root, "TestPassword123"));
            Assert.Equal(0, device.RestoreRequests);
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public void ArchiveRejectsSymbolicLinksAndAbsoluteManifestPaths()
    {
        if (OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Path.GetTempPath(), "hisuite-link-test-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            File.CreateSymbolicLink(Path.Combine(root, "info.xml"), "/etc/passwd");
            Assert.Throws<ProtocolException>(() => NativeBackupArchive.LocalPath(root, "info.xml"));
            Assert.Throws<ProtocolException>(() => NativeBackupArchive.RelativeName("/etc/passwd"));
            Assert.Throws<ProtocolException>(() => NativeBackupArchive.RelativeName("foo/../bar"));
            Assert.Throws<ProtocolException>(() => NativeBackupArchive.RelativeName("foo\\bar"));
            Assert.Throws<ProtocolException>(() => NativeBackupArchive.RelativeName(NativeBackupArchive.ManifestName + ".part"));
        }
        finally { Directory.Delete(root, true); }
    }
}
