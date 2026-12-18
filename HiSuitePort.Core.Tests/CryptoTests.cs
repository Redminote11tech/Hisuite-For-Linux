using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace HiSuitePort.Core.Tests;

public class CryptoTests
{
    [Fact]
    public void MacLayout_MatchesDecompile()
    {
        // c.g(): LE32(type) LE32(seq) LE32(type) flags body[:260] iv
        byte[] token = new byte[32]; Array.Fill(token, (byte)0xAA);
        byte[] body = [0x01, 0x02, 0x03];
        byte[] iv = new byte[16]; Array.Fill(iv, (byte)0xBB);

        var payload = new List<byte>();
        void Le32(int v)
        {
            payload.Add((byte)v); payload.Add((byte)(v >> 8));
            payload.Add((byte)(v >> 16)); payload.Add((byte)(v >> 24));
        }
        Le32(0xF0); Le32(7); Le32(0xF0);
        payload.Add(0x03);
        payload.AddRange(body);
        payload.AddRange(iv);
        string expect;
        using (var hmac = new HMACSHA256(token))
            expect = Convert.ToHexString(hmac.ComputeHash(payload.ToArray()));

        // uppercase hex, matching agent h.b() ('0123456789ABCDEF')
        Assert.Equal(expect, AesUtil.MacHex(token, 0xF0, 7, 0x03, body, iv));
    }

    [Fact]
    public void SessionMaterial_OaepRoundtrip()
    {
        byte[] k = RandomNumberGenerator.GetBytes(16);
        byte[] challenge = RandomNumberGenerator.GetBytes(16);
        byte[] blob = MockAgent.RsaOaepSha256Encrypt(
            CommBaseKey.UnsignedBE(ProtocolConsts.RsaModulusHex.FromHex()),
            ProtocolConsts.RsaExponent, PbWriter.Concat(k, challenge));
        byte[] recovered = CommBaseKey.RecoverSessionMaterial(blob);
        Assert.Equal(32, recovered.Length);
        Assert.Equal(PbWriter.Concat(k, challenge), recovered);
    }

    [Fact]
    public void CbcPkcs7_Roundtrip()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] iv = RandomNumberGenerator.GetBytes(16);
        byte[] plain = Encoding.ASCII.GetBytes("hello huite-port");
        Assert.Equal(plain, AesUtil.DecryptCbcPkcs7(key, iv,
            AesUtil.EncryptCbcPkcs7(key, iv, plain)));
    }

    [Fact]
    public void Cfb128_ChunksMatchOneShot()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] iv = RandomNumberGenerator.GetBytes(16);
        byte[] plain = RandomNumberGenerator.GetBytes(100 * 1024 + 37);
        var stream = new AesUtil.Cfb128(key, iv);
        var chunked = new List<byte>();
        for (int off = 0; off < plain.Length; off += 8192)
        {
            int n = Math.Min(8192, plain.Length - off);
            chunked.AddRange(stream.Encrypt(plain.AsSpan(off, n).ToArray()));
        }
        var oneShot = new AesUtil.Cfb128(key, iv).Encrypt(plain);
        Assert.Equal(oneShot, chunked);
    }

    [Fact]
    public void Pbkdf2_300k_Vector()
    {
        // deterministic: same inputs -> same 32-byte hash (cmd-71 gate KDF)
        byte[] salt = Convert.FromHexString("00112233445566778899aabbccddeeff");
        byte[] a = Rfc2898DeriveBytes.Pbkdf2("25825483", salt, 300000, HashAlgorithmName.SHA1, 32);
        byte[] b = Rfc2898DeriveBytes.Pbkdf2("25825483", salt, 300000, HashAlgorithmName.SHA1, 32);
        Assert.Equal(a, b);
        Assert.Equal(32, a.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(257)]
    public void Gcm16_Roundtrip(int length)
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] iv = RandomNumberGenerator.GetBytes(16);
        byte[] plain = RandomNumberGenerator.GetBytes(length);
        byte[] ctAndTag = AesUtil.EncryptGcm16(key, iv, plain);
        Assert.Equal(length + 16, ctAndTag.Length);
        Assert.Equal(plain, AesUtil.DecryptGcm16(key, iv, ctAndTag));
    }

    [Fact]
    public void Gcm16_TamperedTagOrCiphertext_Throws()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] iv = RandomNumberGenerator.GetBytes(16);
        byte[] plain = Encoding.UTF8.GetBytes("harmonyos-next-frame");
        byte[] ctAndTag = AesUtil.EncryptGcm16(key, iv, plain);

        byte[] badTag = (byte[])ctAndTag.Clone();
        badTag[^1] ^= 0x01;
        Assert.Throws<CryptographicException>(() => AesUtil.DecryptGcm16(key, iv, badTag));

        byte[] badCt = (byte[])ctAndTag.Clone();
        badCt[0] ^= 0x80;
        Assert.Throws<CryptographicException>(() => AesUtil.DecryptGcm16(key, iv, badCt));
    }

    [Fact]
    public void BrainpoolP256r1_CompressDecompress_Roundtrip()
    {
        var curve = ECCurve.CreateFromOid(AesUtil.BrainpoolP256r1Oid);
        for (int i = 0; i < 16; i++)
        {
            using var ecdh = ECDiffieHellman.Create(curve);
            var q = ecdh.ExportParameters(includePrivateParameters: false).Q;
            byte[] compressed = AesUtil.CompressBrainpoolP256r1(q);
            Assert.Equal(33, compressed.Length);
            Assert.True(compressed[0] is 0x02 or 0x03);
            var (x, y) = AesUtil.DecompressBrainpoolP256r1(compressed);
            Assert.Equal(AesUtil.PadBigEndian32(q.X!), x);
            Assert.Equal(AesUtil.PadBigEndian32(q.Y!), y);
        }
    }

    [Fact]
    public void BrainpoolP256r1_RejectsInvalidPoints()
    {
        // Wrong length / prefix
        Assert.Throws<ProtocolException>(() => AesUtil.DecompressBrainpoolP256r1(new byte[32]));
        byte[] badPrefix = new byte[33];
        badPrefix[0] = 0x04;
        Assert.Throws<ProtocolException>(() => AesUtil.DecompressBrainpoolP256r1(badPrefix));

        // X >= p (all 0xFF)
        byte[] outOfRange = new byte[33];
        outOfRange[0] = 0x02;
        Array.Fill(outOfRange, (byte)0xFF, 1, 32);
        Assert.Throws<ProtocolException>(() => AesUtil.DecompressBrainpoolP256r1(outOfRange));

        // Find an X < p where x^3 + ax + b is a non-residue (not on curve) and verify rejection
        byte[] offCurve = new byte[33];
        offCurve[0] = 0x02;
        bool rejected = false;
        for (byte candidate = 1; candidate < 64; candidate++)
        {
            offCurve[32] = candidate;
            try { AesUtil.DecompressBrainpoolP256r1(offCurve); }
            catch (ProtocolException) { rejected = true; break; }
        }
        Assert.True(rejected, "Expected at least one off-curve X coordinate to be rejected.");
    }
}
