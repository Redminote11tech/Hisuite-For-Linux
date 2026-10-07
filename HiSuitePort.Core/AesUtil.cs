using System.Buffers.Binary;
using System.Security.Cryptography;

namespace HiSuitePort.Core;

public sealed record Frame(int Type, int Seq, byte Flags, byte[] Body, byte[]? Iv, string? AuthHex);

/// <summary>AES helpers matching the agent (o0/h.java CipherUtils).</summary>
public static class AesUtil
{
    public static byte[] EncryptCbcPkcs7(byte[] key, byte[] iv, byte[] plain)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Padding = PaddingMode.PKCS7;
        using var enc = aes.CreateEncryptor();
        return enc.TransformFinalBlock(plain, 0, plain.Length);
    }

    public static byte[] DecryptCbcPkcs7(byte[] key, byte[] iv, byte[] ct)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Padding = PaddingMode.PKCS7;
        using var dec = aes.CreateDecryptor();
        return dec.TransformFinalBlock(ct, 0, ct.Length);
    }

    /// <summary>Continuous AES/CFB-128/NoPadding stream. Each chunk is chained
    /// from the last 16 ciphertext bytes (matches huite.commands CFB chaining;
    /// only used for encrypted stream-channel bulk data).</summary>
    public sealed class Cfb128
    {
        private readonly byte[] _key;
        private byte[] _iv;

        public Cfb128(byte[] key, byte[] iv) { _key = key; _iv = (byte[])iv.Clone(); }

        public byte[] Encrypt(ReadOnlySpan<byte> data)
        {
            byte[] ct = new byte[data.Length];
            using var aes = Aes.Create();
            aes.Key = _key;
            aes.Mode = CipherMode.ECB;   // raw block cipher for the CFB keystream
            aes.Padding = PaddingMode.None;
            using var enc = aes.CreateEncryptor();
            byte[] block = new byte[16];
            int off = 0;
            while (off < data.Length)
            {
                int n = Math.Min(16, data.Length - off);
                enc.TransformBlock(_iv, 0, 16, block, 0);
                for (int i = 0; i < n; i++) ct[off + i] = (byte)(data[off + i] ^ block[i]);
                if (n == 16)
                {
                    _iv = new byte[16];
                    Array.Copy(ct, off, _iv, 0, 16);
                }
                off += n;
            }
            return ct;
        }
    }

    /// <summary>c.g(): HMAC-SHA256(token1, LE32(type)||LE32(seq)||LE32(type)||flags||
    /// body[:260]||iv), uppercase hex — the agent compares case-sensitively
    /// against h.b() output.</summary>
    public static string MacHex(byte[] token1, int type, int seq, byte flags,
        byte[] body, byte[]? iv)
    {
        var payload = new List<byte>(260 + 68);
        void Le32(int v)
        {
            payload.Add((byte)v); payload.Add((byte)(v >> 8));
            payload.Add((byte)(v >> 16)); payload.Add((byte)(v >> 24));
        }
        Le32(type); Le32(seq); Le32(type);
        payload.Add(flags);
        int n = Math.Min(body.Length, ProtocolConsts.MacBodyPrefix);
        for (int i = 0; i < n; i++) payload.Add(body[i]);
        if (iv != null) payload.AddRange(iv);
        using var hmac = new HMACSHA256(token1);
        return Convert.ToHexString(hmac.ComputeHash(payload.ToArray()));
    }
}
