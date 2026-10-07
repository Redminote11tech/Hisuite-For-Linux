using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace HiSuitePort.Core;

/// <summary>TCP transport to the device agent through an adb/HDB forward.
/// Handles the ASCII line phase (AT^SETPROTO / AT^SETSTREAM) and optional
/// per-frame hex capture.</summary>
public sealed class Transport : IDisposable
{
    private readonly TcpClient _client;
    private bool _ownsForward;
    private string? _forwardSerial;
    private int _disposed;
    private readonly NetworkStream _stream;
    private readonly StreamWriter? _captureWriter;
    public string? CapturePath { get; }
    public string Host { get; }
    public int Port { get; }

    private Transport(TcpClient client, string host, int port, string? capturePath)
    {
        _client = client;
        Host = host;
        Port = port;
        _stream = client.GetStream();
        CapturePath = capturePath;
        if (capturePath != null)
            _captureWriter = new StreamWriter(File.Open(capturePath, FileMode.Append,
                FileAccess.Write, FileShare.Read)) { AutoFlush = true };
    }

    /// <summary>Create the adb forward and connect to the device agent.</summary>
    public static Transport ConnectForwarded(string? serial = null,
        string? capturePath = null, int timeoutMs = 10_000)
    {
        int port = EstablishForward(serial);
        try
        {
            var transport = Connect("127.0.0.1", port, capturePath, timeoutMs);
            transport._ownsForward = true;
            transport._forwardSerial = serial;
            return transport;
        }
        catch { RemoveForward(serial, port); throw; }
    }

    /// <summary>Second connection (stream channel) to an already-forwarded port.</summary>
    public static Transport Connect(string host, int port,
        string? capturePath = null, int timeoutMs = 10_000)
    {
        var client = new TcpClient();
        try
        {
            using var timeout = new CancellationTokenSource(timeoutMs);
            client.ConnectAsync(host, port, timeout.Token).AsTask().GetAwaiter().GetResult();
            client.ReceiveTimeout = timeoutMs;
            client.SendTimeout = timeoutMs;
            return new Transport(client, host, port, capturePath);
        }
        catch { client.Dispose(); throw; }
    }

    public static int EstablishForward(string? serial)
    {
        var start = new System.Diagnostics.ProcessStartInfo("adb");
        if (!string.IsNullOrWhiteSpace(serial))
        {
            start.ArgumentList.Add("-s");
            start.ArgumentList.Add(serial);
        }
        // adb allocates a free port without stealing another phone's forward.
        start.ArgumentList.Add("forward");
        start.ArgumentList.Add("tcp:0");
        start.ArgumentList.Add($"tcp:{ProtocolConsts.DevicePort}");
        var result = AdbProcess.Run(start);
        if (result.Code != 0 || !int.TryParse(result.Out.Trim(), out int port) || port is <= 0 or > 65535)
            throw new ProtocolException("Could not establish adb forward: " + result.Err.Trim());
        return port;
    }

    public static void RemoveForward(string? serial, int port)
    {
        var start = new System.Diagnostics.ProcessStartInfo("adb");
        if (!string.IsNullOrWhiteSpace(serial))
        { start.ArgumentList.Add("-s"); start.ArgumentList.Add(serial); }
        start.ArgumentList.Add("forward");
        start.ArgumentList.Add("--remove");
        start.ArgumentList.Add($"tcp:{port}");
        try { AdbProcess.Run(start); }
        catch (Exception e) { PortLog.Warn("Could not remove adb forward: " + e.Message); }
    }

    public static (int Code, string Stderr) RunAdb(string args)
    {
        var result = AdbProcess.Run(new System.Diagnostics.ProcessStartInfo("adb", args));
        return (result.Code, result.Err);
    }

    public Stream Stream => _stream;

    /// <summary>Send an AT line and consume the "\r\nOK\r\n" reply.</summary>
    public void AtCommand(string cmd)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(cmd + "\r\n");
        Capture(">>", bytes);
        PortLog.Info($"AT -> {cmd}");
        _stream.Write(bytes);
        var buf = new List<byte>(16);
        byte[] one = new byte[1];
        while (true)
        {
            int n = _stream.Read(one, 0, 1);
            if (n == 0) throw new ProtocolException("EOF during AT handshake");
            buf.Add(one[0]);
            if (buf.Count > 256)
                throw new ProtocolException($"unexpected AT response {new string(Encoding.ASCII.GetString(buf.ToArray()))}");
            if (buf.Count >= 4 &&
                buf[^4] == '\r' && buf[^3] == '\n' && buf[^2] == 'O' && buf[^1] == 'K')
            {
                // expect trailing \r\n after OK
                n = _stream.Read(one, 0, 1);
                if (n != 1 || one[0] != '\r')
                    throw new ProtocolException("malformed AT OK");
                n = _stream.Read(one, 0, 1);
                if (n != 1 || one[0] != '\n')
                    throw new ProtocolException("malformed AT OK");
                Capture("<<", ProtocolConsts.AtOk.ToAsciiBytes());
                return;
            }
        }
    }

    public void Capture(string direction, byte[] data)
    {
        if (PortLog.VerboseEnabled)
        {
            string hex = data.ToHex();
            PortLog.Verbose($"frame {direction} {data.Length}B {hex[..Math.Min(96, hex.Length)]}…");
        }
        if (_captureWriter == null) return;
        _captureWriter.WriteLine(
            $"{DateTime.Now:HH:mm:ss} {direction} 0x{data.Length:x} {data.ToHex()}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _captureWriter?.Dispose();
        _stream.Dispose();
        _client.Dispose();
        if (_ownsForward) RemoveForward(_forwardSerial, Port);
    }
}
