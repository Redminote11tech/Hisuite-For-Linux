namespace HiSuitePort.Core;

public static class DeviceProperties
{
    /// <summary>Stock HiSuite 0x6c5b40/0x6c6130 prefers internal .real versions
    /// and falls back to display versions only when the internal value is empty.</summary>
    public static OtaInstalledVersions GetOtaInstalledVersions(this Session session)
    {
        const string prefix = "ro.comp.hl.product_";
        string[] names = [prefix + "base_version", prefix + "cust_version", prefix + "preload_version",
            prefix + "base_version.real", prefix + "cust_version.real", prefix + "preload_version.real"];
        var properties = session.GetSystemProperties(names);
        string Preferred(int i) => properties[names[i + 3]].Length > 0
            ? properties[names[i + 3]] : properties[names[i]];
        return new(Preferred(0), Preferred(1), Preferred(2));
    }

    /// <summary>Read Android properties through the authenticated agent (cmd57/58).
    /// i0.z5 sends repeated names in field2; i0.v0(2) returns values in field2
    /// and echoed names in field3. Empty values are valid and preserve alignment.</summary>
    public static IReadOnlyDictionary<string, string> GetSystemProperties(
        this Session session, params string[] names)
    {
        if (names.Length == 0 || names.Any(string.IsNullOrWhiteSpace) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new ArgumentException("Supply distinct, nonempty property names.", nameof(names));
        var parts = new List<byte[]> { PbWriter.Varint(1, 57) };
        parts.AddRange(names.Select(name => PbWriter.String(2, name)));
        var reply = session.Request(57, PbWriter.Concat(parts.ToArray()), expect: 58);
        return Decode(reply.Body, names);
    }

    internal static IReadOnlyDictionary<string, string> Decode(byte[] body, string[] names)
    {
        var values = new List<string>();
        var echoedNames = new List<string>();
        var reader = new PbReader(body);
        while (reader.Next())
        {
            if (reader.FieldNumber is 2 or 3)
            {
                if (reader.WireType != 2)
                    throw new ProtocolException("Invalid property response field type.");
                (reader.FieldNumber == 2 ? values : echoedNames).Add(reader.ReadString());
            }
            else reader.Skip();
        }
        if (values.Count != names.Length || !echoedNames.SequenceEqual(names, StringComparer.Ordinal))
            throw new ProtocolException("Property response does not match the requested names.");
        return names.Select((name, i) => (name, value: values[i]))
            .ToDictionary(p => p.name, p => p.value, StringComparer.Ordinal);
    }
}

public sealed record OtaInstalledVersions(string Base, string Cust, string Preload);
