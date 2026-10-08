using System.IO.Compression;
using System.Security.Cryptography;
namespace HiSuitePort.Core.Tests;

public sealed class FirmwareArchiveTests
{
    [Fact]
    public async Task RetainedArchivesCannotUseTheAutomaticCleanupCache()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => FirmwareArchive.Download(null!, OfficialOta.CacheRoot));
        await Assert.ThrowsAsync<ArgumentException>(() => FirmwareArchive.Download(null!, Path.Combine(OfficialOta.CacheRoot, "retained")));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("wrong-hash")]
    [InlineData("zip-path")]
    [InlineData("cancelled")]
    public async Task PcArchiveRetainsZipsAndOnlyPublishesCompleteVerifiedApp(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "hisuite-archive-test-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var packages = Enumerable.Range(0, 2).Select(i =>
            {
                string path = Path.Combine(root, "package" + i + ".zip");
                using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    if (scenario != "missing")
                    {
                        using var writer = new StreamWriter(zip.CreateEntry(scenario == "zip-path" ? "../../UPDATE.APP" : "UPDATE.APP").Open());
                        writer.Write("verified bytes " + i);
                    }
                    if (scenario == "duplicate") zip.CreateEntry("nested/UPDATE.APP");
                }
                var bytes = File.ReadAllBytes(path);
                return new OtaBundlePackage(path, bytes.Length, scenario == "wrong-hash" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(bytes)));
            }).ToArray();
            var plan = new OtaBundlePlan("MOCK", "MOCK 1", packages);
            if (scenario is "duplicate" or "wrong-hash")
                await Assert.ThrowsAsync<ProtocolException>(() => FirmwareArchive.ExtractUpdateApps(plan));
            else if (scenario == "cancelled")
            {
                using var cancel = new CancellationTokenSource();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FirmwareArchive.ExtractUpdateApps(plan, _ => cancel.Cancel(), cancel.Token));
                Assert.Empty(Directory.GetFiles(root, "*.part", SearchOption.AllDirectories));
            }
            else
            {
                var apps = await FirmwareArchive.ExtractUpdateApps(plan);
                Assert.Equal(scenario == "missing" ? 0 : 2, apps.Length);
                foreach (string path in apps)
                {
                    Assert.StartsWith(root + Path.DirectorySeparatorChar, path);
                    Assert.Equal("UPDATE.APP", Path.GetFileName(path));
                    Assert.StartsWith("verified bytes", await File.ReadAllTextAsync(path));
                }
                Assert.False(File.Exists(Path.Combine(Path.GetTempPath(), "UPDATE.APP")));
            }
            Assert.All(packages, p => Assert.True(File.Exists(p.Path)));
        }
        finally { Directory.Delete(root, true); }
    }
}
