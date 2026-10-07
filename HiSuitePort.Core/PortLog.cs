using System.Collections.Concurrent;
using System.Text;

namespace HiSuitePort.Core;

/// <summary>Central logging sink for Hisuite-For-Linux. Thread-safe ring buffer
/// (last 5000 lines) + optional verbose mode that also records raw frames.
/// The Diagnostics page renders this; "Save log file" exports it.</summary>
public static class PortLog
{
    public enum Level { Verbose = 0, Info = 1, Warning = 2, Error = 3 }

    public sealed record Entry(DateTime Time, Level Level, string Message);

    private const int Capacity = 5000;
    private static readonly ConcurrentQueue<Entry> Buffer = new();
    private static readonly object Gate = new();

    /// <summary>Verbose frames (raw hex) are recorded only when enabled —
    /// toggled from the in-app Settings dialog.</summary>
    public static volatile bool VerboseEnabled;

    private static readonly string AutoLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "share", "hisuite-port");

    public static string CurrentAutoLogFile { get; private set; } = "";

    public static event Action<Entry>? Logged;

    public static IReadOnlyList<Entry> Snapshot()
    {
        lock (Gate) return Buffer.ToArray();
    }

    public static void Log(Level level, string message)
    {
        var entry = new Entry(DateTime.Now, level, message);
        lock (Gate)
        {
            Buffer.Enqueue(entry);
            while (Buffer.Count > Capacity) Buffer.TryDequeue(out _);
        }
        if (level >= Level.Info)
            Console.Error.WriteLine($"[hisuite-port:{level.ToString().ToLower()}] {message}");
        try
        {
            if (CurrentAutoLogFile.Length == 0)
            {
                Directory.CreateDirectory(AutoLogPath);
                CurrentAutoLogFile = Path.Combine(AutoLogPath,
                    $"session-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                File.AppendAllText(CurrentAutoLogFile,
                    $"Hisuite-For-Linux session log — started {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n");
            }
            File.AppendAllText(CurrentAutoLogFile,
                $"{entry.Time:HH:mm:ss.fff} [{entry.Level.ToString().ToLower(),-7}] {entry.Message}\n");
        }
        catch { /* logging must never crash the app */ }
        Logged?.Invoke(entry);
    }

    public static void Info(string message) => Log(Level.Info, message);
    public static void Warn(string message) => Log(Level.Warning, message);
    public static void Error(string message) => Log(Level.Error, message);

    /// <summary>Verbose messages are always buffered (they are what makes a
    /// shared log useful); the VerboseEnabled flag only controls console echo
    /// and whether raw frames get recorded at all.</summary>
    public static void Verbose(string message)
    {
        Log(Level.Verbose, message);
    }

    /// <summary>Export the buffer as a shareable log file. Includes a header
    /// block (version, time range, counts) and every buffered line.</summary>
    public static string Export(string path)
    {
        var sb = new StringBuilder();
        var entries = Snapshot();
        sb.AppendLine("Hisuite-For-Linux log");
        sb.AppendLine($"exported: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"entries:  {entries.Count}");
        sb.AppendLine($"range:    {(entries.Count > 0 ? entries[0].Time : DateTime.Now):HH:mm:ss} - " +
                      $"{(entries.Count > 0 ? entries[^1].Time : DateTime.Now):HH:mm:ss}");
        sb.AppendLine($"verbose:  {VerboseEnabled}");
        sb.AppendLine(new string('=', 72));
        foreach (var e in entries)
            sb.AppendLine($"{e.Time:HH:mm:ss.fff} [{e.Level.ToString().ToLower(),-7}] {e.Message}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, sb.ToString());
        return path;
    }
}
