namespace HiSuitePort.App;

/// <summary>Shared access to the bundled original skin (DuiLib XMLs).</summary>
public static class SkinPages
{
    public static string Root => Path.Combine(
        AppContext.BaseDirectory, "Assets", "skin", "hisuite");
}
