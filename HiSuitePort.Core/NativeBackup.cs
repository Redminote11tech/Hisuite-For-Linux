using System.Text;
using System.Threading.Channels;

namespace HiSuitePort.Core;

public sealed record BackupModule(string Name, int Field, byte[] Payload, long Count, long Size, bool Supported);

/// <summary>Huawei backup service messages; request acknowledgement is separate from asynchronous results.</summary>
public sealed partial class NativeBackup
{
    private readonly HiSuiteClient _client;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Channel<Frame>? _events;
    private BackupModule[] _inventory = [];
    private Session? _inventorySession;
    internal NativeBackup(HiSuiteClient client) => _client = client;
    internal void OnFrame(Frame frame) => Volatile.Read(ref _events)?.Writer.TryWrite(frame);
    private Frame Request(int command, byte[]? fields = null, int expect = 239) => _client.Session!.Request(command,
        PbWriter.Concat(PbWriter.Varint(1, (ulong)command), fields ?? []), expect);
    private Frame Wait(int type, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline) throw new ProtocolException("Timed out waiting for the phone's backup-service result.");
            var frame = _events!.Reader.TryRead(out var queued) ? queued : _client.Session!.RecvFrame();
            if (frame.Type == type) return frame;
            // 202 is a short report poll, not a permanent subscription.
            // ApkMessagePusher sends 203 when that batch closes (about 2 s).
            if (frame.Type == 203) _client.Session!.EnablePushChannel();
            if (frame.Type == 256) throw new ProtocolException($"The phone's backup service reported error {PbReader.GetVarint(frame.Body, 2)}.");
            if (frame.Type == 264) throw new ProtocolException("The phone's backup service stopped.");
            if (frame.Type == 241 && PbReader.GetVarint(frame.Body, 2) != 0)
                throw new ProtocolException($"Native backup task failed (status {PbReader.GetVarint(frame.Body, 2)}).");
        }
    }
    public async Task<BackupModule[]> Query(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                lock (_client.Session!.RequestGate)
                {
                    _events = Channel.CreateUnbounded<Frame>();
                    // Stock cmd202 enables asynchronous backup results on this
                    // command socket. Its direct replies alone are not results.
                    _client.Session.EnablePushChannel();
                    var compatibility = Request(279, expect: 280);
                    long status = PbReader.GetVarint(compatibility.Body, 2);
                    if (status != 0) throw new ProtocolException($"Huawei backup service is unavailable or incompatible (status {status}).");
                    Request(244);
                    for (int attempt = 0; attempt < 20; attempt++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var alive = Request(257, expect: 258);
                        if (PbReader.GetVarint(alive.Body, 2) == 1) break;
                        if (attempt == 19) throw new ProtocolException("Huawei backup service did not become ready.");
                        Thread.Sleep(500);
                    }
                    Request(206);
                    var response = Wait(207, ct);
                    var modules = ParseModules(PbReader.GetBytes(response.Body, 2) ?? throw new ProtocolException("Backup module result is empty."));
                    _inventory = modules.Select(m => m with { Payload = m.Payload.ToArray() }).ToArray();
                    _inventorySession = _client.Session;
                    return modules;
                }
            }, ct);
        }
        finally { _events = null; _gate.Release(); }
    }
    internal static IEnumerable<(int Field, byte[] Data)> Bytes(byte[] data)
    {
        var r = new PbReader(data);
        while (r.Next()) { if (r.WireType == 2) yield return (r.FieldNumber, r.ReadBytes()); else r.Skip(); }
    }
    internal static BackupModule[] ParseModules(byte[] data)
    {
        var modules = new List<BackupModule>();
        foreach (var (field, payload) in Bytes(data))
        {
            if (field == 2)
            {
                var accounts = Bytes(payload).Where(p => p.Field == 3).Select(p => p.Data).ToArray();
                modules.Add(new("contact", field, payload, accounts.Sum(p => PbReader.GetVarint(p, 4)),
                    accounts.Sum(p => PbReader.GetVarint(p, 6)), true));
            }
            else if (field == 4)
                modules.Add(new(Encoding.UTF8.GetString(PbReader.GetBytes(payload, 3) ?? []), field, payload,
                    PbReader.GetVarint(payload, 4), PbReader.GetVarint(payload, 5), PbReader.GetVarint(payload, 6) == 1));
            else if (field == 5)
                modules.Add(new(Encoding.UTF8.GetString(PbReader.GetBytes(payload, 2) ?? []), field, payload, 1,
                    PbReader.GetVarint(payload, 9) + PbReader.GetVarint(payload, 10), true));
        }
        return modules.Where(m => m.Name.Length > 0).ToArray();
    }
}
