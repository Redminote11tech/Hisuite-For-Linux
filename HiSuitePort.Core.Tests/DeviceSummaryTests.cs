namespace HiSuitePort.Core.Tests;

public class DeviceSummaryTests
{
    [Fact]
    public void UsesAgentCapacityFieldsWithoutTreatingField23AsStorage()
    {
        var summary = DeviceSummary.FromFields(new Dictionary<int, object>
        {
            [2] = "NAM-AL00", [8] = "build", [13] = "EmotionUI_12.0",
            [18] = "11", [23] = "not storage", [24] = "8 GB", [25] = "256 GB",
        });
        Assert.Equal("NAM-AL00", summary.Model);
        Assert.Equal("256 GB", summary.Storage);
        Assert.Equal("8 GB", summary.Ram);
        Assert.Equal("11", summary.AndroidVersion);
        Assert.Equal("EmotionUI_12.0", summary.Emui);
    }

    [Fact]
    public void MissingOrNonStringValuesRemainUnknown()
    {
        var summary = DeviceSummary.FromFields(new Dictionary<int, object> { [24] = 123L, [25] = "null" });
        Assert.Equal("", summary.Ram);
        Assert.Equal("", summary.Storage);
        Assert.All(summary.Details(), item => Assert.Equal("", item.Value));
    }
    [Fact]
    public void HarmonyBrandComesFromAgentFlagRatherThanChineseRegionOrEmuiCompatibilityProperty()
    {
        var fields = new Dictionary<int, object> { [2] = "NAM-AL00", [9] = "C00", [13] = "EmotionUI_12.0", [54] = "2.0.1", [56] = 1L };
        var harmony = DeviceSummary.FromFields(fields);
        Assert.Equal("HarmonyOS", harmony.OsName);
        Assert.Contains(harmony.Details(), d => d.Label == "HarmonyOS version" && d.Value == "2.0.1");
        fields.Remove(56); // Proto omits false flags. CN does not imply HarmonyOS.
        Assert.Equal("EMUI", DeviceSummary.FromFields(fields).OsName);
        fields[56] = "bad";
        Assert.False(DeviceSummary.FromFields(fields).IsHarmonyOs);
    }
}
