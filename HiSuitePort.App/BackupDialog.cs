using Avalonia.Controls;
using HiSuitePort.App.DuiLib;
using System.Xml.Linq;

namespace HiSuitePort.App;

/// <summary>Original backup selection shell, explicitly unavailable until the
/// complete native backup/restore lifecycle has been implemented.</summary>
public sealed class BackupDialog : StockDialog
{
    public BackupDialog() : base("backup.xml", 700, 560, root =>
    {
        foreach (var attribute in root.Descendants().Attributes("bkcolor").Where(a => a.Value.StartsWith("#0x"))) attribute.Value = attribute.Value[1..];
        foreach (var item in root.Descendants().Where(e => ((string?)e.Attribute("name"))?.EndsWith("_module_tip") == true))
        {
            item.SetAttributeValue("textcolor", "#ffc1c1c1");
            if (item.Name.LocalName == "Button") { item.SetAttributeValue("width", "72"); item.SetAttributeValue("endellipsis", "true"); }
        }
        SetText(root, "backup_avilable_space", "Backup is not available in this Linux build yet.");
        foreach (var item in root.Descendants().Where(e => ((string?)e.Attribute("name"))?.EndsWith("_module_count") == true))
        { item.SetAttributeValue("text", "—"); item.Attribute("textid")?.Remove(); }
        SetText(root, "backDirEdit", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "HiSuite", "backup"));
        SetText(root, "OKBtn", "Back Up");
        foreach (var item in root.Descendants().Where(e => e.Name.LocalName is "Button" or "CheckBox" or "Edit"))
        {
            if ((string?)item.Attribute("name") is "backup_minbtn" or "backup_closebtn") continue;
            item.SetAttributeValue("enabled", "false"); item.SetAttributeValue("selected", "false");
            item.SetAttributeValue("tooltip", "Backup is not available in this Linux build yet.");
        }
    })
    {
        Title = "Back Up";
        Renderer.Clicked += (name, _) =>
        {
            if (name == "backup_closebtn") Close();
            if (name == "backup_minbtn") WindowState = WindowState.Minimized;
        };
    }
}
