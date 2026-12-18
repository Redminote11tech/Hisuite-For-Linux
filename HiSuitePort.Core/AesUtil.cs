using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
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

    private const int EvpCtrlGcmSetIvlen = 0x9;
    private const int EvpCtrlGcmGetTag = 0x10;
    private const int EvpCtrlGcmSetTag = 0x11;

    [DllImport("libcrypto.so.3", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr EVP_aes_256_gcm();
    [DllImport("libcrypto.so.3", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr EVP_CIPHER_CTX_new();
    [DllImport("libcrypto.so.3", CallingConvention = CallingConvention.Cdecl)]
    private static extern void EVP_CIPHER_CTX_free(IntPtr ctx);
    [DllImport("libcrypto.so.3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EVP_EncryptInit_ex(IntPtr ctx, IntPtr type, IntPtr impl, byte[]? key, byte[]? iv);
    [DllImport("libcrypto.so.3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EVP_EncryptUpdate(IntPtr ctx, byte[] outBuf, out int outLen, byte[] inBuf, int inLen);
    [DllImport("libcrypto.so.3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EVP_EncryptFinal_ex(IntPtr ctx, byte[] outBuf, out int outLen);
    [DllImport("libcrypto.so.3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EVP_DecryptInit_ex(IntPtr ctx, IntPtr type, IntPtr impl, byte[]? key, byte[]? iv);
    [DllImport("libcrypto.so.3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EVP_DecryptUpdate(IntPtr ctx, byte[] outBuf, out int outLen, byte[] inBuf, int inLen);
    [DllImport("libcrypto.so.3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EVP_DecryptFinal_ex(IntPtr ctx, byte[] outBuf, out int outLen);
    [DllImport("libcrypto.so.3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EVP_CIPHER_CTX_ctrl(IntPtr ctx, int type, int arg, byte[]? ptr);

    /// <summary>AES-256-GCM with 16-byte IV and 16-byte tag appended (HMOS 5+/HiSuite 17 framing).</summary>
    public static byte[] EncryptGcm16(byte[] key, byte[] iv, byte[] plain)
    {
        if (key.Length != 32 || iv.Length != 16) throw new CryptographicException("Invalid AES-256-GCM key or 16-byte IV.");
        IntPtr ctx = EVP_CIPHER_CTX_new();
        if (ctx == IntPtr.Zero) throw new CryptographicException("EVP_CIPHER_CTX_new failed.");
        try
        {
            if (EVP_EncryptInit_ex(ctx, EVP_aes_256_gcm(), IntPtr.Zero, null, null) != 1 ||
                EVP_CIPHER_CTX_ctrl(ctx, EvpCtrlGcmSetIvlen, iv.Length, null) != 1 ||
                EVP_EncryptInit_ex(ctx, IntPtr.Zero, IntPtr.Zero, key, iv) != 1)
                throw new CryptographicException("EVP AES-256-GCM encrypt init failed.");
            byte[] ct = new byte[plain.Length];
            int len1 = 0;
            if (plain.Length > 0 && EVP_EncryptUpdate(ctx, ct, out len1, plain, plain.Length) != 1)
                throw new CryptographicException("EVP AES-256-GCM encrypt update failed.");
            byte[] finalBuf = new byte[16];
            if (EVP_EncryptFinal_ex(ctx, finalBuf, out int len2) != 1)
                throw new CryptographicException("EVP AES-256-GCM encrypt final failed.");
            byte[] tag = new byte[16];
            if (EVP_CIPHER_CTX_ctrl(ctx, EvpCtrlGcmGetTag, 16, tag) != 1)
                throw new CryptographicException("EVP AES-256-GCM get tag failed.");
            byte[] result = new byte[len1 + len2 + 16];
            Buffer.BlockCopy(ct, 0, result, 0, len1);
            if (len2 > 0) Buffer.BlockCopy(finalBuf, 0, result, len1, len2);
            Buffer.BlockCopy(tag, 0, result, len1 + len2, 16);
            return result;
        }
        finally { EVP_CIPHER_CTX_free(ctx); }
    }

    /// <summary>Decrypt AES-256-GCM with 16-byte IV and trailing 16-byte tag.</summary>
    public static byte[] DecryptGcm16(byte[] key, byte[] iv, byte[] ctAndTag)
    {
        if (key.Length != 32 || iv.Length != 16 || ctAndTag.Length < 16)
            throw new CryptographicException("Invalid AES-256-GCM input.");
        int ctLen = ctAndTag.Length - 16;
        byte[] ct = ctAndTag[..ctLen];
        byte[] tag = ctAndTag[ctLen..];
        IntPtr ctx = EVP_CIPHER_CTX_new();
        if (ctx == IntPtr.Zero) throw new CryptographicException("EVP_CIPHER_CTX_new failed.");
        try
        {
            if (EVP_DecryptInit_ex(ctx, EVP_aes_256_gcm(), IntPtr.Zero, null, null) != 1 ||
                EVP_CIPHER_CTX_ctrl(ctx, EvpCtrlGcmSetIvlen, iv.Length, null) != 1 ||
                EVP_DecryptInit_ex(ctx, IntPtr.Zero, IntPtr.Zero, key, iv) != 1)
                throw new CryptographicException("EVP AES-256-GCM decrypt init failed.");
            byte[] plain = new byte[ctLen];
            int len1 = 0;
            if (ctLen > 0 && EVP_DecryptUpdate(ctx, plain, out len1, ct, ctLen) != 1)
                throw new CryptographicException("EVP AES-256-GCM decrypt update failed.");
            if (EVP_CIPHER_CTX_ctrl(ctx, EvpCtrlGcmSetTag, 16, tag) != 1)
                throw new CryptographicException("EVP AES-256-GCM set tag failed.");
            byte[] finalBuf = new byte[16];
            if (EVP_DecryptFinal_ex(ctx, finalBuf, out int len2) != 1)
                throw new CryptographicException("EVP AES-256-GCM tag verification failed.");
            if (len1 + len2 == plain.Length) return plain;
            byte[] result = new byte[len1 + len2];
            Buffer.BlockCopy(plain, 0, result, 0, len1);
            if (len2 > 0) Buffer.BlockCopy(finalBuf, 0, result, len1, len2);
            return result;
        }
        finally { EVP_CIPHER_CTX_free(ctx); }
    }

    internal static readonly Oid BrainpoolP256r1Oid = new("1.3.36.3.3.2.8.1.1.7");

    private static readonly BigInteger BrainpoolP = new(
        Convert.FromHexString("A9FB57DBA1EEA9BC3E660A909D838D726E3BF623D52620282013481D1F6E5377"),
        isUnsigned: true, isBigEndian: true);
    private static readonly BigInteger BrainpoolA = new(
        Convert.FromHexString("7D5A0975FC2C3057EEF67530417AFFE7FB8055C126DC5C6CE94A4B44F330B5D9"),
        isUnsigned: true, isBigEndian: true);
    private static readonly BigInteger BrainpoolB = new(
        Convert.FromHexString("26DC5C6CE94A4B44F330B5D9BBD77CBF958416295CF7E1CE6BCCDC18FF8C07B6"),
        isUnsigned: true, isBigEndian: true);

    internal static byte[] PadBigEndian32(byte[] src)
    {
        if (src.Length == 32) return src;
        var dst = new byte[32];
        if (src.Length < 32) Buffer.BlockCopy(src, 0, dst, 32 - src.Length, src.Length);
        else Buffer.BlockCopy(src, src.Length - 32, dst, 0, 32);
        return dst;
    }

    /// <summary>Encode a brainpoolP256r1 public point in 33-byte SEC1 compressed form.</summary>
    public static byte[] CompressBrainpoolP256r1(ECPoint point)
    {
        byte[] x = PadBigEndian32(point.X ?? throw new ArgumentException("Missing EC point X."));
        byte[] y = PadBigEndian32(point.Y ?? throw new ArgumentException("Missing EC point Y."));
        byte[] compressed = new byte[33];
        compressed[0] = (byte)((y[^1] & 1) == 0 ? 0x02 : 0x03);
        Buffer.BlockCopy(x, 0, compressed, 1, 32);
        return compressed;
    }

    /// <summary>Decode and validate a 33-byte SEC1 compressed brainpoolP256r1 point.</summary>
    public static (byte[] X, byte[] Y) DecompressBrainpoolP256r1(byte[] compressed)
    {
        if (compressed.Length != 33 || (compressed[0] != 0x02 && compressed[0] != 0x03))
            throw new ProtocolException("Invalid compressed brainpoolP256r1 public key.");
        byte[] xBytes = compressed[1..33];
        var x = new BigInteger(xBytes, isUnsigned: true, isBigEndian: true);
        if (x >= BrainpoolP)
            throw new ProtocolException("brainpoolP256r1 public key X out of field range.");
        var rhs = (BigInteger.ModPow(x, 3, BrainpoolP) + BrainpoolA * x + BrainpoolB) % BrainpoolP;
        if (rhs < 0) rhs += BrainpoolP;
        // BrainpoolP ≡ 3 (mod 4), so sqrt(rhs) = rhs^((p + 1) / 4) mod p when rhs is a quadratic residue.
        var y = BigInteger.ModPow(rhs, (BrainpoolP + 1) >> 2, BrainpoolP);
        if ((y * y) % BrainpoolP != rhs)
            throw new ProtocolException("Invalid brainpoolP256r1 public key: point not on curve.");
        bool wantOdd = compressed[0] == 0x03;
        if (y.IsEven == wantOdd) y = BrainpoolP - y;
        return (xBytes, PadBigEndian32(y.ToByteArray(isUnsigned: true, isBigEndian: true)));
    }
}
