namespace HiSuitePort.Core.Tests;

public class NativeBackupTests
{
    [Fact]
    public async Task IdlePushMaintenanceStartsOnlyAfterOptInAndDoesNotStealAnActiveReader()
    {
        using var device = new MockAgent { ClosePushReportBatches = true };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        var session = client.Session!;
        session.MaintainPushChannel();
        Assert.Equal(0, device.PushPolls);
        session.EnablePushChannel();
        session.Request(10, expect: 11); // Drain the first report batch without stealing later replies.
        session.MaintainPushChannel();
        Assert.Equal(2, device.PushPolls);
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() => { lock (session.RequestGate) { held.Set(); release.Wait(TimeSpan.FromSeconds(10)); } });
        Assert.True(await Task.Run(() => held.Wait(TimeSpan.FromSeconds(5))));
        try
        {
            await Task.Run(() => session.MaintainPushChannel());
            Assert.Equal(2, device.PushPolls);
        }
        finally { release.Set(); }
        await holder;
        session.Heartbeat();
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task InventoryHandlesEarlyResultsAndReportBatchRenewal(bool early, bool secondPoll)
    {
        using var device = new MockAgent { BackupResultBeforeAck = early, BackupNeedsSecondPoll = secondPoll,
            BackupModules = PbWriter.Concat(
                PbWriter.Bytes(2, PbWriter.Bytes(3, PbWriter.Concat(PbWriter.Varint(4, 7), PbWriter.Varint(6, 100)))),
                PbWriter.Bytes(4, PbWriter.Concat(PbWriter.String(3, "sms"), PbWriter.Varint(4, 12), PbWriter.Varint(5, 300), PbWriter.Varint(6, 1))),
                PbWriter.Bytes(5, PbWriter.Concat(PbWriter.String(2, "com.example.app"), PbWriter.Varint(9, 400), PbWriter.Varint(10, 50)))) };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        var modules = await client.Backup.Query();
        Assert.Equal(7, modules.Single(m => m.Name == "contact").Count);
        Assert.Equal(100, modules.Single(m => m.Name == "contact").Size);
        Assert.True(modules.Single(m => m.Name == "sms").Supported);
        Assert.Equal(450, modules.Single(m => m.Name == "com.example.app").Size);
        Assert.Equal(secondPoll ? 2 : 1, device.PushPolls);
        client.Session!.Heartbeat(); // Inventory releases the command gate.
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InventoryRejectsServiceFailureWithoutTreatingAckAsSuccess(bool compatibility)
    {
        using var device = new MockAgent { BackupCompatibilityStatus = compatibility ? 3 : 0, BackupError = !compatibility };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        await Assert.ThrowsAsync<ProtocolException>(() => client.Backup.Query());
        client.Session!.Heartbeat();
    }

    [Fact]
    public async Task InventoryPropagatesConnectionLoss()
    {
        using var device = new MockAgent { CloseOnCommand = 206 };
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        Exception? observed = null;
        client.Session!.ConnectionLost += error => observed = error;
        var failure = await Assert.ThrowsAsync<ProtocolException>(() => client.Backup.Query());
        Assert.Same(failure, observed);
    }

    [Fact]
    public void DesktopAttachmentRequiresFramedReadinessAfterAsciiOk()
    {
        using var device = new MockAgent();
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        device.CloseOnCommand = ProtocolConsts.CmdHeartbeat;
        using var desktop = Transport.Connect("127.0.0.1", device.Port);
        Assert.Throws<ProtocolException>(() => client.AttachDesktopState(desktop));
        Assert.Equal(1, device.DesktopInitializations);
    }

    [Fact]
    public async Task InventoryHonorsCancellationBeforeSendingRequests()
    {
        using var device = new MockAgent();
        using var transport = Transport.Connect("127.0.0.1", device.Port);
        var client = new HiSuiteClient(transport);
        client.Connect(MockAgent.DeviceCode);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.Backup.Query(cancel.Token));
        Assert.Equal(0, device.PushPolls);
    }
}
