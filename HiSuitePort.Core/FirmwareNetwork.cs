using System.Net;
using System.Text.Json;

namespace HiSuitePort.Core;

/// <summary>Shared network routing for firmware requests. TLS validation remains enabled.</summary>
public static class FirmwareNetwork
{
    private sealed record Configuration(string? ProxyUrl);
    private static string? _proxyUrl;
    public static string? ProxyUrl => _proxyUrl;
    public static string ConfigurationPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "hisuite-port", "network.json");

    public static void Load()
    {
        if (!File.Exists(ConfigurationPath)) return;
        var config = JsonSerializer.Deserialize<Configuration>(File.ReadAllText(ConfigurationPath));
        _proxyUrl = ValidateProxy(config?.ProxyUrl);
    }

    public static string? ValidateProxy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") || string.IsNullOrEmpty(uri.Host) ||
            uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
            throw new ArgumentException("Use a proxy address such as http://127.0.0.1:7777 (without a path or credentials).");
        return uri.AbsoluteUri;
    }

    public static void Save(string? value)
    {
        var validated = ValidateProxy(value);
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigurationPath)!);
        string temp = ConfigurationPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Configuration(validated)));
        File.Move(temp, ConfigurationPath, overwrite: true);
        _proxyUrl = validated;
    }

    public static HttpClient CreateClient(TimeSpan timeout, HttpClientHandler? handler = null)
    {
        handler ??= new HttpClientHandler();
        var proxy = _proxyUrl;
        if (proxy != null)
        {
            handler.Proxy = new WebProxy(proxy);
            handler.UseProxy = true;
        }
        return new HttpClient(handler) { Timeout = timeout };
    }
}
