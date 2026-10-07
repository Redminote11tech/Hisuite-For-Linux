using System.Security.Cryptography;
using Xunit;

namespace HiSuitePort.Core.Tests;

public class FirmwareSearchTests
{
    private static readonly string HashCache =
        Path.Combine(Path.GetTempPath(), "firmwards.hash");
    private static readonly string UserSubCache =
        Path.Combine(Path.GetTempPath(), "usersub_firmwards.hash");

    [Fact]
    public void LzwDecode_MatchesPythonReference()
    {
        if (!File.Exists(HashCache)) return; // skip offline
        string decoded = FirmwareSearch.LzwDecode(
            System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(HashCache)).Trim());
        Assert.True(decoded.Length > 7_000_000, $"decoded {decoded.Length}");
        Assert.StartsWith("[[", decoded);
        Assert.Contains("HMA-AL00 - C00", decoded[..5000]);
    }

    [Fact]
    public async Task Search_FindsRowsForKnownModel()
    {
        if (!File.Exists(HashCache)) return;
        var rows = await FirmwareSearch.SearchAsync("VTR-L09", HashCache);
        Assert.True(rows.Count > 0, "no rows for VTR-L09");
        Assert.All(rows, r => Assert.Contains("VTR-L09", r.ModelCust));
        Assert.All(rows, r => Assert.StartsWith("http", r.FilelistUrl));
    }

    [Fact]
    public async Task UserSubmissions_FindsNova9()
    {
        var rows = await UserSubmissions.SearchAsync("NAM-AL00", UserSubCache);
        Assert.True(rows.Count > 0, $"no NAM-AL00 rows ({rows.Count})");
        Assert.All(rows, r => Assert.Equal("NAM-AL00", r.Model));
        Assert.All(rows, r => Assert.True(r.Packages.Count >= 2,
            "user-submission rows must carry base/cust/preload packages"));
    }

    [Fact]
    public async Task PackageVerify_Md5()
    {
        string f = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        File.WriteAllBytes(f, new byte[] { 1, 2, 3, 4, 5 });
        try
        {
            using var md5 = System.Security.Cryptography.MD5.Create();
            string expect = Convert.ToHexString(md5.ComputeHash(File.ReadAllBytes(f)));
            var (ok, _, _) = await PackageVerify.VerifyAsync(f, expect, null);
            Assert.True(ok);
            var (ok2, _, _) = await PackageVerify.VerifyAsync(f, "deadbeef", null);
            Assert.False(ok2);
        }
        finally { File.Delete(f); }
    }
}
