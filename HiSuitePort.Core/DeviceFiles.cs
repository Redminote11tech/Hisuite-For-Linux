using System.Text;

namespace HiSuitePort.Core;

public sealed record DeviceFileEntry(string Name, bool IsDirectory, bool IsHidden, bool IsWritable, long Modified, long Size);

/// <summary>Native file manager messages from FileRequestHandler e.java and i0/a2,y1,z1,r3,s3,j1,l0,a5.</summary>
public static class DeviceFiles
{
    public const string StorageRoot = "/storage/emulated/0";
    public static string ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || path.Contains('\\') ||
            !(path == StorageRoot || path.StartsWith(StorageRoot + "/", StringComparison.Ordinal)) ||
            path.Split('/').Any(part => part is "." or ".."))
            throw new ArgumentException("Choose a path inside the phone's internal shared storage.", nameof(path));
        return path.TrimEnd('/');
    }
    public static string ChildPath(string directory, string name)
    {
        ValidatePath(directory);
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', '\0']) >= 0)
            throw new ProtocolException("The phone returned an unsafe file name.");
        return ValidatePath(directory.TrimEnd('/') + "/" + name);
    }
    internal static DeviceFileEntry Parse(byte[] body)
    {
        string name = Encoding.UTF8.GetString(PbReader.GetBytes(body, 2) ?? []);
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', '\0']) >= 0)
            throw new ProtocolException("The phone returned an unsafe file name.");
        long size = PbReader.GetVarint(body, 7), modified = PbReader.GetVarint(body, 6);
        if (size < 0 || modified < 0) throw new ProtocolException("The phone returned invalid file metadata.");
        return new(name, PbReader.GetVarint(body, 3) == 1, PbReader.GetVarint(body, 4) == 1,
            PbReader.GetVarint(body, 5) == 1, modified, size);
    }
    public static IReadOnlyList<DeviceFileEntry> ListFiles(this Session session, string directory)
    {
        var reply = session.Request(551, PbWriter.Concat(PbWriter.Varint(1, 551), PbWriter.String(2, ValidatePath(directory))), expect: 552);
        long status = PbReader.GetVarint(reply.Body, 3);
        if (status != 0) throw new ProtocolException($"The phone cannot list this folder (status {status}). Check file access permissions on the phone.");
        var entries = new List<DeviceFileEntry>(); var reader = new PbReader(reply.Body);
        while (reader.Next())
        {
            if (reader.FieldNumber == 2 && reader.WireType == 2) entries.Add(Parse(reader.ReadBytes())); else reader.Skip();
            if (entries.Count > 100_000) throw new ProtocolException("The folder contains too many entries.");
        }
        if (entries.Select(e => e.Name).Distinct(StringComparer.Ordinal).Count() != entries.Count)
            throw new ProtocolException("The phone returned duplicate file names.");
        return entries;
    }
    public static void CreateFolder(this Session session, string path)
    {
        var reply = session.Request(553, PbWriter.Concat(PbWriter.Varint(1, 553), PbWriter.String(2, ValidatePath(path))), expect: 554);
        // Creation status0 differs from rename/delete's status1. Missing field defaults to0 in i0/s3.
        if (PbReader.GetVarint(reply.Body, 2) != 0) throw new ProtocolException("The phone could not create the folder; it may already exist.");
    }
    public static void RenameFile(this Session session, string path, string target)
    {
        ValidatePath(path); ValidatePath(target);
        if (path == StorageRoot || target == StorageRoot) throw new ArgumentException("The storage root cannot be renamed.");
        var reply = session.Request(557, PbWriter.Concat(PbWriter.Varint(1, 557), PbWriter.String(2, path), PbWriter.String(3, target)), expect: 558);
        if (PbReader.GetVarint(reply.Body, 2, 1) != 1) throw new ProtocolException("The phone could not rename this item. Existing destinations are not overwritten.");
    }
    public static void DeleteFile(this Session session, string path)
    {
        ValidatePath(path); if (path == StorageRoot) throw new ArgumentException("The storage root cannot be deleted.");
        var reply = session.Request(46, PbWriter.Concat(PbWriter.Varint(1, 46), PbWriter.String(2, path)), expect: 47);
        if (PbReader.GetVarint(reply.Body, 2, 1) != 1) throw new ProtocolException("The phone could not delete every requested item.");
    }
}
