using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace HiSuitePort.Core;

/// <summary>Session-material recovery for the cmd-21 key exchange.
/// The device encrypts its 32-byte session material (k || challenge) with the
/// hardcoded Huawei RSA public key; we recover it with the private exponent
/// extracted from CommBase.dll's white-box layer (huite/wbrecover.py, validated
/// e·d ≡ 1 mod λ(n)). Padding = raw RSA + manual PKCS#1-OAEP-MGF1(SHA-256)
/// (CommBase FUN_100a9d20 semantics; port of huite/rsakey.py).</summary>
public static class CommBaseKey
{
    private static (BigInteger N, BigInteger D)? _cached;

    private static (BigInteger N, BigInteger D) Load()
    {
        if (_cached.HasValue) return _cached.Value;
        var asm = typeof(CommBaseKey).Assembly;
        using var stream = asm.GetManifestResourceStream("HiSuitePort.Core.commbase_key.json")
            ?? throw new InvalidOperationException("embedded commbase_key.json missing");
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (!root.GetProperty("validated").GetBoolean())
            throw new InvalidOperationException("recovered key failed validation");
        var n = UnsignedBE(Convert.FromBase64String(root.GetProperty("n").GetString()!));
        var d = UnsignedBE(Convert.FromBase64String(root.GetProperty("d").GetString()!));
        _cached = (n, d);
        return _cached.Value;
    }

    /// <summary>Decrypt the RES1000 blob -> 32-byte session material (k || challenge).</summary>
    public static byte[] RecoverSessionMaterial(byte[] blob)
    {
        if (blob.Length != 256)
            throw new ProtocolException($"unexpected blob length {blob.Length}");
        var (n, d) = Load();
        var m = UnsignedBE(blob);
        byte[] em = BigInteger.ModPow(m, d, n).ToByteArray(isBigEndian: true, isUnsigned: true);
        if (em.Length != 256)
        {
            var padded = new byte[256];
            Array.Copy(em, 0, padded, 256 - em.Length, em.Length);
            em = padded;
        }

        // PKCS#1-OAEP unpad (RFC 8017), SHA-256 both hashes, empty label
        const int hashLen = 32, k = 256;
        var lhash = SHA256.HashData(Array.Empty<byte>());
        var maskedSeed = em[1..(1 + hashLen)];
        var maskedDb = em[(1 + hashLen)..];
        var seed = Xor(maskedSeed, Mgf1(maskedDb, hashLen));
        var db = Xor(maskedDb, Mgf1(seed, k - hashLen - 1));
        for (int i = 0; i < hashLen; i++)
            if (db[i] != lhash[i])
                throw new ProtocolException("OAEP lHash mismatch");
        for (int i = hashLen; i < db.Length; i++)
        {
            if (db[i] == 0x01) return db[(i + 1)..];
            if (db[i] != 0x00) break;
        }
        throw new ProtocolException("OAEP 0x01 separator not found");
    }

    /// <summary>BigInteger's big-endian constructor is two's-complement
    /// (signed); RSA operands must be unsigned, so force a leading 0x00.</summary>
    public static BigInteger UnsignedBE(byte[] be)
    {
        if (be.Length == 0 || be[0] < 0x80) return new BigInteger(be, isBigEndian: true);
        var tmp = new byte[be.Length + 1];
        Array.Copy(be, 0, tmp, 1, be.Length);
        return new BigInteger(tmp, isBigEndian: true);
    }

    public static byte[] Mgf1(byte[] seed, int length)
    {
        var outp = new List<byte>(length + 32);
        for (uint counter = 0; outp.Count < length; counter++)
        {
            var input = new byte[seed.Length + 4];
            Array.Copy(seed, input, seed.Length);
            input[^4] = (byte)(counter >> 24);
            input[^3] = (byte)(counter >> 16);
            input[^2] = (byte)(counter >> 8);
            input[^1] = (byte)counter;
            outp.AddRange(SHA256.HashData(input));
        }
        return outp.GetRange(0, length).ToArray();
    }

    private static byte[] Xor(byte[] a, byte[] b)
    {
        var outp = new byte[a.Length];
        for (int i = 0; i < a.Length; i++) outp[i] = (byte)(a[i] ^ b[i]);
        return outp;
    }
}
