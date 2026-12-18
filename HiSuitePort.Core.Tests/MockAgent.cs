using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;

namespace HiSuitePort.Core.Tests;

/// <summary>Mock HiSuite device agent for testing HiSuitePort.Core against the
/// decompiled agent behaviour — including the quirks proven on a live phone:
/// device->PC frames declare PLAINTEXT length while sending padded ciphertext,
/// stream-channel frames require the HMAC, and the replay window is shared
/// across connections. Port of huite/huite/mockdev.py.</summary>
public sealed class MockAgent : IDisposable
{
    public const string DeviceCode = "12345678";

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; }
    public int? CloseOnCommand;
    public int DesktopInitializations;
    public string? LastDesktopMode;
    public byte[] K = Array.Empty<byte>();
    public byte[] Challenge = Array.Empty<byte>();
    public byte[] Token1 = Array.Empty<byte>();
    public byte[] AesKey = Array.Empty<byte>();
    public bool HmosMode;
    public bool UseGcm;
    public bool CorruptAuthExchangeMac;
    public int HmosRollbackRequests;
    public long HmosRollbackCode = 1;
    public string HmosRollbackMessage = "rollback started";
    public int SecondaryRandomCodeChecks;
    public bool FaithfulLengths = true;   // false = pre-fix client-style lengths
    public byte[] ReceivedPush = Array.Empty<byte>();
    public string PushPath = "";
    public int? TruncatePullAfter;
    public byte[]? PullData;
    public string? HashReplyOverride;
    public string? HashEchoOverride;
    public int HashRequests;
    public byte[] FileListing = [];
    public long FileListStatus;
    public long CreateFolderStatus, RenameFileStatus = 1, DeleteFileStatus = 1;
    public int FileMutationRequests;
    public int PullRequests;
    public int OtaInstallRequests;
    public bool OtaInstallRollbackRequested;
    public long SaveAuthStatus;
    public string? SavedAuthEnvelope, SavedAuthPath;
    public long OtaStatus = 1;
    public long DirectoryStatus = 1;
    public byte[] PropertyReply = Array.Empty<byte>();
    public Dictionary<string, string>? PropertyValues;
    public string ProductName = "MOCK-TEST";
    public byte[]? DeviceInfoReply;
    public byte[] BackupModules = [];
    public int BackupCompatibilityStatus;
    public bool BackupError;
    public bool BackupResultBeforeAck;
    public bool BackupNeedsSecondPoll;
    public int PushPolls;
    public bool ClosePushReportBatches;
    public bool ContactsBeforeAck, ContactsNeedSecondPoll;
    private byte[]? _pendingContacts;
    public int BackupRequests, RestoreRequests, BackupCleanupRequests;
    public bool IncompleteBackup;
    public bool FailBackupOperation;
    private bool _backupPending;
    public byte[]? PropertyRequest;
    public bool? ProtectedIdentityRequested;
    public long UdidStatus;
    public string PostCustomType = "";
    public string FactoryProductVersion = "";
    public string UpdateParams4 = "{\"k\":\"v\"}";

    private readonly HashSet<int> _seqSeen = new();   // shared across connections

    public MockAgent()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Task.Run(() => AcceptLoop(_cts.Token));
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client = await _listener.AcceptTcpClientAsync(ct);
            _ = Task.Run(() => Handle(client, ct), ct);
        }
    }

    private void Handle(TcpClient client, CancellationToken ct)
    {
        using TcpClient scoped = client;
        var stream = client.GetStream();
        stream.ReadTimeout = 15_000;
        try
        {
            string mode;
            if (HmosMode && Token1.Length > 0)
            {
                // HMOS 5+ secondary channels push ConnectionAuthReport (cmd 82)
                // and require the client to append randomCode after AT^...\r\n.
                string randomCode = "HMOSRAND" + Interlocked.Increment(ref SecondaryRandomCodeChecks);
                WriteFrame(stream, ProtocolConsts.CmdConnectionAuthReport,
                    PbWriter.Concat(
                        PbWriter.Varint(1, ProtocolConsts.CmdConnectionAuthReport),
                        PbWriter.String(2, randomCode)),
                    ProtocolConsts.FlagEncrypted);
                mode = ReadAtLine(stream);
                string echoed = System.Text.Encoding.ASCII.GetString(ReadExact(stream, randomCode.Length));
                if (echoed != randomCode) return;
            }
            else
            {
                mode = ReadAtLine(stream);
            }
            WriteAll(stream, ProtocolConsts.AtOk.ToAsciiBytes());
            if (mode.StartsWith("AT^SETAPKPUSH"))
            {
                LastDesktopMode = mode;
                if (mode == "AT^SETAPKPUSH") Interlocked.Increment(ref DesktopInitializations);
                CommandLoop(stream);
            }
            else if (mode == ProtocolConsts.AtSetProto) CommandLoop(stream);
            else if (mode == ProtocolConsts.AtSetStream) StreamLoop(stream);
        }
        catch (Exception) { /* mirror mock: swallow and drop */ }
    }

    private static string ReadAtLine(NetworkStream stream)
    {
        var buf = new List<byte>();
        while (true)
        {
            int b = stream.ReadByte();
            if (b < 0) throw new IOException("eof in at line");
            if (b == '\n' && buf.Count > 0 && buf[^1] == '\r') break;
            buf.Add((byte)b);
        }
        buf.RemoveAt(buf.Count - 1); // \r
        return System.Text.Encoding.ASCII.GetString(buf.ToArray());
    }

    private static void WriteAll(NetworkStream s, byte[] data) => s.Write(data);

    // -- framing -------------------------------------------------------------
    private (int Type, int Seq, byte Flags, byte[] Body, byte[]? Iv, string? Auth)
        ReadFrame(NetworkStream s)
    {
        byte[] hdr = ReadExact(s, 13);
        int type = BinaryPrimitives.ReadInt32BigEndian(hdr);
        int seq = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(4));
        byte flags = hdr[8];
        int length = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(9));
        string? auth = null;
        byte[]? iv = null;
        if ((flags & ProtocolConsts.FlagAuth) != 0)
            auth = System.Text.Encoding.ASCII.GetString(ReadExact(s, 64));
        if ((flags & ProtocolConsts.FlagEncrypted) != 0)
            iv = ReadExact(s, 16);
        byte[] body = ReadExact(s, length);
        if ((flags & ProtocolConsts.FlagEncrypted) != 0 && AesKey.Length > 0)
            body = UseGcm ? AesUtil.DecryptGcm16(AesKey, iv!, body) : AesUtil.DecryptCbcPkcs7(AesKey, iv!, body);
        return (type, seq, flags, body, iv, auth);
    }

    private static byte[] ReadExact(NetworkStream s, int n)
    {
        var buf = new byte[n];
        int off = 0;
        while (off < n)
        {
            int r = s.Read(buf, off, n - off);
            if (r == 0) throw new IOException("eof");
            off += r;
        }
        return buf;
    }

    /// <summary>Agent send path (o0/i0.java h()): header length = PLAINTEXT
    /// size (faithful) or ciphertext size (faithful=false); seq always 0.</summary>
    private void WriteFrame(NetworkStream s, int type, byte[] body, byte flags)
    {
        byte[] header;
        if ((flags & ProtocolConsts.FlagEncrypted) != 0 && AesKey.Length > 0)
        {
            byte[] iv = RandomNumberGenerator.GetBytes(16);
            byte[] ct = UseGcm ? AesUtil.EncryptGcm16(AesKey, iv, body) : AesUtil.EncryptCbcPkcs7(AesKey, iv, body);
            int declared = UseGcm || !FaithfulLengths ? ct.Length : body.Length;
            header = Header(type, 0, flags, declared);
            WriteAll(s, PbWriter.Concat(header, iv, ct));
        }
        else
        {
            WriteAll(s, PbWriter.Concat(Header(type, 0, flags, body.Length), body));
        }
    }

    private static byte[] Header(int type, int seq, byte flags, int length)
    {
        var hdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(hdr, type);
        BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(4), seq);
        hdr[8] = flags;
        BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(9), length);
        return hdr;
    }

    // -- auth ----------------------------------------------------------------
    private bool CheckMac(int type, int seq, byte flags, byte[] body, byte[]? iv, string? auth)
    {
        string expect = AesUtil.MacHex(Token1, type, seq, flags, body, iv);
        if (auth == null || !string.Equals(expect, auth, StringComparison.OrdinalIgnoreCase))
            return false;
        lock (_seqSeen)
        {
            if (_seqSeen.Contains(seq)) return false;
            _seqSeen.Add(seq);
        }
        return true;
    }

    private void CommandLoop(NetworkStream s)
    {
        while (true)
        {
            var (type, seq, flags, body, iv, auth) = ReadFrame(s);
            if (CloseOnCommand == type) return;
            if (type is not (ProtocolConsts.CmdPasswordVerify or ProtocolConsts.CmdShowUi
                or ProtocolConsts.CmdKeyExchange or ProtocolConsts.CmdAuthExchange)
                && (Token1.Length == 0 || !CheckMac(type, seq, flags, body, iv, auth)))
                return;
            switch (type)
            {
                case 551:
                    WriteFrame(s, 552, PbWriter.Concat(FileListing, PbWriter.Varint(3, (ulong)FileListStatus)), ProtocolConsts.FlagEncrypted);
                    break;
                case 553:
                    FileMutationRequests++;
                    WriteFrame(s, 554, PbWriter.Varint(2, (ulong)CreateFolderStatus), ProtocolConsts.FlagEncrypted);
                    break;
                case 557:
                    FileMutationRequests++;
                    WriteFrame(s, 558, RenameFileStatus == 1 ? [] : PbWriter.Varint(2, (ulong)RenameFileStatus), ProtocolConsts.FlagEncrypted);
                    break;
                case 46:
                    FileMutationRequests++;
                    WriteFrame(s, 47, DeleteFileStatus == 1 ? [] : PbWriter.Varint(2, (ulong)DeleteFileStatus), ProtocolConsts.FlagEncrypted);
                    break;
                case 578:
                    HashRequests++;
                    WriteFrame(s, 579, PbWriter.Concat(PbWriter.Varint(1, 579),
                        PbWriter.String(2, HashReplyOverride ?? Convert.ToHexString(SHA256.HashData(PullData ?? ReceivedPush))),
                        PbWriter.String(3, HashEchoOverride ?? System.Text.Encoding.UTF8.GetString(PbReader.GetBytes(body, 3) ?? []))), ProtocolConsts.FlagEncrypted);
                    break;
                case 57:
                    PropertyRequest = body;
                    byte[] propertyResponse = PropertyReply;
                    if (PropertyValues != null)
                    {
                        var names = new List<string>();
                        var reader = new PbReader(body);
                        while (reader.Next())
                        {
                            if (reader.FieldNumber == 2) names.Add(reader.ReadString());
                            else reader.Skip();
                        }
                        propertyResponse = PbWriter.Concat(names.Select(n => PbWriter.String(2, PropertyValues.GetValueOrDefault(n, "")))
                            .Concat(names.Select(n => PbWriter.String(3, n))).ToArray());
                    }
                    WriteFrame(s, 58, propertyResponse, ProtocolConsts.FlagEncrypted);
                    break;
                case 59:
                    WriteFrame(s, 60, PbWriter.String(2, ProductName), ProtocolConsts.FlagEncrypted);
                    break;
                case ProtocolConsts.CmdPasswordVerify:
                    Password(body, s);
                    break;
                case ProtocolConsts.CmdKeyExchange:
                    if (KeyExchange(body, s)) { /* connected */ }
                    break;
                case ProtocolConsts.CmdAuthExchange:
                    AuthExchange(body, s);
                    break;
                case ProtocolConsts.CmdHmosRollback:
                    HmosRollbackRequests++;
                    WriteFrame(s, ProtocolConsts.CmdHmosRollbackReport,
                        PbWriter.Concat(
                            PbWriter.Varint(1, ProtocolConsts.CmdHmosRollbackReport),
                            PbWriter.Varint(2, (ulong)HmosRollbackCode),
                            PbWriter.String(3, HmosRollbackMessage)),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case ProtocolConsts.CmdHeartbeat:
                    WriteFrame(s, ProtocolConsts.CmdHeartbeatAck,
                        PbWriter.Varint(1, ProtocolConsts.CmdHeartbeatAck),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case ProtocolConsts.CmdStorageInfo:   // k.java: 205 -> s4 (201)
                    WriteFrame(s, ProtocolConsts.CmdDeviceInfoAck,
                        DeviceInfoReply ?? PbWriter.Concat(
                            PbWriter.String(2, "MOCK-TEST"),
                            PbWriter.String(3, "Huawei"),
                            PbWriter.String(8, "MOCK 1.0")),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case ProtocolConsts.CmdOtaInstall:
                    OtaInstallRequests++;
                    OtaInstallRollbackRequested = PbReader.GetVarint(body, 5) != 0;
                    WriteFrame(s, ProtocolConsts.CmdOtaInstallAck,
                        OtaStatus == 1 ? Array.Empty<byte>() : PbWriter.Varint(2, (ulong)OtaStatus),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 157:   // contact dump: ack then pushed l2 batches (d.java)
                    if (!ContactsBeforeAck) WriteFrame(s, ProtocolConsts.CmdGenericAck,
                        PbWriter.Varint(1, ProtocolConsts.CmdGenericAck),
                        ProtocolConsts.FlagEncrypted);
                    byte[] b1 = PbWriter.Concat(
                        PbWriter.Bytes(2, ContactMessage(1, "Ada", "Lovelace", "+15550001")),
                        PbWriter.Varint(3, 1));
                    WriteFrame(s, 158, b1, ProtocolConsts.FlagEncrypted);
                    byte[] b2 = PbWriter.Concat(
                        PbWriter.Bytes(2, ContactMessage(2, "Alan", "Turing", "+15550002")),
                        PbWriter.Varint(3, 0));
                    if (ContactsNeedSecondPoll) { _pendingContacts = b2; WriteFrame(s, 203, [], ProtocolConsts.FlagEncrypted); }
                    else WriteFrame(s, 158, b2, ProtocolConsts.FlagEncrypted);
                    if (ContactsBeforeAck) WriteFrame(s, 239, [], ProtocolConsts.FlagEncrypted);
                    break;
                case 153:   // delete contacts -> q(5) type 238: field2 = status
                    WriteFrame(s, 238, PbWriter.Varint(2, 1),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 165:   // contact groups -> g0(3) type 166
                    WriteFrame(s, 166,
                        PbWriter.Bytes(2, PbWriter.Concat(
                            PbWriter.Varint(2, 7),
                            PbWriter.String(3, "Family"),
                            PbWriter.String(4, "Phone"),
                            PbWriter.String(5, "com.android.huawei.phone"))),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 422:   // SMS list -> k(1) type 423
                    WriteFrame(s, 423,
                        PbWriter.Concat(
                            PbWriter.Varint(2, 1),
                            PbWriter.Bytes(3, SmsMessage(1, "+8613800000000", "hello")),
                            PbWriter.Bytes(3, SmsMessage(2, "+8613900000000", "world"))),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 38:    // app list -> g0(2) type 39
                    WriteFrame(s, 39,
                        PbWriter.Concat(
                            PbWriter.Bytes(2, AppMessage("Demo App", "com.example.demo", "1.2.3", "1048576")),
                            PbWriter.Bytes(2, AppMessage("Other", "com.example.other", "0.9", "2048"))),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 36:    // app icon -> g0(4) type 37
                    WriteFrame(s, 37,
                        PbWriter.Bytes(2, new byte[] { 0x89, 0x50, 0x4E, 0x47 }),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 202:   // ApkMessagePusher attach (legacy) or HMOS 5+ heartbeat (202 -> 203)
                    if (UseGcm)
                    {
                        WriteFrame(s, ProtocolConsts.CmdHmosHeartbeatAck,
                            PbWriter.Varint(1, ProtocolConsts.CmdHmosHeartbeatAck),
                            ProtocolConsts.FlagEncrypted);
                        break;
                    }
                    if (_pendingContacts != null)
                    {
                        WriteFrame(s, 158, _pendingContacts, ProtocolConsts.FlagEncrypted);
                        _pendingContacts = null;
                    }
                    Interlocked.Increment(ref PushPolls);
                    if (_backupPending)
                    {
                        _backupPending = false;
                        WriteFrame(s, 207, PbWriter.Bytes(2, BackupModules), ProtocolConsts.FlagEncrypted);
                    }
                    if (ClosePushReportBatches) WriteFrame(s, 203, [], ProtocolConsts.FlagEncrypted);
                    break;
                case 281:
                case 237:
                    WriteFrame(s, 239, [], ProtocolConsts.FlagEncrypted);
                    break;
                case 215:
                    BackupCleanupRequests++;
                    WriteFrame(s, 239, [], ProtocolConsts.FlagEncrypted);
                    break;
                case 208:
                    BackupRequests++;
                    WriteFrame(s, 239, [], ProtocolConsts.FlagEncrypted);
                    if (FailBackupOperation) { WriteFrame(s, 256, PbWriter.Varint(2, 5), ProtocolConsts.FlagEncrypted); break; }
                    if (!IncompleteBackup) WriteFrame(s, 213, PbWriter.Concat(PbWriter.String(3, "clock"), PbWriter.Varint(6, 2), PbWriter.String(8, "clock.db")), ProtocolConsts.FlagEncrypted);
                    WriteFrame(s, 214, PbWriter.Concat(PbWriter.Varint(2, 2), PbWriter.String(4, "info.xml"), PbWriter.String(4, "clock.db")), ProtocolConsts.FlagEncrypted);
                    break;
                case 228:
                    RestoreRequests++;
                    WriteFrame(s, 239, [], ProtocolConsts.FlagEncrypted);
                    WriteFrame(s, 213, PbWriter.Concat(PbWriter.String(3, "clock"), PbWriter.Varint(6, 2), PbWriter.Varint(7, 2)), ProtocolConsts.FlagEncrypted);
                    if (PbReader.GetVarint(body, 5) == 0) WriteFrame(s, 214, PbWriter.Concat(PbWriter.Varint(2, 2), PbWriter.Varint(3, 2)), ProtocolConsts.FlagEncrypted);
                    break;
                case 279:
                    WriteFrame(s, 280, PbWriter.Varint(2, (ulong)BackupCompatibilityStatus), ProtocolConsts.FlagEncrypted);
                    break;
                case 244:
                    WriteFrame(s, 239, [], ProtocolConsts.FlagEncrypted);
                    break;
                case 257:
                    WriteFrame(s, 258, PbWriter.Varint(2, 1), ProtocolConsts.FlagEncrypted);
                    break;
                case 206:
                    if (!BackupResultBeforeAck) WriteFrame(s, 239, [], ProtocolConsts.FlagEncrypted);
                    if (BackupError) WriteFrame(s, 256, PbWriter.Varint(2, 5), ProtocolConsts.FlagEncrypted);
                    else if (BackupNeedsSecondPoll)
                    {
                        _backupPending = true;
                        WriteFrame(s, 203, [], ProtocolConsts.FlagEncrypted);
                    }
                    else WriteFrame(s, 207, PbWriter.Bytes(2, BackupModules), ProtocolConsts.FlagEncrypted);
                    if (BackupResultBeforeAck) WriteFrame(s, 239, [], ProtocolConsts.FlagEncrypted);
                    break;
                case 353:   // media list -> z(3) type 352
                    WriteFrame(s, 352,
                        PbWriter.Concat(
                            PbWriter.Varint(2, (ulong)PbReader.GetVarint(body, 2, 1)),
                            PbWriter.Bytes(3, MediaMessage(11, "/storage/emulated/0/DCIM/a.jpg", "image/jpeg", "a.jpg")),
                            PbWriter.Bytes(3, MediaMessage(12, "/storage/emulated/0/DCIM/b.jpg", "image/jpeg", "b.jpg")),
                            PbWriter.Bytes(4, PbWriter.Concat(
                                PbWriter.Varint(1, 351),
                                PbWriter.Varint(2, 11),
                                PbWriter.String(3, "/storage/emulated/0/Pictures/.thumbnails/11.jpg")))),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 358:   // media delete -> x3 type 359
                    WriteFrame(s, 359,
                        PbWriter.Concat(
                            PbWriter.Varint(2, (ulong)PbReader.GetVarint(body, 2, 1)),
                            PbWriter.Varint(3, 1),
                            PbWriter.Varint(4, 1)),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 360:   // wallpaper -> h(1) type 361: f3 = status 1
                    WriteFrame(s, 361,
                        PbWriter.Concat(PbWriter.Varint(2, (ulong)PbReader.GetVarint(body, 2)), PbWriter.Varint(3, 1)),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 50:    // screenshot -> t1(2) type 51
                    WriteFrame(s, 51,
                        PbWriter.Concat(
                            PbWriter.Bytes(2, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0xFF, 0xD9 }),
                            PbWriter.Varint(3, 1)),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 151:   // add contact -> h(0) type 152: f2 = new id, f3 = 1
                    WriteFrame(s, 152,
                        PbWriter.Concat(PbWriter.Varint(2, 4242), PbWriter.Varint(3, 1)),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 155:   // modify contact -> q(9) type 156: f2 = 1
                    WriteFrame(s, 156, PbWriter.Varint(2, 1), ProtocolConsts.FlagEncrypted);
                    break;
                case 159:   // add group -> k(0) type 160: f2 = 1, f3 = g3 with new id
                    WriteFrame(s, 160,
                        PbWriter.Concat(
                            PbWriter.Varint(2, 1),
                            PbWriter.Bytes(3, PbWriter.Concat(
                                PbWriter.Varint(1, 177),
                                PbWriter.Varint(2, 99),
                                PbWriter.String(3, "MockGroup")))),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 34:    // install -> ack d4, then async type-35 result push
                    WriteFrame(s, ProtocolConsts.CmdGenericAck,
                        PbWriter.Varint(1, ProtocolConsts.CmdGenericAck),
                        ProtocolConsts.FlagEncrypted);
                    WriteFrame(s, 35,
                        PbWriter.Concat(
                            PbWriter.String(2, Pim.Str(body, 3)),
                            PbWriter.Varint(3, 1)),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 32:    // uninstall -> ack d4, then async type-33 result push
                    WriteFrame(s, ProtocolConsts.CmdGenericAck,
                        PbWriter.Varint(1, ProtocolConsts.CmdGenericAck),
                        ProtocolConsts.FlagEncrypted);
                    WriteFrame(s, 33,
                        PbWriter.Concat(
                            PbWriter.Varint(2, 1),
                            PbWriter.String(3, Pim.Str(body, 2)),
                            PbWriter.Varint(4, 1)),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 355:   // module ROM dir (o0.l.w) -> q4 type 356: f5=path f6=status
                    WriteFrame(s, 356,
                        PbWriter.Concat(
                            PbWriter.Varint(2, (ulong)PbReader.GetVarint(body, 2, 1)),
                            PbWriter.String(5, PbReader.GetVarint(body, 2) == 4 ? NativeBackupArchive.RemoteRoot : "/data/update/HiSuiteOUC"),
                            DirectoryStatus == 1 ? Array.Empty<byte>() : PbWriter.Varint(6, (ulong)DirectoryStatus)),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 461:
                    WriteFrame(s, 462, PbWriter.String(2, Pim.Str(body, 2) switch
                    {
                        "POST_CUSTOM_TYPE" => PostCustomType,
                        "OEMINFO_FACTORY_PRODUCT_VERSION_TYPE" => FactoryProductVersion,
                        _ => ""
                    }), ProtocolConsts.FlagEncrypted);
                    break;
                case 453:   // getUpdateAuthInfo -> e3(0) type 454
                    ProtectedIdentityRequested = PbReader.GetVarint(body, 2) != 0;
                    WriteFrame(s, 454,
                        PbWriter.Concat(
                            PbWriter.Varint(2, 1),
                            PbWriter.String(3, "MOCK-DEVICE-ID"),
                            PbWriter.String(4, "MOCK-UPDATE-TOKEN")),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 618:   // RPMB nonce -> o2(1) type 619
                    WriteFrame(s, 619, PbWriter.String(2, "MOCK-NONCE"),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 465:   // original UDID; status0 omitted
                    WriteFrame(s, 466, PbWriter.Concat(
                        UdidStatus == 0 ? Array.Empty<byte>() : PbWriter.Varint(2, (ulong)UdidStatus),
                        PbWriter.String(3, "MOCK-UDID")), ProtocolConsts.FlagEncrypted);
                    break;
                case 469:   // PKI, distinct from native cmd620 cert
                    WriteFrame(s, 470, PbWriter.Concat(PbWriter.String(2, "0010MOCK-ATTESTATION"),
                        PbWriter.String(3, "000DMOCK-PKI-CERT")), ProtocolConsts.FlagEncrypted);
                    break;
                case 620:   // device cert -> f0(1) type 621
                    WriteFrame(s, 621,
                        PbWriter.Concat(
                            PbWriter.String(2, "MOCK-PUBK-HASH"),
                            PbWriter.String(3, "MOCK-DATA"),
                            PbWriter.String(4, "MOCK-CERT"),
                            PbWriter.String(5, "MOCK-SIG")),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 455:   // saveUpdateAuth -> q(13) type 456: f2 = 0 ok
                    SavedAuthEnvelope = Pim.Str(body, 2);
                    SavedAuthPath = Pim.Str(body, 4);
                    WriteFrame(s, 456, PbWriter.Varint(2, (ulong)SaveAuthStatus),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 622:   // saveUpdateFile -> q(12) type 623: f2 = 0 ok
                    WriteFrame(s, 623, PbWriter.Varint(2, 0),
                        ProtocolConsts.FlagEncrypted);
                    break;
                case 614:   // update params -> o2(3) type 615
                    WriteFrame(s, 615, PbWriter.String(2, UpdateParams4),
                        ProtocolConsts.FlagEncrypted);
                    break;
                default:
                    return;
            }
        }
    }

    private void Password(byte[] body, NetworkStream s)
    {
        string saltHex = PbReader.GetBytes(body, 2) is { } sb
            ? System.Text.Encoding.UTF8.GetString(sb) : "";
        string claimed = PbReader.GetBytes(body, 3) is { } cb
            ? System.Text.Encoding.UTF8.GetString(cb) : "";
        byte[] salt = saltHex.FromHex();
        byte[] pwHash = Rfc2898DeriveBytes.Pbkdf2(DeviceCode, salt, 300000,
            HashAlgorithmName.SHA1, 32);
        string expected;
        using (var hmac = new HMACSHA256(
            Convert.ToHexString(pwHash).ToLowerInvariant().ToAsciiBytes()))
            expected = Convert.ToHexString(
                hmac.ComputeHash("9987"u8.ToArray())).ToLowerInvariant();
        bool ok = string.Equals(expected, claimed, StringComparison.OrdinalIgnoreCase);
        WriteFrame(s, ProtocolConsts.CmdPasswordAck,
            PbWriter.Concat(
                PbWriter.Varint(1, ProtocolConsts.CmdPasswordAck),
                PbWriter.Varint(2, ok ? 1ul : 0ul)), 0);
    }

    private bool KeyExchange(byte[] body, NetworkStream s)
    {
        string msg = PbReader.GetBytes(body, 2) is { } mb
            ? System.Text.Encoding.UTF8.GetString(mb) : "";
        bool useSha256 = PbReader.GetVarint(body, 3) != 0;
        if (msg.StartsWith(ProtocolConsts.AuthRequset, StringComparison.Ordinal))
        {
            K = RandomNumberGenerator.GetBytes(16);
            Challenge = RandomNumberGenerator.GetBytes(16);
            byte[] blob = RsaOaepSha256Encrypt(
                CommBaseKey.UnsignedBE(ProtocolConsts.RsaModulusHex.FromHex()),
                ProtocolConsts.RsaExponent, PbWriter.Concat(K, Challenge));
            WriteFrame(s, ProtocolConsts.CmdKeyExchangeAck,
                PbWriter.Concat(
                    PbWriter.Varint(1, ProtocolConsts.CmdKeyExchangeAck),
                    PbWriter.String(2, ProtocolConsts.AuthRes + blob.ToHex())), 0);
            return false;
        }
        if (msg.StartsWith(ProtocolConsts.AuthPcIdent, StringComparison.Ordinal))
        {
            byte[] ct = msg[ProtocolConsts.AuthPcIdent.Length..(ProtocolConsts.AuthPcIdent.Length + 64)].FromHex();
            byte[] rxIv = msg[(ProtocolConsts.AuthPcIdent.Length + 64)..].FromHex();
            byte[] plain;
            try { plain = AesUtil.DecryptCbcPkcs7(K, rxIv, ct); }
            catch (CryptographicException) { plain = Array.Empty<byte>(); }
            if (!plain.SequenceEqual(Challenge))
            {
                WriteFrame(s, ProtocolConsts.CmdKeyExchangeAck,
                    PbWriter.Concat(
                        PbWriter.Varint(1, ProtocolConsts.CmdKeyExchangeAck),
                        PbWriter.String(2, ProtocolConsts.AuthAbort)), 0);
                return false;
            }
            Token1 = new HMACSHA256(K).ComputeHash(ProtocolConsts.DeriveOne);
            AesKey = new HMACSHA256(K).ComputeHash(ProtocolConsts.DeriveTwo);
            WriteFrame(s, ProtocolConsts.CmdKeyExchangeAck,
                PbWriter.Concat(
                    PbWriter.Varint(1, ProtocolConsts.CmdKeyExchangeAck),
                    PbWriter.String(2, ProtocolConsts.AuthConfirm)), 0);
            return true;
        }
        return false;
    }

    private void AuthExchange(byte[] body, NetworkStream s)
    {
        string peerPubB64 = PbReader.GetBytes(body, 2) is { } pb ? System.Text.Encoding.UTF8.GetString(pb) : "";
        string peerMacHex = PbReader.GetBytes(body, 3) is { } pm ? System.Text.Encoding.UTF8.GetString(pm) : "";
        string saltHex = PbReader.GetBytes(body, 4) is { } sb ? System.Text.Encoding.UTF8.GetString(sb) : "";
        byte[] salt = saltHex.FromHex();
        byte[] pwHash = Rfc2898DeriveBytes.Pbkdf2(DeviceCode, salt, 300000, HashAlgorithmName.SHA256, 32);
        string pwHexLower = Convert.ToHexString(pwHash).ToLowerInvariant();
        string authKeyHex;
        using (var hmac = new HMACSHA256(pwHexLower.ToAsciiBytes()))
            authKeyHex = Convert.ToHexString(hmac.ComputeHash(
                ProtocolConsts.DevicePort.ToString().ToAsciiBytes())).ToLowerInvariant();
        string expectedMac;
        using (var hmac = new HMACSHA256(authKeyHex.ToAsciiBytes()))
            expectedMac = Convert.ToHexString(hmac.ComputeHash(peerPubB64.ToAsciiBytes())).ToLowerInvariant();
        if (!string.Equals(expectedMac, peerMacHex, StringComparison.OrdinalIgnoreCase))
        {
            WriteFrame(s, ProtocolConsts.CmdAuthExchangeAck,
                PbWriter.Concat(
                    PbWriter.Varint(1, ProtocolConsts.CmdAuthExchangeAck),
                    PbWriter.Varint(2, 0)), 0);
            return;
        }

        var curve = ECCurve.CreateFromOid(AesUtil.BrainpoolP256r1Oid);
        using var ecdh = ECDiffieHellman.Create(curve);
        var pubParams = ecdh.ExportParameters(includePrivateParameters: false);
        string devicePubB64 = Convert.ToBase64String(AesUtil.CompressBrainpoolP256r1(pubParams.Q));
        string deviceMacHex;
        using (var hmac = new HMACSHA256(authKeyHex.ToAsciiBytes()))
            deviceMacHex = Convert.ToHexString(hmac.ComputeHash(devicePubB64.ToAsciiBytes())).ToLowerInvariant();
        if (CorruptAuthExchangeMac)
            deviceMacHex = "00" + deviceMacHex[2..];

        var (peerX, peerY) = AesUtil.DecompressBrainpoolP256r1(Convert.FromBase64String(peerPubB64));
        using var peerKey = ECDiffieHellman.Create(new ECParameters
        {
            Curve = curve,
            Q = new ECPoint { X = peerX, Y = peerY }
        });
        byte[] shared = ecdh.DeriveRawSecretAgreement(peerKey.PublicKey);
        using (var h1 = new HMACSHA256(shared))
            Token1 = h1.ComputeHash(ProtocolConsts.DeriveOne);
        using (var h2 = new HMACSHA256(shared))
            AesKey = h2.ComputeHash(ProtocolConsts.DeriveTwo);
        UseGcm = true;

        WriteFrame(s, ProtocolConsts.CmdAuthExchangeAck,
            PbWriter.Concat(
                PbWriter.Varint(1, ProtocolConsts.CmdAuthExchangeAck),
                PbWriter.Varint(2, 1),
                PbWriter.String(3, devicePubB64),
                PbWriter.String(4, deviceMacHex)), 0);
    }

    // -- stream --------------------------------------------------------------
    private void StreamLoop(NetworkStream s)
    {
        while (true)
        {
            var (type, seq, flags, body, iv, auth) = ReadFrame(s);
            if (CloseOnCommand == type) return;
            if (type != ProtocolConsts.CmdStreamRequest) return;
            // Real agent: type 17 is NOT in the {21,71,73} bypass list.
            if (AesKey.Length > 0 && !CheckMac(type, seq, flags, body, iv, auth))
                return;
            int task = (int)PbReader.GetVarint(body, 2);
            string path = PbReader.GetBytes(body, task == 2 ? 4 : 3) is { } pb
                ? System.Text.Encoding.UTF8.GetString(pb) : "";
            long total = PbReader.GetVarint(body, 8);
            if (task == 2)
            {
                WriteFrame(s, ProtocolConsts.CmdStreamRequestAck,
                    PbWriter.Concat(
                        PbWriter.Varint(1, ProtocolConsts.CmdStreamRequestAck),
                        PbWriter.Varint(2, (ulong)task),
                        PbWriter.String(3, path)),
                    ProtocolConsts.FlagEncrypted);
                var buf = new List<byte>();
                byte[] chunk = new byte[65536];
                while (buf.Count < total)
                {
                    int n = s.Read(chunk, 0, (int)Math.Min(chunk.Length, total - buf.Count));
                    if (n == 0) throw new IOException("eof in push");
                    buf.AddRange(chunk[..n]);
                }
                ReceivedPush = buf.ToArray();
                PushPath = path;
                WriteFrame(s, ProtocolConsts.CmdGenericAck,
                    PbWriter.Varint(1, ProtocolConsts.CmdGenericAck),
                    ProtocolConsts.FlagEncrypted);
                return;
            }
            else if (task == 1)
            {
                PullRequests++;
                byte[] data = PullData ?? (ReceivedPush.Length > 0 ? ReceivedPush : RandomNumberGenerator.GetBytes(4096));
                WriteFrame(s, ProtocolConsts.CmdStreamRequestAck,
                    PbWriter.Concat(
                        PbWriter.Varint(1, ProtocolConsts.CmdStreamRequestAck),
                        PbWriter.Varint(2, (ulong)task),
                        PbWriter.String(3, path),
                        data.Length == 0 ? Array.Empty<byte>() : PbWriter.Varint(8, (ulong)data.Length)),
                    ProtocolConsts.FlagEncrypted);
                WriteAll(s, TruncatePullAfter is { } limit ? data[..Math.Min(limit, data.Length)] : data);
                return;
            }
        }
    }

    // -- message builders (decompile field numbers) ----------------------------
    /// <summary>i0.n5 (type 400): 2=_id 4=date 5=address 7=body 8=type 9=read.</summary>
    private static byte[] SmsMessage(long id, string address, string body) =>
        PbWriter.Concat(
            PbWriter.Varint(1, 400),
            PbWriter.Varint(2, (ulong)id),
            PbWriter.Varint(4, 1700000000000UL + (ulong)id),
            PbWriter.String(5, address),
            PbWriter.String(7, body),
            PbWriter.Varint(8, 1),
            PbWriter.Varint(9, 1));

    /// <summary>i0.d1 (type 170): 2=id 5=name(y5: 2=given 3=family)
    /// 6=phone(a6: 4=number) 7=email.</summary>
    private static byte[] ContactMessage(long id, string given, string family, string phone) =>
        PbWriter.Concat(
            PbWriter.Varint(1, 170),
            PbWriter.Varint(2, (ulong)id),
            PbWriter.Bytes(5, PbWriter.Concat(
                PbWriter.Varint(1, 171),
                PbWriter.String(2, given),
                PbWriter.String(3, family))),
            PbWriter.Bytes(6, PbWriter.Concat(
                PbWriter.Varint(1, 172),
                PbWriter.String(4, phone))),
            PbWriter.Bytes(7, PbWriter.Concat(
                PbWriter.Varint(1, 173),
                PbWriter.String(4, $"{given.ToLower()}@example.com"))));

    /// <summary>i0.d (type 41): 3=sourceDir 4=label 5=package 6=version 8=size.</summary>
    private static byte[] AppMessage(string label, string pkg, string version, string size) =>
        PbWriter.Concat(
            PbWriter.Varint(1, 41),
            PbWriter.String(3, $"/data/app/{pkg}/base.apk"),
            PbWriter.String(4, label),
            PbWriter.String(5, pkg),
            PbWriter.String(6, version),
            PbWriter.String(8, size),
            PbWriter.String(9, "2024-01-01"));

    /// <summary>i0.y3 (type 350): 2=id 3=path 4=size 5=mime 6=title.</summary>
    private static byte[] MediaMessage(long id, string path, string mime, string title) =>
        PbWriter.Concat(
            PbWriter.Varint(1, 350),
            PbWriter.Varint(2, (ulong)id),
            PbWriter.String(3, path),
            PbWriter.Varint(4, 123456),
            PbWriter.String(5, mime),
            PbWriter.String(6, title),
            PbWriter.Varint(7, 1700000000),
            PbWriter.Varint(11, 1920),
            PbWriter.Varint(12, 1080));

    // -- crypto helpers (mock as device) --------------------------------------
    /// <summary>Raw RSA + PKCS#1-OAEP-MGF1-SHA256 (mirror of mockdev.rsa_pub_encrypt).</summary>
    public static byte[] RsaOaepSha256Encrypt(BigInteger n, long e, byte[] data)
    {
        const int k = 256, hashLen = 32;
        byte[] seed = RandomNumberGenerator.GetBytes(hashLen);
        byte[] lhash = SHA256.HashData(Array.Empty<byte>());
        var db = new byte[k - hashLen - 1];
        Array.Copy(lhash, db, hashLen);
        int zeros = k - data.Length - 2 * hashLen - 2;
        db[hashLen + zeros] = 0x01;
        Array.Copy(data, 0, db, hashLen + zeros + 1, data.Length);
        var mgfDb = CommBaseKey.Mgf1(seed, k - hashLen - 1);
        var maskedDb = Xor(db, mgfDb);
        var maskedSeed = Xor(seed, CommBaseKey.Mgf1(maskedDb, hashLen));
        var em = new byte[k];
        em[0] = 0x00;
        Array.Copy(maskedSeed, 0, em, 1, hashLen);
        Array.Copy(maskedDb, 0, em, 1 + hashLen, maskedDb.Length);
        byte[] ct = BigInteger.ModPow(CommBaseKey.UnsignedBE(em), new BigInteger(e), n)
            .ToByteArray(isBigEndian: true, isUnsigned: true);
        if (ct.Length < k)   // Java Cipher.doFinal always returns 256 bytes
        {
            var padded = new byte[k];
            Array.Copy(ct, 0, padded, k - ct.Length, ct.Length);
            ct = padded;
        }
        return ct;
    }

    private static byte[] Xor(byte[] a, byte[] b)
    {
        var outp = new byte[a.Length];
        for (int i = 0; i < a.Length; i++) outp[i] = (byte)(a[i] ^ b[i]);
        return outp;
    }

    public void Dispose() { _cts.Cancel(); _listener.Stop(); }
}
