namespace HiSuitePort.App;

/// <summary>Shared access to the bundled original skin (DuiLib XMLs).</summary>
public static class SkinPages
{
    public static Avalonia.Controls.Button Button(DuiLib.DuiRenderer renderer, string text, bool primary = false, double width = 160)
    {
        var xml = new System.Xml.Linq.XElement(renderer.NamedXml[primary ? "sys_up_btn" : "sys_iknow_btn"]);
        xml.SetAttributeValue("name", "extension_" + Guid.NewGuid().ToString("N"));
        xml.Attribute("textid")?.Remove();
        xml.SetAttributeValue("text", text);
        xml.SetAttributeValue("width", width);
        xml.SetAttributeValue("font", "3");
        if (primary) xml.SetAttributeValue("disabledimage", "file='common_btn_disable.png' corner='14,14,14,14'");
        var button = (Avalonia.Controls.Button)renderer.BuildElement(xml);
        button.Width = width; button.Height = 32;
        return button;
    }

    public static string Root => Path.Combine(
        AppContext.BaseDirectory, "Assets", "skin", "hisuite");
}
