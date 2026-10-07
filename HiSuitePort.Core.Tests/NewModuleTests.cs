using System.Security.Cryptography;
using Xunit;

namespace HiSuitePort.Core.Tests;

public class NewModuleTests
{
    private static HiSuiteClient MakeClient(out MockAgent device)
    {
        device = new MockAgent();
        var t = Transport.Connect("127.0.0.1", device.Port);
        var cl = new HiSuiteClient(t);
        cl.Connect(MockAgent.DeviceCode);
        return cl;
    }

    [Fact]
    public void MediaList_ParsesItemsAndThumbs()
    {
        var cl = MakeClient(out var _);
        var list = cl.Session!.List(Media.Images);
        Assert.Equal(Media.Images, list.MediaType);
        Assert.Equal(2, list.Items.Count);
        Assert.Equal("/storage/emulated/0/DCIM/a.jpg", list.Items[0].Path);
        Assert.Equal("image/jpeg", list.Items[0].Mime);
        Assert.Equal(1920, list.Items[0].Width);
        Assert.Single(list.Thumbs);
        Assert.Equal("/storage/emulated/0/Pictures/.thumbnails/11.jpg", list.Thumbs[0].ThumbPath);
        Assert.NotNull(Media.ThumbPathFor(list, 11));
    }

    [Fact]
    public void MediaDelete_ReportsCounts()
    {
        var cl = MakeClient(out var _);
        var (requested, deleted) = cl.Session!.Delete(Media.Images, new long[] { 11 });
        Assert.Equal(1, requested);
        Assert.Equal(1, deleted);
    }

    [Fact]
    public void Wallpaper_Ok()
    {
        var cl = MakeClient(out var _);
        cl.Session!.SetWallpaper(11);   // no exception = status 1
    }

    [Fact]
    public void Screenshot_ReturnsJpeg()
    {
        var cl = MakeClient(out var _);
        byte[] jpeg = cl.Session!.ScreenshotJpeg();
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0xFF, 0xD9 }, jpeg);
    }

    [Fact]
    public void AddContact_ReturnsNewId()
    {
        var cl = MakeClient(out var _);
        long id = cl.Session!.AddContact(new NewContact("Ada", "Byron",
            new[] { "+15550003" }, Array.Empty<string>()));
        Assert.Equal(4242, id);
    }

    [Fact]
    public void ModifyContact_Ok()
    {
        var cl = MakeClient(out var _);
        cl.Session!.ModifyContact(4242, new NewContact("Ada", "Lovelace",
            Array.Empty<string>(), new[] { "ada@example.com" }));
    }

    [Fact]
    public void AddGroup_Ok()
    {
        var cl = MakeClient(out var _);
        cl.Session!.AddGroup("MockGroup");
    }

    [Fact]
    public void InstallApk_PushesPathAndWaitsForResult()
    {
        var cl = MakeClient(out var _);
        string local = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        File.WriteAllBytes(local, RandomNumberGenerator.GetBytes(2048));
        try
        {
            // the mock accepts any path; client pushes via stream then cmd 34
            cl.PushFile(local, "/data/update/cloud_rom/test.apk");
            long status = cl.Session!.InstallApk("/data/update/cloud_rom/test.apk", local);
            Assert.Equal(1, status);
        }
        finally { File.Delete(local); }
    }

    [Fact]
    public void UninstallApp_WaitsForResult()
    {
        var cl = MakeClient(out var _);
        long status = cl.Session!.UninstallApp("com.example.demo");
        Assert.Equal(1, status);
    }

    [Fact]
    public void OtaAuth_ReturnsDeviceIdentity()
    {
        var cl = MakeClient(out var _);
        var info = cl.Session!.GetUpdateAuthInfo();
        Assert.Equal(1, info.Status);
        Assert.Equal("MOCK-DEVICE-ID", info.DeviceId);
        Assert.Equal("MOCK-UPDATE-TOKEN", info.UpdateToken);
        Assert.Equal("MOCK-NONCE", cl.Session!.GetRpmbNonce());
        var cert = cl.Session!.GetDeviceCert();
        Assert.Equal("MOCK-PUBK-HASH", cert.PubkHash);
        Assert.Contains("k", cl.Session!.GetUpdateParams4());
    }

    [Fact]
    public void SaveUpdateAuth_Ok()
    {
        var cl = MakeClient(out _);
        cl.Session!.SaveUpdateAuth("{\"updateToken\":\"x\"}", "/data/update/");
    }

    [Fact]
    public void SaveUpdateFile622_Ok()
    {
        var cl = MakeClient(out _);
        cl.Session!.SaveUpdateFile622("{\"k\":1}", "/data/update/");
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
            var (ok, _, _) = await HiSuitePort.Core.PackageVerify.VerifyAsync(f, expect, null);
            Assert.True(ok);
            var (ok2, _, _) = await HiSuitePort.Core.PackageVerify.VerifyAsync(f, "deadbeef", null);
            Assert.False(ok2);
        }
        finally { File.Delete(f); }
    }
}
