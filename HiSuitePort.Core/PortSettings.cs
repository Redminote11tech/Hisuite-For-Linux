using System.Text.Json;

namespace HiSuitePort.Core;

/// <summary>Linux preferences; independent of legacy firmware proxy configuration.</summary>
public sealed record PortSettings(bool FullReadBackVerification = false, string? ScreenshotDirectory = null)
{
    public static string ConfigurationPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "hisuite-port", "settings.json");
    public static PortSettings Load()
    {
        try { return File.Exists(ConfigurationPath) ? JsonSerializer.Deserialize<PortSettings>(File.ReadAllText(ConfigurationPath)) ?? new() : new(); }
        catch (Exception e) when (e is IOException or JsonException) { PortLog.Warn("Could not read preferences: " + e.Message); return new(); }
    }
    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigurationPath)!);
        string temp = ConfigurationPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this));
        File.Move(temp, ConfigurationPath, overwrite: true);
    }
}
