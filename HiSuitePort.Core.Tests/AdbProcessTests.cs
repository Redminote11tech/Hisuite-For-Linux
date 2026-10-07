using System.Diagnostics;
using HiSuitePort.Core;

namespace HiSuitePort.Core.Tests;

public class AdbProcessTests
{
    [Fact]
    public void DevicesRequiresExactAuthorizedState()
    {
        const string output = "List of devices attached\nphone\tdevice product:test\nother\tunauthorized\nmydevice\toffline\nusb\tno permissions\n";
        Assert.Equal(new[] { "phone" }, AdbProcess.ParseDevices(output));
    }

    [Fact]
    public void DrainsBothPipesBeforeWaiting()
    {
        var start = new ProcessStartInfo("/bin/sh");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("head -c 262144 /dev/zero; head -c 262144 /dev/zero >&2");
        var result = AdbProcess.Run(start);
        Assert.Equal(0, result.Code);
        Assert.Equal(262144, result.Out.Length);
        Assert.Equal(262144, result.Err.Length);
    }

    [Fact]
    public void TimeoutTerminatesChild()
    {
        var start = new ProcessStartInfo("/bin/sleep");
        start.ArgumentList.Add("30");
        Assert.Throws<TimeoutException>(() => AdbProcess.Run(start, 50));
    }
}
