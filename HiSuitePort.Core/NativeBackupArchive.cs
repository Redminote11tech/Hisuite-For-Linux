using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;

namespace HiSuitePort.Core;

public sealed record NativeBackupFile(string Name, long Size, string Sha256);
public sealed record NativeBackupManifest(int Format, string Model, string Build, DateTimeOffset Created,
    BackupModule[] Modules, NativeBackupFile[] Files);

/// <summary>Linux archive of unchanged native encrypted files. Does not claim Windows archive import compatibility.</summary>
public static class NativeBackupArchive
{
    public const string ManifestName = "hisuite-linux-backup.json";
    internal const string RemoteRoot = "/storage/emulated/0/Huawei/Hisuite/HuaweiBackup/bkfiles";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    internal static string RelativeName(string path, string remoteRoot = RemoteRoot)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ProtocolException("Backup file path is empty.");
        if (path.StartsWith(remoteRoot + "/", StringComparison.Ordinal)) path = path[(remoteRoot.Length + 1)..];
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || path.StartsWith('/') || path.Contains('\\') || path.Contains('\0') ||
            path.Split('/').Any(p => p.Length == 0 || p is "." or "..") || path == ManifestName || path.StartsWith(ManifestName + ".", StringComparison.Ordinal))
            throw new ProtocolException("Backup service returned an unsafe or unsupported file path.");
        return path;
    }
    internal static string LocalPath(string directory, string name)
    {
        name = RelativeName(name);
        string root = Path.GetFullPath(directory);
        string current = root;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new ProtocolException("Backup directory must not be a symbolic link.");
        foreach (var part in name.Split('/'))
        {
            current = Path.Combine(current, part);
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new ProtocolException("Backup files must not contain symbolic links.");
        }
        return current;
    }
    internal static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    internal static void Write(string directory, NativeBackupManifest manifest)
    {
        ValidateMetadata(directory);
        string json = JsonSerializer.Serialize(manifest, JsonOptions);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 4 * 1024 * 1024)
            throw new ProtocolException("Backup manifest exceeds the supported metadata size.");
        string temporary = Path.Combine(directory, ManifestName + ".part");
        File.WriteAllText(temporary, json);
        File.Move(temporary, Path.Combine(directory, ManifestName), overwrite: false);
    }
    internal static void ValidateMetadata(string directory)
    {
        try
        {
            using var reader = XmlReader.Create(LocalPath(directory, "info.xml"), new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 16 * 1024 * 1024 });
            bool element = false;
            while (reader.Read()) if (reader.NodeType == XmlNodeType.Element) element = true;
            if (!element) throw new ProtocolException("Native backup metadata is empty.");
        }
        catch (XmlException) { throw new ProtocolException("Native backup info.xml is invalid."); }
    }
    public static NativeBackupManifest Verify(string directory, CancellationToken ct = default)
    {
        string root = Path.GetFullPath(directory);
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new ProtocolException("Backup directory is missing or is a symbolic link.");
        string path = Path.Combine(root, ManifestName);
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).Length > 4 * 1024 * 1024)
            throw new ProtocolException("No valid completed Linux backup manifest in this directory.");
        NativeBackupManifest manifest;
        try { manifest = JsonSerializer.Deserialize<NativeBackupManifest>(File.ReadAllText(path)) ?? throw new JsonException(); }
        catch (JsonException) { throw new ProtocolException("Invalid Linux backup manifest."); }
        if (manifest.Format != 1 || string.IsNullOrWhiteSpace(manifest.Model) || manifest.Modules is not { Length: > 0 and <= 1000 } ||
            manifest.Files is not { Length: > 0 and <= 10000 } || manifest.Modules.Any(m => m is null || string.IsNullOrWhiteSpace(m.Name) || m.Payload is null || m.Payload.Length > 1024 * 1024 || !m.Supported || m.Field is not (2 or 4 or 5)) ||
            manifest.Modules.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() != manifest.Modules.Length ||
            manifest.Files.Any(f => f is null || string.IsNullOrWhiteSpace(f.Name)) || manifest.Files.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != manifest.Files.Length ||
            !manifest.Files.Any(f => f.Name == "info.xml"))
            throw new ProtocolException("Incomplete or unsupported Linux backup manifest.");
        foreach (var file in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (file.Name != RelativeName(file.Name)) throw new ProtocolException("Backup manifest paths must be relative.");
            string local = LocalPath(directory, file.Name);
            if (file.Size < 0 || file.Sha256 is not { Length: 64 } || !file.Sha256.All(Uri.IsHexDigit) || !File.Exists(local) ||
                new FileInfo(local).Length != file.Size || !Hash(local).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ProtocolException("Backup file is missing, truncated or has a SHA-256 mismatch.");
        }
        ValidateMetadata(directory);
        return manifest;
    }
}
