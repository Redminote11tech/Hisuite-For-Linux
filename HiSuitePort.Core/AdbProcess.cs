using System.Diagnostics;

namespace HiSuitePort.Core;

/// <summary>Runs adb without pipe deadlocks and with a bounded lifetime.</summary>
public static class AdbProcess
{
    public static (int Code, string Out, string Err) Run(ProcessStartInfo start, int timeoutMs = 10_000)
    {
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = Process.Start(start) ?? throw new IOException("Could not start adb.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            process.WaitForExit();
            Task.WhenAll(output, error).GetAwaiter().GetResult();
            throw new TimeoutException($"adb did not finish within {timeoutMs / 1000} seconds.");
        }
        Task.WhenAll(output, error).GetAwaiter().GetResult();
        return (process.ExitCode, output.Result, error.Result);
    }

    public static IReadOnlyList<string> ParseDevices(string output) => output.Split('\n')
        .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        .Where(fields => fields.Length >= 2 && fields[1] == "device")
        .Select(fields => fields[0]).Distinct(StringComparer.Ordinal).ToArray();
}
