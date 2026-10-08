using System.Diagnostics;

namespace HiSuitePort.Core;

/// <summary>APK e.java / i0.x1 / i0.v0: cmd 578 hashes files on the phone,
/// returning one SHA-256 per path in reply 579. No file contents cross USB.</summary>
public static class DeviceFileHash
{
    public static string? GetSha256(this Session session, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) throw new ArgumentException("Invalid device path.");
        string marker = Guid.NewGuid().ToString("N");
        var reply = session.Request(578, PbWriter.Concat(PbWriter.Varint(1, 578),
            PbWriter.String(2, path), PbWriter.String(3, marker)), expect: 579, timeoutMs: 30 * 60 * 1000);
        var reader = new PbReader(reply.Body);
        var hashes = new List<string>();
        string? echo = null;
        while (reader.Next())
        {
            if (reader.FieldNumber == 2 && reader.WireType == 2) hashes.Add(reader.ReadString());
            else if (reader.FieldNumber == 3 && reader.WireType == 2) echo = reader.ReadString();
            else reader.Skip();
        }
        if (echo != marker || hashes.Count != 1)
            throw new ProtocolException("Malformed device SHA-256 reply.");
        // The agent returns an empty string if it cannot open/hash the file.
        if (hashes[0].Length == 0) return null;
        if (!IsSha256(hashes[0])) throw new ProtocolException("Invalid device SHA-256 value.");
        return hashes[0];
    }

    public static string? GetAdbSha256(string? serial, string path)
    {
        if (string.IsNullOrWhiteSpace(serial)) return null;
        // adb shell joins arguments into shell code: quote the remote path ourselves.
        if (path.Contains('\0') || path.Contains('\n') || path.Contains('\r')) throw new ArgumentException("Invalid device path.");
        string quoted = "'" + path.Replace("'", "'\\''") + "'";
        var start = new ProcessStartInfo("adb");
        start.ArgumentList.Add("-s"); start.ArgumentList.Add(serial);
        start.ArgumentList.Add("shell"); start.ArgumentList.Add("sha256sum -- " + quoted);
        var result = AdbProcess.Run(start, 30 * 60 * 1000);
        if (result.Code != 0) return null; // e.g. shell cannot access the private OTA directory.
        string hash = result.Out.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return IsSha256(hash) ? hash : null;
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
}
