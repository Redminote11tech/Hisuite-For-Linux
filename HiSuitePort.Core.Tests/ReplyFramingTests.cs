using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Xunit;

namespace HiSuitePort.Core.Tests;

/// <summary>Device->PC length-field quirk: the agent (o0/i0.java h()) declares
/// the PLAINTEXT length in the header but sends PKCS5-padded ciphertext. The
/// client must read round_up_16(length) ciphertext bytes and leave no residue.</summary>
public class ReplyFramingTests
{
    private static byte[] AgentFrame(byte[] aesKey, int type, byte[] body, byte flags, int declared)
    {
        var hdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(hdr, type);
        BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(4), 0);
        hdr[8] = flags;
        BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(9), declared);
        if ((flags & ProtocolConsts.FlagEncrypted) != 0)
        {
            byte[] iv = RandomNumberGenerator.GetBytes(16);
            return PbWriter.Concat(hdr, iv, AesUtil.EncryptCbcPkcs7(aesKey, iv, body));
        }
        return PbWriter.Concat(hdr, body);
    }

    /// <summary>Serve raw bytes on a one-shot socket; drive Session.RecvFrame.</summary>
    private static (Session S, TcpListener Listener) RecvFromScript(byte[] aesKey, byte[][] chunks)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task.Run(() =>
        {
            using TcpClient c = listener.AcceptTcpClient();
            NetworkStream s = c.GetStream();
            foreach (byte[] chunk in chunks) s.Write(chunk);
            Thread.Sleep(5000);
            c.Dispose();
        });
        var t = Transport.Connect("127.0.0.1", port);
        var s2 = new Session(t) { AesKey = aesKey };
        return (s2, listener);
    }

    public static TheoryData<int> BodySizes()
    {
        var data = new TheoryData<int>();
        for (int i = 0; i < 48; i++) data.Add(i);
        return data;
    }

    [Theory]
    [MemberData(nameof(BodySizes))]
    public void PlaintextDeclaredLength(int size)
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] body = RandomNumberGenerator.GetBytes(size);
        byte[] f1 = AgentFrame(key, 11, body, ProtocolConsts.FlagEncrypted, body.Length);
        byte[] f2 = AgentFrame(key, 42, "MARKER"u8.ToArray(), 0, 6);
        var (s, listener) = RecvFromScript(key, new[] { f1, f2 });
        try
        {
            Frame got = s.RecvFrame();
            Assert.Equal(11, got.Type);
            Assert.Equal(body, got.Body);
            Frame mark = s.RecvFrame();   // no residue from the padding bytes
            Assert.Equal(42, mark.Type);
            Assert.Equal("MARKER"u8.ToArray(), mark.Body);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void DecryptFailure_LeavesDiagnostic()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] body = new byte[20];
        byte[] f1 = AgentFrame(RandomNumberGenerator.GetBytes(32), 11, body,
            ProtocolConsts.FlagEncrypted, body.Length);
        var (s, listener) = RecvFromScript(key, new[] { f1 });
        try
        {
            var ex = Assert.Throws<ProtocolException>(() => s.RecvFrame());
            Assert.Contains("reply decrypt failed", ex.Message);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void Mock_ReproducesAgentQuirk_SustainedSession()
    {
        using var device = new MockAgent();
        using var t = Transport.Connect("127.0.0.1", device.Port);
        var cl = new HiSuiteClient(t);
        cl.Connect(MockAgent.DeviceCode);
        for (int i = 0; i < 12; i++) cl.Session!.Heartbeat();
    }
}
