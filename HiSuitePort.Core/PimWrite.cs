using System.Security.Cryptography;

namespace HiSuitePort.Core;

// Write operations: contacts (d.java), app install/uninstall (b.java/f0/a.java).

public sealed record NewContact(string GivenName, string FamilyName,
    IReadOnlyList<string> Phones, IReadOnlyList<string> Emails,
    string? Organisation = null, string? Note = null, byte[]? OriginalData = null);

public static class PimWrite
{
    /// <summary>Build an i0.d1 contact message (type 170) — field map per
    /// i0/d1.java:393-516, sub-messages y5(171)/a6(172)/q1(173)/n4(175).</summary>
    public static byte[] BuildD1(long rawContactId, NewContact c)
    {
        var parts = new List<byte[]> { PbWriter.Varint(1, 170) };
        if (rawContactId != 0) parts.Add(PbWriter.Varint(2, (ulong)rawContactId));
        parts.Add(PbWriter.Bytes(5, PbWriter.Concat(
            PbWriter.Varint(1, 171),
            PbWriter.String(2, c.GivenName),
            PbWriter.String(3, c.FamilyName))));
        foreach (var phone in c.Phones)
            parts.Add(PbWriter.Bytes(6, PbWriter.Concat(
                PbWriter.Varint(1, 172),
                PbWriter.Varint(2, 2),          // data2 = TYPE_MOBILE
                PbWriter.String(4, phone))));
        foreach (var email in c.Emails)
            parts.Add(PbWriter.Bytes(7, PbWriter.Concat(
                PbWriter.Varint(1, 173),
                PbWriter.Varint(2, 1),          // data2 = TYPE_HOME
                PbWriter.String(4, email))));
        if (!string.IsNullOrEmpty(c.Organisation))
            parts.Add(PbWriter.Bytes(15, PbWriter.Concat(
                PbWriter.Varint(1, 175),
                PbWriter.String(2, c.Organisation!))));
        if (!string.IsNullOrEmpty(c.Note))
            parts.Add(PbWriter.String(13, c.Note));
        var updated = PbWriter.Concat(parts.ToArray());
        return c.OriginalData == null ? updated : PreserveUneditedFields(c.OriginalData, updated);
    }

    private static List<(int Field, byte[] Raw, byte[]? Body)> Fields(byte[] message)
    {
        var result = new List<(int, byte[], byte[]?)>();
        var reader = new PbReader(message);
        while (reader.Position < message.Length)
        {
            int start = reader.Position;
            reader.Next();
            byte[]? body = reader.WireType == 2 ? reader.ReadBytes() : null;
            if (reader.WireType != 2) reader.Skip();
            result.Add((reader.FieldNumber, message[start..reader.Position], body));
        }
        return result;
    }

    private static byte[] PreserveUneditedFields(byte[] original, byte[] updated)
    {
        var old = Fields(original);
        var output = new List<byte[]>();
        var edited = new HashSet<int> { 1, 2, 5, 6, 7, 13, 15 };
        output.AddRange(old.Where(f => !edited.Contains(f.Field)).Select(f => f.Raw));
        foreach (var field in Fields(updated))
        {
            if (field.Field is 5 or 15 && field.Body != null)
            {
                var prior = old.FirstOrDefault(f => f.Field == field.Field).Body;
                var replaced = field.Field == 5 ? new[] { 1, 2, 3 } : new[] { 1, 2 };
                var extra = prior == null ? Array.Empty<byte[]>() : Fields(prior)
                    .Where(f => !replaced.Contains(f.Field)).Select(f => f.Raw).ToArray();
                output.Add(PbWriter.Bytes(field.Field, PbWriter.Concat(
                    extra.Append(field.Body).ToArray())));
            }
            else if (field.Field is 6 or 7 && field.Body != null)
            {
                string value = Pim.Str(field.Body, 4);
                var prior = old.FirstOrDefault(f => f.Field == field.Field &&
                    f.Body != null && Pim.Str(f.Body, 4) == value);
                output.Add(prior.Raw ?? field.Raw);
            }
            else output.Add(field.Raw);
        }
        return PbWriter.Concat(output.ToArray());
    }

    /// <summary>cmd 151 (i0.g: f2 = d1) -> reply 152 (i0.h(0)): f2 = new
    /// raw-contact id, f3 = status 1 ok / 2 fail (h0/c.java:60-77).</summary>
    public static long AddContact(this Session s, NewContact c)
    {
        var req = PbWriter.Concat(PbWriter.Varint(1, 151), PbWriter.Bytes(2, BuildD1(0, c)));
        var reply = s.Request(151, req, expect: 152);
        long status = PbReader.GetVarint(reply.Body, 3, fallback: 2);
        if (status != 1)
            throw new PimStatusException($"add contact failed (status={status})");
        return PbReader.GetVarint(reply.Body, 2);
    }

    /// <summary>cmd 155 (i0.e4: f2 = d1 with raw_contact_id) -> reply 156
    /// (i0.q(9)): f2 = status (d.java:273-456 rewrites all Data rows).</summary>
    public static void ModifyContact(this Session s, long rawContactId, NewContact c)
    {
        var req = PbWriter.Concat(PbWriter.Varint(1, 155),
            PbWriter.Bytes(2, BuildD1(rawContactId, c)));
        var reply = s.Request(155, req, expect: 156);
        long status = PbReader.GetVarint(reply.Body, 2, fallback: 2);
        if (status != 1)
            throw new PimStatusException($"modify contact failed (status={status})");
    }

    /// <summary>cmd 159 (i0.j: f2 = repeated g3) -> reply 160 (i0.k(0)): f2 =
    /// status, f3 = repeated g3 with new ids (d.java:124-173).</summary>
    public static void AddGroup(this Session s, string title)
    {
        var g3 = PbWriter.Concat(
            PbWriter.Varint(1, 177),
            PbWriter.String(3, title),
            PbWriter.String(4, "Phone"),
            PbWriter.String(5, "com.android.huawei.phone"));
        var req = PbWriter.Concat(PbWriter.Varint(1, 159), PbWriter.Bytes(2, g3));
        var reply = s.Request(159, req, expect: 160);
        if (PbReader.GetVarint(reply.Body, 2, fallback: 2) != 1)
            throw new PimStatusException("add group failed");
    }
}

public static class AppsWrite
{
    /// <summary>Install an APK already pushed to the device. cmd 34 (i0.p3:
    /// f2 = device apk path, f3 = sha256, f4 = bool) is acked by d4; the
    /// result arrives asynchronously as a type-35 push (i0.n(2)): f2 = sha,
    /// f3 = status (1 ok, negatives per i0/n.java:76-223).</summary>
    public static long InstallApk(this Session s, string deviceApkPath, string localApkPath,
        int timeoutMs = 180_000)
    {
        lock (s.RequestGate)
        {
        s.EnablePushChannel();
        byte[] sha;
        using (var sha256 = SHA256.Create())
        using (var apk = File.OpenRead(localApkPath))
            sha = sha256.ComputeHash(apk);
        var req = PbWriter.Concat(
            PbWriter.Varint(1, 34),
            PbWriter.String(2, deviceApkPath),
            PbWriter.String(3, sha.ToHex()),
            PbWriter.Varint(4, 1));
        s.Request(34, req, expect: ProtocolConsts.CmdGenericAck);
        // wait for the async result push
        var old = ((System.Net.Sockets.NetworkStream)s.Stream).ReadTimeout;
        ((System.Net.Sockets.NetworkStream)s.Stream).ReadTimeout = timeoutMs;
        try
        {
            while (true)
            {
                var f = s.RecvFrame();
                if (f.Type == 35)
                    return PbReader.GetVarint(f.Body, 3, fallback: -203);
                if (f.Type == ProtocolConsts.CmdDisconnectErr)
                    throw new ProtocolException("device disconnected during install");
                // anything else (interleaved pushes) is dropped
            }
        }
        finally
        {
            ((System.Net.Sockets.NetworkStream)s.Stream).ReadTimeout = old;
        }
        }
    }

    /// <summary>cmd 32 (i0.d6: f2 = package) -> ack d4, result as type-33 push
    /// (i0.n(4)): f3 = package, f4 = status 1 ok (b.java:185-213).</summary>
    public static long UninstallApp(this Session s, string packageName, int timeoutMs = 120_000)
    {
        lock (s.RequestGate)
        {
        s.EnablePushChannel();
        var req = PbWriter.Concat(PbWriter.Varint(1, 32), PbWriter.String(2, packageName));
        s.Request(32, req, expect: ProtocolConsts.CmdGenericAck);
        var old = ((System.Net.Sockets.NetworkStream)s.Stream).ReadTimeout;
        ((System.Net.Sockets.NetworkStream)s.Stream).ReadTimeout = timeoutMs;
        try
        {
            while (true)
            {
                var f = s.RecvFrame();
                if (f.Type == 33)
                {
                    if (Pim.Str(f.Body, 3) == packageName)
                        return PbReader.GetVarint(f.Body, 4, fallback: -20);
                    // status push for a different package — keep waiting
                }
                else if (f.Type == ProtocolConsts.CmdDisconnectErr)
                {
                    throw new ProtocolException("device disconnected during uninstall");
                }
            }
        }
        finally
        {
            ((System.Net.Sockets.NetworkStream)s.Stream).ReadTimeout = old;
        }
        }
    }
}

public static class StatusText
{
    public static string DescribeInstall(long status) => status switch
    {
        1 => "installed",
        -200 => "sha256 mismatch",
        -202 => "I/O error on device",
        -203 => "install failed (generic)",
        _ => $"status {status}",
    };
}
