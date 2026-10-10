using System.IO.Compression;
using System.Security.Cryptography;
namespace HiSuitePort.Core.Tests;

public class LocalFirmwareArchiveTests
{
    [Theory]
    [InlineData("P7-L10V100R001C00B133", true)]
    [InlineData("P7-L10C432B852", true)]
    [InlineData("NAM-LGRP1-CHN 103.0.0.163", true)]
    [InlineData("P7-L10-CUST C432B852", false)]
    [InlineData("NAM-AL00-PRELOAD 103.0.0.7", false)]
    [InlineData("unknown", false)]
    public void BaseListingSupportsLegacyNamesWithoutAcceptingOtherPackages(string name, bool expected)
        => Assert.Equal(expected, LocalFirmwareArchive.IsBase(name));

    [Fact]
    public void CatalogueSearchDistinguishesAbsentModelFromFilteredResults()
    {
        LocalFirmwarePackage[] entries = [
            new("P7-L10V100R001C00B133", "", "P7-L10", "C00"),
            new("P7-L10C432B852", "", "P7-L10", "C432"),
            new("P7-L10C432B852", "", "P7-L100", "C432")];
        var match = LocalFirmwareArchive.Filter(entries, " p7-l10 ", "B852", "C432");
        Assert.True(match.ModelListed);
        Assert.Equal(2, match.ListedPackages);
        Assert.Single(match.Packages);
        var filtered = LocalFirmwareArchive.Filter(entries, "P7-L10", "B999", "");
        Assert.True(filtered.ModelListed);
        Assert.Empty(filtered.Packages);
        Assert.False(LocalFirmwareArchive.Filter(entries, "P7-L09", "", "").ModelListed);
    }
    [Theory]
    [InlineData("app-only")]
    [InlineData("keep-zip")]
    [InlineData("missing-app")]
    [InlineData("wrong-version")]
    [InlineData("hash-mismatch")]
    [InlineData("truncated")]
    [InlineData("cancelled")]
    public async Task BaseArchiveIsIndependentOfInstallEligibilityAndRetainsSourceOnFailure(string scenario)
    {
        string root = Path.Combine(Path.GetTempPath(), "hisuite-base-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "update_full_base.zip"), unrelated = Path.Combine(root, "other.zip");
            await File.WriteAllTextAsync(unrelated, "untouched");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(zip.CreateEntry("VERSION.mbn").Open())) writer.Write("MOCK-LGRP1-CHN 104.2.0.196");
                if (scenario != "missing-app")
                    using (var writer = new StreamWriter(zip.CreateEntry("UPDATE.APP").Open())) writer.Write("full base bytes");
            }
            byte[] bytes = await File.ReadAllBytesAsync(path);
            var info = new FirmwareInfo("https://update.dbankcdn.com/full/", null, "https://update.dbankcdn.com/full/update_full_base.zip",
                "update_full_base.zip", bytes.Length, null, Convert.ToHexString(SHA256.HashData(bytes)));
            if (scenario == "hash-mismatch") info = info with { Sha256 = new string('0', 64) };
            if (scenario == "truncated") info = info with { Size = bytes.Length + 1 };
            var package = new LocalFirmwarePackage(scenario == "wrong-version" ? "MOCK-LGRP1-CHN 104.2.0.120" : "MOCK-LGRP1-CHN 104.2.0.196", info.Url, "MOCK", "C00");
            using var cancel = new CancellationTokenSource();
            if (scenario == "cancelled") cancel.Cancel();
            if (scenario is "app-only" or "keep-zip")
            {
                var result = await LocalFirmwareArchive.CompleteArchive(path, info, package, scenario == "keep-zip");
                Assert.Equal("full base bytes", await File.ReadAllTextAsync(result.UpdateApps.Single()));
                Assert.Equal("base.UPDATE.APP", Path.GetFileName(result.UpdateApps.Single()));
                Assert.Equal(scenario == "keep-zip", File.Exists(path));
                Assert.False(File.Exists(Path.Combine(root, "install-plan.json")));
                Assert.True(File.Exists(Path.Combine(root, "archive-manifest.json")));
            }
            else
            {
                if (scenario == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalFirmwareArchive.CompleteArchive(path, info, package, false, ct: cancel.Token));
                else await Assert.ThrowsAsync<ProtocolException>(() => LocalFirmwareArchive.CompleteArchive(path, info, package, false));
                Assert.True(File.Exists(path));
                Assert.False(File.Exists(Path.Combine(root, "base.UPDATE.APP")));
            }
            Assert.Equal("untouched", await File.ReadAllTextAsync(unrelated));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ArchiveRejectsCustPackagesAndUntrustedOrUnverifiableMetadata()
    {
        Assert.False(LocalFirmwareArchive.IsBase("NOH-AN00-CUST 104.2.0.100(C00)"));
        var info = new FirmwareInfo("", null, "https://update.dbankcdn.com/full/base.zip", "base.zip", 10, null, new string('A', 64));
        Assert.Throws<ProtocolException>(() => LocalFirmwareArchive.ValidateMetadata(info with { Sha256 = null }));
        Assert.Throws<ProtocolException>(() => LocalFirmwareArchive.ValidateMetadata(info with { PackageUrl = "https://example.com/base.zip" }));
        Assert.Throws<ProtocolException>(() => LocalFirmwareArchive.ValidateMetadata(info with { PackageName = "../base.zip" }));
    }
}
