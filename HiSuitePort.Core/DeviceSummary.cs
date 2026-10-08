namespace HiSuitePort.Core;

/// <summary>Verified string fields from i0/s4.java and the cmd-205 producer
/// com/huawei/hisuite/k.java. Capacity strings are already localized by Android;
/// they are not byte counts and must not be used to invent utilization values.</summary>
public sealed record DeviceSummary(string Model, string Brand, string Manufacturer,
    string Platform, string AndroidSdk, string Build, string CustC, string CustD,
    string CustId, string OperatorId, string Emui, string AndroidVersion,
    string Ram, string Storage, string UsbConfiguration)
{
    public bool IsHarmonyOs { get; init; }
    public string HarmonyVersion { get; init; } = "";
    public string OsName => IsHarmonyOs ? "HarmonyOS" : "EMUI";

    public static DeviceSummary FromFields(IReadOnlyDictionary<int, object> fields)
    {
        string Text(int field) => fields.TryGetValue(field, out var value) && value is string text
            && text != "null" ? text.Trim() : "";
        return new(Text(2), Text(3), Text(4), Text(5), Text(6), Text(8), Text(9),
            Text(10), Text(11), Text(12), Text(13), Text(18), Text(24), Text(25), Text(28))
        { IsHarmonyOs = fields.TryGetValue(56, out var harmony) && harmony is true or 1L or 1 or 1UL or 1U,
          HarmonyVersion = Text(54) };
    }

    public IEnumerable<(string Label, string Value)> Details()
    {
        yield return ("Model", Model);
        yield return ("Manufacturer", Manufacturer);
        yield return ("Brand", Brand);
        yield return ("Android version", AndroidVersion);
        yield return ($"{OsName} version", IsHarmonyOs ? HarmonyVersion : Emui);
        yield return ("Build number", Build);
        yield return ("RAM", Ram);
        yield return ("Storage capacity", Storage);
        yield return ("Platform", Platform);
        yield return ("Android SDK", AndroidSdk);
        yield return ("CUST C version", CustC);
        yield return ("CUST D version", CustD);
        yield return ("CUST ID", CustId);
        yield return ("Operator ID", OperatorId);
        yield return ("USB configuration", UsbConfiguration);
    }
}
