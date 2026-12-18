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
    public bool IsHdc { get; private set; }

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

    /// <summary>Create an adb (or HarmonyOS HDC fallback) forward and connect to the device agent.</summary>
    public static Transport ConnectForwarded(string? serial = null,
        string? capturePath = null, int timeoutMs = 10_000)
    {
        var binding = EstablishForwardBinding(serial);
        try
        {
            var transport = Connect("127.0.0.1", binding.Port, capturePath, timeoutMs, binding.IsHdc);
            transport._ownsForward = true;
            transport._forwardSerial = serial;
            return transport;
        }
        catch { RemoveForward(serial, binding.Port, binding.IsHdc); throw; }
    }

    /// <summary>Second connection (stream channel) to an already-forwarded port.</summary>
    public static Transport Connect(string host, int port,
        string? capturePath = null, int timeoutMs = 10_000, bool isHdc = false)
    {
        var client = new TcpClient();
        try
        {
            using var timeout = new CancellationTokenSource(timeoutMs);
            client.ConnectAsync(host, port, timeout.Token).AsTask().GetAwaiter().GetResult();
            client.ReceiveTimeout = timeoutMs;
            client.SendTimeout = timeoutMs;
            return new Transport(client, host, port, capturePath) { IsHdc = isHdc };
        }
        catch { client.Dispose(); throw; }
    }

    public readonly record struct ForwardBinding(int Port, bool IsHdc);

    private static int ReserveFreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    public static int EstablishForward(string? serial) => EstablishForwardBinding(serial).Port;

    public static ForwardBinding EstablishForwardBinding(string? serial)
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
        if (result.Code == 0 && int.TryParse(result.Out.Trim(), out int port) && port is > 0 and <= 65535)
            return new ForwardBinding(port, IsHdc: false);

        // Fallback to HarmonyOS HDC forwarding when adb is unavailable.
        int hdcPort = ReserveFreePort();
        var hdcStart = new System.Diagnostics.ProcessStartInfo("hdc");
        if (!string.IsNullOrWhiteSpace(serial))
        {
            hdcStart.ArgumentList.Add("-t");
            hdcStart.ArgumentList.Add(serial);
        }
        hdcStart.ArgumentList.Add("fport");
        hdcStart.ArgumentList.Add($"tcp:{hdcPort}");
        hdcStart.ArgumentList.Add($"tcp:{ProtocolConsts.DevicePort}");
        try
        {
            var hdcResult = AdbProcess.Run(hdcStart);
            if (hdcResult.Code == 0 && !hdcResult.Out.StartsWith("[Fail]", StringComparison.Ordinal) &&
                hdcResult.Out.Contains("OK", StringComparison.OrdinalIgnoreCase))
                return new ForwardBinding(hdcPort, IsHdc: true);
            throw new ProtocolException("Could not establish adb or hdc forward: adb=" + result.Err.Trim() +
                "; hdc=" + (hdcResult.Out + " " + hdcResult.Err).Trim());
        }
        catch (ProtocolException) { throw; }
        catch (Exception e)
        {
            throw new ProtocolException("Could not establish adb forward (" + result.Err.Trim() + ") or hdc forward (" + e.Message + ")");
        }
    }

    public static void RemoveForward(string? serial, int port, bool isHdc = false)
    {
        if (isHdc)
        {
            var hdcStart = new System.Diagnostics.ProcessStartInfo("hdc");
            if (!string.IsNullOrWhiteSpace(serial))
            { hdcStart.ArgumentList.Add("-t"); hdcStart.ArgumentList.Add(serial); }
            hdcStart.ArgumentList.Add("fport");
            hdcStart.ArgumentList.Add("rm");
            hdcStart.ArgumentList.Add($"tcp:{port}");
            hdcStart.ArgumentList.Add($"tcp:{ProtocolConsts.DevicePort}");
            try { AdbProcess.Run(hdcStart); }
            catch (Exception e) { PortLog.Warn("Could not remove hdc forward: " + e.Message); }
            return;
        }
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
    public void AtCommand(string cmd) => AtCommandRaw(cmd + "\r\n");

    /// <summary>Send raw AT bytes (already including any \r\n or randomCode) and consume "\r\nOK\r\n".</summary>
    public void AtCommandRaw(string rawCmd)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(rawCmd);
        Capture(">>", bytes);
        PortLog.Info($"AT -> {rawCmd.Replace("\r", "\\r").Replace("\n", "\\n")}");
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
        if (_ownsForward) RemoveForward(_forwardSerial, Port, IsHdc);
    }
}
