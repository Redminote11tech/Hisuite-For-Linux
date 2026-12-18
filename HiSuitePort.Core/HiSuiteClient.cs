namespace HiSuitePort.Core;

/// <summary>High-level device commands: device info, file push/pull over the
/// AT^SETSTREAM channel, OTA install. Port of huite.commands.HiSuiteClient.</summary>
public sealed class HiSuiteClient
{
    private readonly Transport _t;
    private NativeBackup? _backup;
    public NativeBackup Backup => _backup ??= new(this);
    public Session? Session { get; private set; }

    public string? DeviceSerial { get; }

    public HiSuiteClient(Transport t, string? deviceSerial = null) { _t = t; DeviceSerial = deviceSerial; }

    public void Connect(string code, bool oaepSha256 = true)
    {
        Session = new Session(_t);
        Session.UnsolicitedFrame += frame => _backup?.OnFrame(frame);
        Session.ConnectSession(code, oaepSha256);
    }

    private string ReceiveConnectionAuthRandom(Transport transport)
    {
        var tmp = new Session(transport, Session!._seq) { Token1 = Session!.Token1, AesKey = Session!.AesKey, UseGcm = Session!.UseGcm };
        var frame = tmp.RecvFrame();
        if (frame.Type != ProtocolConsts.CmdConnectionAuthReport)
            throw new ProtocolException($"expected ConnectionAuthReport ({ProtocolConsts.CmdConnectionAuthReport}), got {frame.Type}");
        string randomCode = PbReader.GetBytes(frame.Body, 2) is { } b ? System.Text.Encoding.UTF8.GetString(b) : "";
        if (string.IsNullOrEmpty(randomCode))
            throw new ProtocolException("ConnectionAuthReport (82) missing randomCode");
        PortLog.Info("received ConnectionAuthReport (82) randomCode");
        return randomCode;
    }

    private void HandshakeSecondaryChannel(Transport transport, string atCmd)
    {
        if (_t.IsHdc)
        {
            string randomCode = ReceiveConnectionAuthRandom(transport);
            transport.AtCommandRaw(atCmd + "\r\n" + randomCode);
        }
        else
        {
            transport.AtCommand(atCmd);
        }
    }

    /// <summary>The stock agent marks SETAPKPUSH's parser as its desktop heartbeat channel.</summary>
    public Session AttachDesktopState(Transport transport, bool retry = false)
    {
        if (Session == null) throw new InvalidOperationException("Authenticate before attaching desktop state.");
        // ProcessCommand distinguishes a retry from the exact initial command:
        // repeating initial SETAPKPUSH tears down/reinitializes agent modules.
        HandshakeSecondaryChannel(transport, retry ? "AT^SETAPKPUSHRETRY" : "AT^SETAPKPUSH");
        var desktop = new Session(transport, Session._seq) { Token1 = Session.Token1, AesKey = Session.AesKey, UseGcm = Session.UseGcm };
        desktop.UnsolicitedFrame += frame => _backup?.OnFrame(frame);
        // ProcessCommand writes OK before resetting/initializing modules.
        // Its parser can answer a framed heartbeat only after that work ends.
        desktop.Heartbeat();
        return desktop;
    }

    public sealed record HmosRollbackResult(int ReplyType, long Code, string Message, byte[] RawBody);

    /// <summary>Trigger HarmonyOS NEXT / HMOS 5+ rollback via HMOSRollbackRequest (cmd 634 -> 635).</summary>
    public HmosRollbackResult RequestHmosRollback()
    {
        if (Session == null) throw new InvalidOperationException("Authenticate before requesting HMOS rollback.");
        var reply = Session.Request(ProtocolConsts.CmdHmosRollback, PbWriter.Varint(1, ProtocolConsts.CmdHmosRollback));
        if (reply.Type == ProtocolConsts.CmdHmosRollbackReport)
        {
            long code = PbReader.GetVarint(reply.Body, 2);
            string message = PbReader.GetBytes(reply.Body, 3) is { } msgBytes
                ? System.Text.Encoding.UTF8.GetString(msgBytes) : "";
            return new HmosRollbackResult(reply.Type, code, message, reply.Body);
        }
        return new HmosRollbackResult(reply.Type, 0, "", reply.Body);
    }

    // -- info --------------------------------------------------------------
    /// <summary>cmd 205 -> s4 snapshot (reply type 201). Returns field-number
    /// to string/int map of the first value per field.</summary>
    public Dictionary<int, object> DeviceInfo()
    {
        var reply = Session!.Request(ProtocolConsts.CmdStorageInfo,
            PbWriter.Varint(1, ProtocolConsts.CmdStorageInfo),
            expect: ProtocolConsts.CmdDeviceInfoAck);
        var outp = new Dictionary<int, object>();
        var r = new PbReader(reply.Body);
        while (r.Next())
        {
            if (r.WireType == 2)
                outp[r.FieldNumber] = r.ReadString();
            else if (r.WireType == 0)
                outp[r.FieldNumber] = r.ReadInt64();
            else r.Skip();
        }
        return outp;
    }

    // -- stream channel ------------------------------------------------------
    /// <summary>Stream session sharing the main session's keys, MAC state and
    /// seq counter (agent replay window is global; type 17 needs the HMAC).</summary>
    private (Session S, Transport T) OpenStream(string? capturePath = null)
    {
        var t2 = Transport.Connect(_t.Host, _t.Port, capturePath, isHdc: _t.IsHdc);
        try { HandshakeSecondaryChannel(t2, ProtocolConsts.AtSetStream); }
        catch { t2.Dispose(); throw; }
        var st = new Session(t2, Session!._seq);
        st.Token1 = Session!.Token1;
        st.AesKey = Session!.AesKey;
        st.UseGcm = Session!.UseGcm;
        return (st, t2);
    }

    /// <summary>Stream-push a local file to the device (stream task 2). Reads
    /// from the file in chunks — safe for multi-GB firmware packages.</summary>
    public void PushFile(string localPath, string remote,
        Action<long, long>? progress = null, bool encrypt = false,
        string? capturePath = null)
    {
        var (st, t2) = OpenStream(capturePath);
        using (t2)
        {
            using var input = File.OpenRead(localPath);
            long size = input.Length;
        byte[] iv = encrypt ? System.Security.Cryptography.RandomNumberGenerator.GetBytes(16) : Array.Empty<byte>();
        int block = encrypt ? ProtocolConsts.StreamBlock : 0;
        var req = PbWriter.Concat(
            PbWriter.Varint(1, ProtocolConsts.CmdStreamRequest),
            PbWriter.Varint(2, 2),                       // task 2 = push
            PbWriter.String(4, remote),                  // push target (w5 f2300e)
            PbWriter.Varint(8, (ulong)size));            // total (f2303h)
        if (encrypt)
        {
            req = PbWriter.Concat(req,
                PbWriter.Varint(7, 1),                   // encrypt flag (f2302g)
                PbWriter.Varint(9, (ulong)block),        // block size (f2304i)
                PbWriter.Bytes(10, iv));                 // IV (f2305j)
        }
        st.SendFrame(ProtocolConsts.CmdStreamRequest, req,
            encrypt: false, auth: true);
        var resp = st.RecvFrame();
        long status = PbReader.GetVarint(resp.Body, 6, fallback: 1);
        if (status != 1)
            throw new ProtocolException(
                $"stream request rejected (status={status}); path may violate " +
                "agent allow-list (l.h canonical check)");
        long sent = 0;
        if (encrypt)
        {
            var cfb = new AesUtil.Cfb128(Session!.AesKey, iv);
            var buf = new byte[ProtocolConsts.StreamBlock];
            int n;
            while ((n = input.Read(buf, 0, buf.Length)) > 0)
            {
                t2.Stream.Write(cfb.Encrypt(buf.AsSpan(0, n).ToArray()));
                sent += n;
                progress?.Invoke(sent, size);
            }
        }
        else
        {
            const int chunkSize = 1 << 16;
            var buf = new byte[chunkSize];
            int n;
            while ((n = input.Read(buf, 0, buf.Length)) > 0)
            {
                t2.Stream.Write(buf, 0, n);
                sent += n;
                progress?.Invoke(sent, size);
            }
        }
        // completion ack (d4/type 239) arrives on the stream connection
        var ack = st.RecvFrame();
        if (ack.Type != ProtocolConsts.CmdGenericAck)
            throw new ProtocolException($"expected push ack 239, got {ack.Type}");
        }
    }

    /// <summary>Pull a file from the device (stream task 1, w5 field 3).
    /// The agent replies 18 with the file length in field 8, then streams the
    /// raw bytes; there is no trailing ack for pulls (o0/f0.java).</summary>
    public void PullFile(string remote, string localPath,
        Action<long, long>? progress = null, string? capturePath = null)
    {
        string destination = Path.GetFullPath(localPath);
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!,
            $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.part");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                PullToStream(remote, output, progress, capturePath);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>Read the complete device file into a caller-owned sink without retaining a local copy.</summary>
    public long PullToStream(string remote, Stream output,
        Action<long, long>? progress = null, string? capturePath = null)
    {
        if (!output.CanWrite) throw new ArgumentException("Destination must be writable.", nameof(output));
        var (st, t2) = OpenStream(capturePath);
        using (t2)
        {
            var req = PbWriter.Concat(PbWriter.Varint(1, ProtocolConsts.CmdStreamRequest),
                PbWriter.Varint(2, 1), PbWriter.String(3, remote));
            st.SendFrame(ProtocolConsts.CmdStreamRequest, req, encrypt: false, auth: true);
            var resp = st.RecvFrame();
            if (resp.Type != ProtocolConsts.CmdStreamRequestAck)
                throw new ProtocolException($"Expected stream reply 18, got {resp.Type}");
            long status = PbReader.GetVarint(resp.Body, 6, fallback: 1);
            if (status != 1) throw new ProtocolException($"Stream request rejected (status={status}).");
            long total = PbReader.GetVarint(resp.Body, 8);
            if (total < 0) throw new ProtocolException("Stream reply has no valid file length.");
            byte[] buffered = st.TakeBuffered();
            if (buffered.Length > total) throw new ProtocolException("Stream sent more data than declared.");
            output.Write(buffered);
            long received = buffered.Length;
            progress?.Invoke(received, total);
            var buffer = new byte[65536];
            while (received < total)
            {
                int n = t2.Stream.Read(buffer, 0, (int)Math.Min(buffer.Length, total - received));
                if (n == 0) throw new ProtocolException("EOF during pull");
                output.Write(buffer, 0, n);
                received += n;
                progress?.Invoke(received, total);
            }
            return received;
        }
    }

    // -- OTA -----------------------------------------------------------------
    /// <summary>cmd 355 (o0.l.w): ask the agent for one of its managed
    /// directories — type 5 = &lt;updatedir&gt;/HiSuiteOUC (OTA packages, the
    /// agent creates and chmods it), type 2 = &lt;external storage&gt;/dload
    /// (UPDATE.APP for local update). packageSize feeds the agent's free-space
    /// check (field 5 + 10 MB margin). Returns (status, path); status 2 = fail
    /// (e.g. error 5 = insufficient storage).</summary>
    public (long Status, string Path) ModuleRomDir(int type, long packageSize = 0)
    {
        var reply = Session!.Request(ProtocolConsts.CmdModuleRomDir,
            PbWriter.Concat(
                PbWriter.Varint(1, ProtocolConsts.CmdModuleRomDir),
                PbWriter.Varint(2, (ulong)type),
                PbWriter.Varint(5, (ulong)packageSize)),
            expect: ProtocolConsts.CmdModuleRomDirAck);
        // q4.java defaults field 6 to success (1), and omits it on success.
        // Preserve the device's nested error for diagnostics instead of inventing a storage cause.
        long directoryStatus = PbReader.GetVarint(reply.Body, 6, fallback: 1);
        string directoryPath = PbReader.GetBytes(reply.Body, 5) is { } pathBytes
            ? System.Text.Encoding.UTF8.GetString(pathBytes) : "";
        if (directoryStatus != 1)
        {
            byte[]? error = PbReader.GetBytes(reply.Body, 7);
            PortLog.Warn($"OTA directory status={directoryStatus}, error={(error == null ? -1 : PbReader.GetVarint(error, 2))}, path={directoryPath}");
        }
        return (directoryStatus,
            PbReader.GetBytes(reply.Body, 5) is { } p
                ? System.Text.Encoding.UTF8.GetString(p) : "");
    }

    public Dictionary<string, object> OtaInstall(IReadOnlyList<string> zipPaths,
        bool reboot = true, bool rollback = false, bool switchHmos = false,
        int updateType = 0)
    {
        var parts = new List<byte[]> { PbWriter.Varint(1, ProtocolConsts.CmdOtaInstall) };
        if (updateType != 0) parts.Add(PbWriter.Varint(2, (ulong)updateType));
        foreach (var p in zipPaths) parts.Add(PbWriter.String(3, p));
        if (!reboot) parts.Add(PbWriter.Varint(4, 1));
        if (rollback) parts.Add(PbWriter.Varint(5, 1));
        if (switchHmos) parts.Add(PbWriter.Varint(6, 1));
        var reply = Session!.Request(ProtocolConsts.CmdOtaInstall,
            PbWriter.Concat(parts.ToArray()), expect: ProtocolConsts.CmdOtaInstallAck);
        return new Dictionary<string, object>
        {
            ["cmd"] = PbReader.GetVarint(reply.Body, 1, fallback: ProtocolConsts.CmdOtaInstallAck),
            // l4(0).java: both fields are omitted for a successful cmd-452 response.
            ["status"] = PbReader.GetVarint(reply.Body, 2, fallback: 1),
            ["error"] = PbReader.GetBytes(reply.Body, 3) is { } error ? PbReader.GetVarint(error, 2) : -1L,
        };
    }
}
