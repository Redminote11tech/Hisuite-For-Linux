using System.Buffers.Binary;
using Xunit;

namespace HiSuitePort.Core.Tests;

public class UpdateAppTests
{
    /// <summary>Build a synthetic UPDATE.APP: each entry is a 55AA5AA5 chunk
    /// with headerLen ≥ 98, name @60..91, payload, 4-byte aligned.</summary>
    private static byte[] Build(params (string Name, byte[] Payload, string? Crc)[] entries)
    {
        using var ms = new MemoryStream();
        foreach (var (name, payload, crc) in entries)
        {
            byte[] checksum = System.Text.Encoding.ASCII.GetBytes(crc ?? "");
            int headerLen = 98 + checksum.Length;
            var hdr = new byte[headerLen];
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0), UpdateAppFile.Magic);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4), (uint)headerLen);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(24), (uint)payload.Length);
            byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
            Array.Copy(nameBytes, 0, hdr, 60, nameBytes.Length);
            Array.Copy(checksum, 0, hdr, 98, checksum.Length);
            ms.Write(hdr);
            ms.Write(payload);
            while (ms.Length % 4 != 0) ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    [Fact]
    public void Parse_ListsAllChunks()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".app");
        byte[] boot = new byte[300];
        byte[] system = new byte[70000];
        File.WriteAllBytes(path, Build(
            ("CRC", "dircrcblob"u8.ToArray(), null),
            ("BOOT", boot, null),
            ("SYSTEM", system, null)));
        try
        {
            var app = UpdateAppFile.Parse(path);
            Assert.Equal(3, app.Entries.Count);
            Assert.Equal("CRC", app.Entries[0].Name);
            Assert.Equal("BOOT", app.Entries[1].Name);
            Assert.Equal("SYSTEM", app.Entries[2].Name);
            Assert.Equal(300, app.Entries[1].Size);
            Assert.Equal(70000, app.Entries[2].Size);
            Assert.Equal(300 + 70000 + "dircrcblob".Length, app.PayloadSize);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Parse_RejectsGarbage()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        File.WriteAllBytes(path, new byte[] { 0x53, 0x59, 0x53, 0x00, 1, 2, 3 });
        try { Assert.Throws<ProtocolException>(() => UpdateAppFile.Parse(path)); }
        finally { File.Delete(path); }

        Assert.False(UpdateAppFile.LooksLikeUpdateApp(path));
    }

    [Fact]
    public void Parse_RejectsTruncatedChunk()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".app");
        byte[] data = Build(("BOOT", new byte[4096], null));
        File.WriteAllBytes(path, data[..(data.Length - 100)]);
        try { Assert.Throws<ProtocolException>(() => UpdateAppFile.Parse(path)); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void VerifyEntry_ComputesZlibCrc32()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".app");
        // zlib CRC-32 of ASCII "123456789" is 0xCBF43926
        byte[] payload = "123456789"u8.ToArray();
        File.WriteAllBytes(path, Build(("BOOT", payload, "cbf43926")));
        try
        {
            var app = UpdateAppFile.Parse(path);
            var (computed, match) = UpdateAppFile.VerifyEntry(path, app.Entries[0]);
            Assert.Equal("cbf43926", computed);
            Assert.True(match);
        }
        finally { File.Delete(path); }

        // wrong stored CRC -> mismatch
        File.WriteAllBytes(path, Build(("BOOT", payload, "deadbeef")));
        try
        {
            var app = UpdateAppFile.Parse(path);
            var (computed, match) = UpdateAppFile.VerifyEntry(path, app.Entries[0]);
            Assert.Equal("cbf43926", computed);
            Assert.False(match);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ModuleRomDir_ReturnsAgentPath()
    {
        var (device, cl) = MakeClient();
        using (device)
        {
            cl.Connect(MockAgent.DeviceCode);
            var (status, dir) = cl.ModuleRomDir(ProtocolConsts.RomDirOta, 12345678);
            Assert.Equal(1, status);
            Assert.Equal("/data/update/HiSuiteOUC", dir);
        }
    }

    [Fact]
    public void ExtractAll_WritesVerifiedPayloads()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".app");
        byte[] boot = new byte[300];
        new Random(42).NextBytes(boot);
        string bootCrc = Crc32Hex(boot);
        File.WriteAllBytes(path, Build(("BOOT", boot, bootCrc), ("CRC", "dircrc"u8.ToArray(), null)));
        string outDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            int written = UpdateAppFile.ExtractAll(path, outDir);
            Assert.Equal(2, written);
            Assert.Equal(boot, File.ReadAllBytes(Path.Combine(outDir, "BOOT")));
            Assert.Equal("dircrc", File.ReadAllText(Path.Combine(outDir, "CRC")));

            // corrupt stored CRC -> extraction refuses
            File.WriteAllBytes(path, Build(("BOOT", boot, "deadbeef")));
            Assert.Throws<ProtocolException>(() => UpdateAppFile.ExtractAll(path, outDir));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(outDir, recursive: true);
        }
    }

    private static string Crc32Hex(byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return (~crc).ToString("x8");
    }

    [Fact]
    public void ScanSeed_ParsesCdnUrlShapes()
    {
        // Team MT archive shape (no g-segment)
        var seed = FirmwareScan.SeedFromUrl(
            "http://update.dbankcdn.com/TDS/data/files/p3/s15/G1018/v386379/full/filelist.xml");
        Assert.NotNull(seed);
        Assert.Equal("http://update.dbankcdn.com/TDS/data/files/p3/s15/G1018/",
            seed!.Value.Prefix);
        Assert.Equal(386379, seed.Value.SeedVersion);
        Assert.Equal("", seed.Value.FSeg);   // Team MT shape has no f-segment

        // gist shape with g-segment and f2
        var seed2 = FirmwareScan.SeedFromUrl(
            "https://update.hicloud.com:8180/TDS/data/files/p9/s115/G345/g0/v10149/f2/full/x.zip");
        Assert.NotNull(seed2);
        Assert.Equal("https://update.hicloud.com:8180/TDS/data/files/p9/s115/G345/g0/",
            seed2!.Value.Prefix);
        Assert.Equal(10149, seed2.Value.SeedVersion);
        Assert.Equal("f2", seed2.Value.FSeg);

        // user-submission dir — no v segment, no /full/ tail
        Assert.Null(FirmwareScan.SeedFromUrl(
            "http://example.com/dir/subdir/other/filelist.xml"));
    }

    private static (MockAgent Device, HiSuiteClient Client) MakeClient()
    {
        var device = new MockAgent();
        var t = Transport.Connect("127.0.0.1", device.Port);
        return (device, new HiSuiteClient(t));
    }
}
