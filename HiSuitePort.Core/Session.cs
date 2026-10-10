using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace HiSuitePort.Core;

/// <summary>Binary-phase session: framing, crypto, handshake, request/response.
/// Port of huite.protocol.Session including every live-validated quirk:
/// asymmetric length fields, shared seq counter, unsolicited-frame tolerance.</summary>
public sealed class Session
{
    private readonly Transport _t;
    internal readonly SeqCounter _seq;
    internal object RequestGate { get; } = new();
    private byte[] _rxBuf = Array.Empty<byte>();

    public System.IO.Stream Stream => _t.Stream;
    internal bool PushPollingEnabled;

    /// <summary>Renew an idle agent report poll without interrupting a command
    /// operation that owns the socket. Long native operations renew their own polls.</summary>
    public void MaintainPushChannel()
    {
        if (!Volatile.Read(ref PushPollingEnabled) || !Monitor.TryEnter(RequestGate)) return;
        try { Request(202, PbWriter.Varint(1, 202), expect: 203); }
        finally { Monitor.Exit(RequestGate); }
    }

    public byte[] Token1 { get; internal set; } = Array.Empty<byte>();
    public byte[] AesKey { get; set; } = Array.Empty<byte>();

    /// <summary>Fired for frames received while waiting for another reply
    /// (agent pushes cmd 73 / 239 / crash reports — i0/o.java, m0/a.java).</summary>
    public event Action<Frame>? UnsolicitedFrame;
    public event Action<Exception>? ConnectionLost;

    public Session(Transport t, SeqCounter? sharedSeq = null)
    {
        _t = t;
        _seq = sharedSeq ?? new SeqCounter();
    }

    /// <summary>The agent's replay window (o0/c.java c.h()) is static/global,
    /// so the main and stream sessions must share one counter.</summary>
    public sealed class SeqCounter
    {
        public int Value;
    }

    // -- low-level ---------------------------------------------------------
    private byte[] RecvExact(int n)
    {
        while (_rxBuf.Length < n)
        {
            var chunk = new byte[65536];
            int read = _t.Stream.Read(chunk, 0, chunk.Length);
            if (read == 0) throw new ProtocolException("device closed connection");
            var merged = new byte[_rxBuf.Length + read];
            Array.Copy(_rxBuf, merged, _rxBuf.Length);
            Array.Copy(chunk, 0, merged, _rxBuf.Length, read);
            _rxBuf = merged;
        }
        var outp = new byte[n];
        Array.Copy(_rxBuf, outp, n);
        _rxBuf = _rxBuf[n..];
        return outp;
    }

    private int NextSeq() => Interlocked.Increment(ref _seq.Value);

    /// <summary>Bytes over-read by RecvFrame but not yet consumed as a frame —
    /// raw stream data (e.g. a pull's file bytes) may already be buffered.</summary>
    public byte[] TakeBuffered()
    {
        var outp = _rxBuf;
        _rxBuf = Array.Empty<byte>();
        return outp;
    }

    // -- frames ------------------------------------------------------------
    public void SendFrame(int type, byte[] body, bool encrypt, bool auth)
    {
        byte flags = 0;
        byte[] iv = Array.Empty<byte>();
        byte[] payload = body;
        if (encrypt)
        {
            if (AesKey.Length == 0)
                throw new ProtocolException("cannot encrypt before key exchange");
            flags |= ProtocolConsts.FlagEncrypted;
            iv = RandomNumberGenerator.GetBytes(16);
            payload = AesUtil.EncryptCbcPkcs7(AesKey, iv, body);
        }
        if (auth)
        {
            if (Token1.Length == 0)
                throw new ProtocolException("cannot authenticate before key exchange");
            flags |= ProtocolConsts.FlagAuth;
        }
        lock (_seq)
        {
        int seq = NextSeq();
        var parts = new List<byte[]> { Header(type, seq, flags, payload.Length) };
        if (auth)
        {
            // device MACs the DECRYPTED body (c.g receives bArrB post-decrypt)
            parts.Add(AesUtil.MacHex(Token1, type, seq, flags, body,
                encrypt ? iv : null).ToAsciiBytes());
        }
        if (encrypt) parts.Add(iv);
        parts.Add(payload);
        byte[] raw = PbWriter.Concat(parts.ToArray());
        _t.Capture(">>", raw);
        PortLog.Verbose($"tx type={type} seq={seq} flags={flags:X2} len={body.Length}");
        _t.Stream.Write(raw);
        }
    }

    public Frame RecvFrame()
    {
        try { return ReadFrameCore(); }
        catch (Exception e) when (e is IOException or ProtocolException)
        {
            ConnectionLost?.Invoke(e);
            throw;
        }
    }

    private Frame ReadFrameCore()
    {
        byte[] hdr = RecvExact(13);
        int type = BinaryPrimitives.ReadInt32BigEndian(hdr);
        int seq = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(4));
        byte flags = hdr[8];
        int length = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(9));
        if (length < 0 || length > ProtocolConsts.MaxBody)
            throw new ProtocolException($"bad frame length {length}");
        string? authHex = null;
        byte[]? iv = null;
        var raw = new List<byte>(hdr);
        if ((flags & ProtocolConsts.FlagAuth) != 0)
        {
            byte[] authRaw = RecvExact(64);
            raw.AddRange(authRaw);
            authHex = System.Text.Encoding.ASCII.GetString(authRaw);
        }
        byte[] body;
        if ((flags & ProtocolConsts.FlagEncrypted) != 0)
        {
            iv = RecvExact(16);
            raw.AddRange(iv);
            // Device agent send-path quirk (o0/i0.java h(), lines 216-242):
            // header length carries the PLAINTEXT protobuf size, but the wire
            // carries the PKCS5-padded ciphertext — always the next multiple
            // of 16 (one extra block when length % 16 == 0). PC->device frames
            // are the opposite: the agent's receive path expects ciphertext
            // length, which SendFrame writes.
            int nCt = (length / 16 + 1) * 16;
            byte[] ct = RecvExact(nCt);
            raw.AddRange(ct);
            try
            {
                body = AesUtil.DecryptCbcPkcs7(AesKey, iv, ct);
            }
            catch (CryptographicException e)
            {
                PortLog.Error($"decrypt failed type={type} seq={seq} declared={length}: {e.Message}");
                _t.Capture("<<", raw.ToArray());
                throw new ProtocolException(
                    $"reply decrypt failed (type={type} seq={seq} flags={flags:X2} " +
                    $"declared_len={length} read={nCt}): {e.Message}; raw={raw.ToArray().ToHex()}");
            }
        }
        else
        {
            body = RecvExact(length);
            raw.AddRange(body);
        }
        _t.Capture("<<", raw.ToArray());
        PortLog.Verbose($"rx type={type} seq={seq} flags={flags:X2} len={body.Length}");
        return new Frame(type, seq, flags, body, iv, authHex);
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

    // -- session lifecycle ---------------------------------------------------
    public void ConnectSession(string code, bool oaepSha256 = true,
        string? clientName = null)
    {
        _t.AtCommand(ProtocolConsts.AtSetProto);

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] pwHash = Rfc2898DeriveBytes.Pbkdf2(code, salt, 300000,
            HashAlgorithmName.SHA1, 32);
        string pwHexLower = Convert.ToHexString(pwHash).ToLowerInvariant();
        string inner;
        using (var hmac = new HMACSHA256(pwHexLower.ToAsciiBytes()))
            inner = Convert.ToHexString(hmac.ComputeHash(
                ProtocolConsts.DevicePort.ToString().ToAsciiBytes())).ToLowerInvariant();
        var req = PbWriter.Concat(
            PbWriter.Varint(1, ProtocolConsts.CmdPasswordVerify),
            PbWriter.String(2, Convert.ToHexString(salt).ToLowerInvariant()),
            PbWriter.String(3, inner),
            PbWriter.String(4, string.IsNullOrWhiteSpace(clientName) ? Environment.MachineName : clientName));
        SendFrame(ProtocolConsts.CmdPasswordVerify, req, encrypt: false, auth: false);
        var reply = RecvFrame();
        if (reply.Type != ProtocolConsts.CmdPasswordAck)
            throw new ProtocolException($"expected password ack (72), got {reply.Type}");
        if (PbReader.GetVarint(reply.Body, 2) == 0)
        {
            PortLog.Warn("cmd 71: verification code rejected");
            throw new AuthRejected("verification code rejected by device");
        }
        PortLog.Info("cmd 71: code accepted");

        KeyExchange(oaepSha256);
    }

    private void KeyExchange(bool oaepSha256)
    {
        var req = PbWriter.Concat(
            PbWriter.Varint(1, ProtocolConsts.CmdKeyExchange),
            PbWriter.String(2, ProtocolConsts.AuthRequset),
            PbWriter.Varint(3, oaepSha256 ? 1ul : 0ul));
        SendFrame(ProtocolConsts.CmdKeyExchange, req, encrypt: false, auth: false);
        var reply = RecvFrame();
        if (reply.Type != ProtocolConsts.CmdKeyExchangeAck)
            throw new ProtocolException($"expected 22, got {reply.Type}");
        string resp = PbReader.GetBytes(reply.Body, 2) is { } b
            ? System.Text.Encoding.UTF8.GetString(b) : "";
        if (!resp.StartsWith(ProtocolConsts.AuthRes, StringComparison.Ordinal))
            throw new ProtocolException($"key exchange aborted: {resp}");
        byte[] blob = resp[ProtocolConsts.AuthRes.Length..].FromHex();

        byte[] material = CommBaseKey.RecoverSessionMaterial(blob);
        byte[] k = material[..16];
        byte[] challenge = material[16..];
        Token1 = new HMACSHA256(k).ComputeHash(ProtocolConsts.DeriveOne);
        AesKey = new HMACSHA256(k).ComputeHash(ProtocolConsts.DeriveTwo);

        byte[] iv = RandomNumberGenerator.GetBytes(16);
        byte[] ct = AesUtil.EncryptCbcPkcs7(k, iv, challenge);
        string ident = ProtocolConsts.AuthPcIdent + ct.ToHex() + iv.ToHex();
        req = PbWriter.Concat(
            PbWriter.Varint(1, ProtocolConsts.CmdKeyExchange),
            PbWriter.String(2, ident));
        SendFrame(ProtocolConsts.CmdKeyExchange, req, encrypt: false, auth: false);
        reply = RecvFrame();
        string resp2 = PbReader.GetBytes(reply.Body, 2) is { } b2
            ? System.Text.Encoding.UTF8.GetString(b2) : "";
        if (resp2 != ProtocolConsts.AuthConfirm)
        {
            PortLog.Error($"cmd 21: identity rejected ({resp2})");
            throw new ProtocolException($"identity proof rejected: {resp2}");
        }
        PortLog.Info("key exchange complete — session secured (token1 + AES key derived)");
    }

    // -- convenience commands ------------------------------------------------
    public Frame Request(int cmd, byte[]? body = null, int? expect = null,
        int timeoutMs = 30_000)
    {
        lock (RequestGate)
        {
        body ??= Array.Empty<byte>();
        SendFrame(cmd, body, encrypt: true, auth: true);
        var oldTimeout = ((NetworkStream)_t.Stream).ReadTimeout;
        ((NetworkStream)_t.Stream).ReadTimeout = timeoutMs;
        try
        {
            while (true)
            {
                var f = RecvFrame();
                if (expect == null || f.Type == expect) return f;
                if (f.Type == ProtocolConsts.CmdDisconnectErr || f.Type == 0)
                    throw new ProtocolException(
                        $"device sent disconnect ({f.Type}) body={f.Body.ToHex()}");
                UnsolicitedFrame?.Invoke(f);
                Console.Error.WriteLine(
                    $"[huite-port] skipping unsolicited frame type={f.Type} seq={f.Seq} len={f.Body.Length}");
            }
        }
        finally
        {
            try { ((NetworkStream)_t.Stream).ReadTimeout = oldTimeout; }
            catch (ObjectDisposedException) { } // The owner may close a failed channel immediately.
        }
        }
    }

    public void Heartbeat() =>
        Request(ProtocolConsts.CmdHeartbeat,
            PbWriter.Varint(1, ProtocolConsts.CmdHeartbeat),
            expect: ProtocolConsts.CmdHeartbeatAck);

    public void Disconnect()
    {
        try { Request(ProtocolConsts.CmdPcDisconnect,
            PbWriter.Varint(1, ProtocolConsts.CmdPcDisconnect)); }
        catch (ProtocolException) { }
        catch (System.IO.IOException) { }
        _t.Dispose();
    }
}
