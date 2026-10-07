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
}
