using System.Buffers.Binary;

namespace HiSuitePort.Core;

// Message shapes transcribed from the decompiled agent (com/huawei/hisuite/
// d.java,q.java,b.java,i.java + h0/c.java, i0/l2,d1,a6,y5,g3,q,h1,k,n5.java).

public sealed record SmsEntry(long Id, long ThreadId, long Date, string Address,
    string Body, int SmsType, int Read);

public sealed record ContactEntry(long Id, string DisplayName,
    IReadOnlyList<string> Phones, IReadOnlyList<string> Emails,
    byte[]? OriginalData = null, string GivenName = "", string FamilyName = "",
    string Organisation = "", string Note = "");

public sealed record ContactGroup(long Id, string Title, string AccountName, string AccountType);

public sealed record AppEntry(string Label, string Package, string Version,
    string Size, string InstalledAt, string SourceDir);

public sealed class PimStatusException : ProtocolException
{
    public PimStatusException(string message) : base(message) { }
}

public static class Pim
{
    // ---- SMS ---------------------------------------------------------------
    /// <summary>cmd 422 -> reply 423 (i0.k(1)): field 2 = status, field 3+
    /// = repeated n5 (fields: 2=_id 3=thread_id 4=date 5=address 6=sub_id
    /// 7=body 8=type 9=read 10=recipients — sms/b.java g()).</summary>
    public static List<SmsEntry> GetSms(this Session s)
    {
        var reply = s.Request(422, expect: 423);
        long status = PbReader.GetVarint(reply.Body, 2, fallback: 1);
        if (status == 2) throw new PimStatusException("SMS list failed (permission not granted on phone)");
        var outp = new List<SmsEntry>();
        var r = new PbReader(reply.Body);
        while (r.Next())
        {
            if (r.FieldNumber != 3 || r.WireType != 2) { Skip(r); continue; }
            byte[] entry = r.ReadBytes();
            outp.Add(new SmsEntry(
                Id: PbReader.GetVarint(entry, 2),
                ThreadId: PbReader.GetVarint(entry, 3),
                Date: PbReader.GetVarint(entry, 4),
                Address: Str(entry, 5),
                Body: Str(entry, 7),
                SmsType: (int)PbReader.GetVarint(entry, 8),
                Read: (int)PbReader.GetVarint(entry, 9)));
        }
        return outp;
    }

    // ---- contacts ------------------------------------------------------------
    /// <summary>cmd 202 attaches the agent's ApkMessagePusher (com/huawei/
    /// hisuite/a.java:202-226) to this connection. Pushed messages (contact
    /// dump batches, async reports) only flow after this; Windows HiSuite
    /// sends it right after the handshake. A batch ends with 203 and must be renewed.</summary>
    public static void EnablePushChannel(this Session s)
    {
        Volatile.Write(ref s.PushPollingEnabled, true);
        s.SendFrame(202, PbWriter.Varint(1, 202), encrypt: true, auth: true);
    }

    /// <summary>cmd 157 -> generic ack 239, then the device PUSHES type-158
    /// batches (i0.l2: field 2 = repeated d1 contact, field 3 = has-more
    /// bool) until has-more is false (com/huawei/hisuite/d.java:252-271).</summary>
    public static List<ContactEntry> GetAllContacts(this Session s)
    {
        lock (s.RequestGate)
        {
            var pending = new Queue<Frame>();
            void Capture(Frame frame) { if (frame.Type is 158 or 203) pending.Enqueue(frame); }
            s.UnsolicitedFrame += Capture;
            try
            {
                s.EnablePushChannel();
                s.Request(157, expect: ProtocolConsts.CmdGenericAck);
                var outp = new List<ContactEntry>();
                var deadline = DateTime.UtcNow.AddMinutes(5);
                while (true)
                {
                    if (DateTime.UtcNow >= deadline) throw new ProtocolException("Timed out waiting for the complete contact list.");
                    var f = pending.Count > 0 ? pending.Dequeue() : s.RecvFrame();
                    if (f.Type == 203) { s.EnablePushChannel(); continue; }
                    if (f.Type != 158)
                    {
                        if (f.Type == ProtocolConsts.CmdDisconnectErr)
                            throw new ProtocolException("device disconnected during contact dump");
                        continue;   // other interleaved pushes
                    }
                    var r = new PbReader(f.Body);
                    bool hasMore = false;
                    while (r.Next())
                    {
                        if (r.FieldNumber == 2 && r.WireType == 2) outp.Add(ParseContact(r.ReadBytes()));
                        else if (r.FieldNumber == 3 && r.WireType == 0) hasMore = r.ReadInt64() != 0;
                        else r.Skip();
                    }
                    if (!hasMore) break;
                }
                return outp;
            }
            finally { s.UnsolicitedFrame -= Capture; }
        }
    }

    private static ContactEntry ParseContact(byte[] entry)
    {
        // d1 (type 170): 2=id 3=str 4=str 5=name(y5: 2=given 3=family)
        // 6=repeated phone(a6: 2=type 3=label 4=number) 7=repeated email
        long id = PbReader.GetVarint(entry, 2);
        string given = "", family = "";
        var phones = new List<string>();
        var emails = new List<string>();
        var r = new PbReader(entry);
        while (r.Next())
        {
            if (r.FieldNumber == 5 && r.WireType == 2)
            {
                var name = r.ReadBytes();
                given = Str(name, 2);
                family = Str(name, 3);
            }
            else if (r.FieldNumber == 6 && r.WireType == 2)
            {
                var phone = r.ReadBytes();
                string number = Str(phone, 4);
                if (number.Length > 0) phones.Add(number);
            }
            else if (r.FieldNumber == 7 && r.WireType == 2)
            {
                var email = r.ReadBytes();
                string addr = Str(email, 4);
                if (addr.Length == 0) addr = Str(email, 2);
                if (addr.Length > 0) emails.Add(addr);
            }
            else r.Skip();
        }
        string display = (given + " " + family).Trim();
        return new ContactEntry(id, display, phones, emails, entry, given, family,
            PbReader.GetBytes(entry, 15) is { } org ? Str(org, 2) : "", Str(entry, 13));
    }

    /// <summary>cmd 153 (i0.h1: field 2 = repeated raw-contact ids) -> reply
    /// type 238 (i0.q(5)): field 2 = status (1 ok / 2 fail).</summary>
    public static void DeleteContacts(this Session s, IReadOnlyList<long> ids)
    {
        var parts = new List<byte[]> { PbWriter.Varint(1, 153) };
        foreach (long id in ids) parts.Add(PbWriter.Varint(2, (ulong)id));
        var reply = s.Request(153, PbWriter.Concat(parts.ToArray()), expect: 238);
        long status = PbReader.GetVarint(reply.Body, 2, fallback: 2);
        if (status != 1) throw new PimStatusException($"delete contacts failed (status={status})");
    }

    /// <summary>cmd 165 -> reply 166 (i0.g0(3)): field 2+ = repeated g3
    /// (2=id 3=title 4=account_name 5=account_type).</summary>
    public static List<ContactGroup> GetContactGroups(this Session s)
    {
        var reply = s.Request(165, expect: 166);
        var outp = new List<ContactGroup>();
        var r = new PbReader(reply.Body);
        while (r.Next())
        {
            if (r.FieldNumber != 2 || r.WireType != 2) { Skip(r); continue; }
            byte[] g = r.ReadBytes();
            outp.Add(new ContactGroup(
                Id: PbReader.GetVarint(g, 2),
                Title: Str(g, 3),
                AccountName: Str(g, 4),
                AccountType: Str(g, 5)));
        }
        return outp;
    }

    // ---- apps ------------------------------------------------------------
    /// <summary>cmd 38 -> reply 39 (i0.g0(2)): field 2+ = repeated i0.d
    /// (type 41): 3=sourceDir 4=label 5=packageName 6=versionName
    /// 7=versionCode 8=size 9=firstInstallTime (f0/a.java c()).</summary>
    public static List<AppEntry> GetApps(this Session s)
    {
        var reply = s.Request(38, expect: 39);
        var outp = new List<AppEntry>();
        var r = new PbReader(reply.Body);
        while (r.Next())
        {
            if (r.FieldNumber != 2 || r.WireType != 2) { Skip(r); continue; }
            byte[] e = r.ReadBytes();
            outp.Add(new AppEntry(
                Label: Str(e, 4),
                Package: Str(e, 5),
                Version: Str(e, 6),
                Size: Str(e, 8),
                InstalledAt: Str(e, 9),
                SourceDir: Str(e, 3)));
        }
        return outp;
    }

    /// <summary>cmd 36 (m2: field 1 = type, field 2 = package name) -> reply
    /// 37 (i0.g0(4)): field 2 = PNG icon bytes.</summary>
    public static byte[]? GetAppIcon(this Session s, string packageName)
    {
        var req = PbWriter.Concat(
            PbWriter.Varint(1, 36),
            PbWriter.String(2, packageName));
        var reply = s.Request(36, req, expect: 37);
        return PbReader.GetBytes(reply.Body, 2);
    }

    // ---- helpers -----------------------------------------------------------
    public static string Str(byte[] msg, int field) =>
        PbReader.GetBytes(msg, field) is { } b
            ? System.Text.Encoding.UTF8.GetString(b) : "";

    private static void Skip(PbReader r) => r.Skip();
}
