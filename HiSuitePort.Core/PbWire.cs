using System.Buffers.Binary;

namespace HiSuitePort.Core;

public class ProtocolException : Exception
{
    public ProtocolException(string message) : base(message) { }
}

public sealed class AuthRejected : Exception
{
    public AuthRejected(string message) : base(message) { }
}

/// <summary>Minimal protobuf wire-format reader (field numbers + values only,
/// no schema). Values stay raw: varints as ulong, length-delimited as bytes.
/// Mirrors huite.protocol.parse_pb semantics for the fields we consume.</summary>
public sealed class PbReader
{
    private readonly byte[] _data;
    private int _pos;

    public PbReader(byte[] data) { _data = data; }

    public int Position => _pos;
    public int FieldNumber { get; private set; }
    public int WireType { get; private set; }

    public bool Next()
    {
        if (_pos >= _data.Length) return false;
        ulong tag = ReadVarint();
        if ((tag >> 3) is 0 or > 536870911)
            throw new ProtocolException("invalid protobuf field number");
        FieldNumber = (int)(tag >> 3);
        WireType = (int)(tag & 7);
        return true;
    }

    public ulong ReadVarint()
    {
        ulong v = 0;
        int shift = 0;
        while (true)
        {
            if (_pos >= _data.Length) throw new ProtocolException("truncated varint");
            byte b = _data[_pos++];
            if (shift == 63 && b > 1) throw new ProtocolException("varint overflow");
            v |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return v;
            shift += 7;
            if (shift > 63) throw new ProtocolException("varint too long");
        }
    }

    public byte[] ReadBytes()
    {
        ulong len = ReadVarint();
        if (len > (ulong)(_data.Length - _pos)) throw new ProtocolException("truncated field");
        var outp = new byte[len];
        Array.Copy(_data, _pos, outp, 0, (long)len);
        _pos += (int)len;
        return outp;
    }

    public string ReadString() => System.Text.Encoding.UTF8.GetString(ReadBytes());

    public int ReadInt32() => unchecked((int)ReadVarint());
    public long ReadInt64() => unchecked((long)ReadVarint());

    /// <summary>Consume the current field's payload (unknown-field skip).</summary>
    public void Skip()
    {
        switch (WireType)
        {
            case 0: ReadVarint(); break;
            case 1: Advance(8); break;
            case 2:
                ulong length = ReadVarint();
                if (length > (ulong)(_data.Length - _pos)) throw new ProtocolException("truncated field");
                Advance((int)length);
                break;
            case 5: Advance(4); break;
            default: throw new ProtocolException($"unsupported wire type {WireType}");
        }
    }

    private void Advance(int n)
    {
        if (n < 0 || n > _data.Length - _pos) throw new ProtocolException("truncated field");
        _pos += n;
    }

    /// <summary>First varint value of a field, or a default if absent.
    /// Non-matching fields are skipped so the walk stays aligned.</summary>
    public static long GetVarint(byte[] body, int field, long fallback = 0)
    {
        var r = new PbReader(body);
        while (r.Next())
        {
            if (r.FieldNumber == field && r.WireType == 0) return r.ReadInt64();
            r.Skip();
        }
        return fallback;
    }

    /// <summary>First bytes/string value of a field, or null if absent.</summary>
    public static byte[]? GetBytes(byte[] body, int field)
    {
        var r = new PbReader(body);
        while (r.Next())
        {
            if (r.FieldNumber == field && r.WireType == 2) return r.ReadBytes();
            r.Skip();
        }
        return null;
    }
}

public static class PbWriter
{
    public static byte[] Varint(int field, ulong value)
    {
        var outp = new List<byte>(10);
        WriteVarint(outp, (ulong)((uint)field << 3));
        WriteVarint(outp, value);
        return outp.ToArray();
    }

    public static byte[] Bytes(int field, ReadOnlySpan<byte> payload)
    {
        var outp = new List<byte>(10 + payload.Length);
        WriteVarint(outp, (ulong)((uint)field << 3 | 2));
        WriteVarint(outp, (ulong)payload.Length);
        foreach (var b in payload) outp.Add(b);
        return outp.ToArray();
    }

    public static byte[] String(int field, string s) =>
        Bytes(field, System.Text.Encoding.UTF8.GetBytes(s));

    public static byte[] Concat(params byte[][] parts)
    {
        int len = 0;
        foreach (var p in parts) len += p.Length;
        var outp = new byte[len];
        int off = 0;
        foreach (var p in parts) { p.CopyTo(outp, off); off += p.Length; }
        return outp;
    }

    private static void WriteVarint(List<byte> outp, ulong v)
    {
        while (true)
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            if (v != 0) outp.Add((byte)(b | 0x80));
            else { outp.Add(b); return; }
        }
    }
}
