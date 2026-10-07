namespace HiSuitePort.Core;

/// <summary>One image inside a Huawei UPDATE.APP container (one 55AA5AA5
/// chunk). Offset is the absolute chunk start, Size the payload length.</summary>
public sealed record UpdateAppEntry(
    string Name, long Offset, long HeaderLen, long Size, string? ChecksumHex);

/// <summary>Huawei UPDATE.APP container parser — the dload firmware format the
/// phone's recovery reads for local ("user SD") updates. The file is a flat
/// sequence of chunks; every chunk starts with the magic 55 AA 5A A5 followed
/// by a little-endian header (header length @4, payload size @24, image name
/// @60..91, variable checksum blob @98..headerLen). Mirrors splituapp/huextract.
/// The first chunk is typically the directory blob ("CRC").</summary>
public sealed class UpdateAppFile
{
    public const uint Magic = 0xA55AAA55;   // bytes 55 AA 5A A5 read little-endian
    private const long MaxHeaderLen = 1 << 20;
    private const int MaxEntries = 4096;

    public IReadOnlyList<UpdateAppEntry> Entries { get; init; } =
        Array.Empty<UpdateAppEntry>();

    public long TotalSize { get; init; }
    public long PayloadSize => Entries.Sum(e => e.Size);

    public static bool LooksLikeUpdateApp(string path)
    {
        try
        {
            using var s = File.OpenRead(path);
            Span<byte> magic = stackalloc byte[4];
            return s.Read(magic) == 4 &&
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(magic) == Magic;
        }
        catch { return false; }
    }

    public static UpdateAppFile Parse(string path)
    {
        using var s = File.OpenRead(path);
        long len = s.Length;
        var entries = new List<UpdateAppEntry>();
        Span<byte> hdr = stackalloc byte[98];
        long pos = 0;
        while (pos < len)
        {
            if (len - pos < 98)
                throw new ProtocolException(
                    $"UPDATE.APP truncated: {len - pos} B left at offset {pos}");
            s.Seek(pos, SeekOrigin.Begin);
            int got = 0;
            while (got < 98)
            {
                int n = s.Read(hdr[got..]);
                if (n == 0) throw new ProtocolException("UPDATE.APP truncated header");
                got += n;
            }
            if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(hdr) != Magic)
                throw new ProtocolException(
                    $"UPDATE.APP: bad chunk magic at offset {pos} — not a Huawei update container");
            uint headerLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..]);
            uint fileSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(hdr[24..]);
            if (headerLen < 98 || headerLen > MaxHeaderLen)
                throw new ProtocolException(
                    $"UPDATE.APP: implausible header length {headerLen} at offset {pos}");
            string name = System.Text.Encoding.UTF8.GetString(hdr[60..92])
                .TrimEnd('\0').Trim();
            string? checksum = ReadChecksum(s, pos, headerLen);
            entries.Add(new UpdateAppEntry(name, pos, headerLen, fileSize, checksum));
            if (entries.Count > MaxEntries)
                throw new ProtocolException("UPDATE.APP: implausible entry count");
            long next = (pos + headerLen + fileSize + 3) & ~3L;
            if (next > len)
                throw new ProtocolException(
                    $"UPDATE.APP truncated: chunk at {pos} needs {headerLen + fileSize} B, " +
                    $"only {len - pos} B left");
            if (next <= pos) throw new ProtocolException("UPDATE.APP: non-advancing chunk");
            pos = next;
        }
        return new UpdateAppFile { Entries = entries, TotalSize = len };
    }

    private static string? ReadChecksum(FileStream s, long pos, uint headerLen)
    {
        int blobLen = (int)(headerLen - 98);
        if (blobLen is <= 0 or > 256) return null;
        s.Seek(pos + 98, SeekOrigin.Begin);
        var blob = new byte[blobLen];
        int got = 0;
        while (got < blobLen)
        {
            int n = s.Read(blob, got, blobLen - got);
            if (n == 0) return null;
            got += n;
        }
        string ascii = System.Text.Encoding.ASCII.GetString(blob).TrimEnd('\0', ' ');
        return ascii.All(c => Uri.IsHexDigit(c)) && ascii.Length > 0 ? ascii : null;
    }

    /// <summary>Streams a chunk payload and computes its zlib CRC-32 (the
    /// checksum the reference tools compare against). Returns the computed hex
    /// and whether it matches the stored checksum (null when the stored blob
    /// is not an 8-digit hex CRC).</summary>
    public static (string Computed, bool? Match) VerifyEntry(
        string path, UpdateAppEntry entry)
    {
        using var s = File.OpenRead(path);
        s.Seek(entry.Offset + entry.HeaderLen, SeekOrigin.Begin);
        uint crc = 0xFFFFFFFFu;
        var buf = new byte[65536];
        long left = entry.Size;
        while (left > 0)
        {
            int n = s.Read(buf, 0, (int)Math.Min(buf.Length, left));
            if (n == 0) throw new ProtocolException("UPDATE.APP: truncated payload");
            for (int i = 0; i < n; i++)
            {
                crc ^= buf[i];
                for (int b = 0; b < 8; b++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
            left -= n;
        }
        string computed = (~crc).ToString("x8");
        bool? match = entry.ChecksumHex?.ToLowerInvariant() is { } want && want.Length == 8
            ? computed == want : null;
        return (computed, match);
    }

    /// <summary>Extract one entry to <paramref name="destPath"/> (streamed).
    /// Returns the payload's zlib CRC-32. When the entry carries an 8-digit
    /// hex checksum and it doesn't match, throws — a corrupt image is worse
    /// than a refused one.</summary>
    public static string ExtractEntry(string appPath, UpdateAppEntry e,
        string destPath, Action<long, long>? progress = null, bool verifyCrc = true)
    {
        using var src = File.OpenRead(appPath);
        using var dst = File.Create(destPath);
        src.Seek(e.Offset + e.HeaderLen, SeekOrigin.Begin);
        uint crc = 0xFFFFFFFFu;
        var buf = new byte[65536];
        long left = e.Size;
        while (left > 0)
        {
            int n = src.Read(buf, 0, (int)Math.Min(buf.Length, left));
            if (n == 0) throw new ProtocolException("UPDATE.APP: truncated payload");
            dst.Write(buf, 0, n);
            for (int i = 0; i < n; i++)
            {
                crc ^= buf[i];
                for (int b = 0; b < 8; b++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
            left -= n;
            progress?.Invoke(e.Size - left, e.Size);
        }
        string computed = (~crc).ToString("x8");
        if (verifyCrc && e.ChecksumHex?.ToLowerInvariant() is { Length: 8 } want
            && computed != want)
            throw new ProtocolException(
                $"CRC mismatch for {e.Name}: stored {want}, computed {computed} — " +
                "the file is corrupt; re-download the UPDATE.APP");
        return computed;
    }

    /// <summary>Extract every entry into <paramref name="outDir"/> (created on
    /// demand). Names are sanitized to plain file names. Returns the number of
    /// files written.</summary>
    public static int ExtractAll(string appPath, string outDir,
        Action<string, long, long>? progress = null, bool verifyCrc = true)
    {
        var app = Parse(appPath);
        Directory.CreateDirectory(outDir);
        int written = 0;
        foreach (var e in app.Entries)
        {
            string name = string.Join("_", e.Name.Split(
                Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
            if (name.Length == 0) name = $"entry_{e.Offset}";
            string dest = Path.Combine(outDir, name);
            progress?.Invoke(e.Name, 0, e.Size);
            ExtractEntry(appPath, e, dest, (done, total) => progress?.Invoke(e.Name, done, total),
                verifyCrc);
            written++;
            progress?.Invoke(e.Name, e.Size, e.Size);
        }
        return written;
    }
}
