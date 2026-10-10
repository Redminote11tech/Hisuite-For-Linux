using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;
using System.Xml.Linq;

namespace HiSuitePort.App;

internal static class BackupUi
{
    internal static string Category(BackupModule module) => module.Field == 5 ? "app" : module.Name switch
    {
        "contact" => "contact", "sms" => "sms", "calllog" => "calllog", "calendar" => "calendar",
        "Memo" => "note", "soundrecorder" or "callRecorder" => "recording",
        "hwKeyChain" => "keychain", _ => "system"
    };
    internal static string Label(BackupModule module) => module.Name switch
    {
        "clock" => "Clock and alarms", "setting" => "System settings", "contact" => "Contacts",
        "sms" => "Messages", "calllog" => "Call log", "calendar" => "Calendar", "Memo" => "Notes",
        "soundrecorder" => "Recordings", "callRecorder" => "Call recordings", "hwKeyChain" => "Password safe",
        _ => module.Name
    };
    internal static string Size(long bytes) => bytes >= 1024L * 1024 * 1024 ? $"{bytes / (1024d * 1024 * 1024):F2} GB"
        : bytes >= 1024 * 1024 ? $"{bytes / (1024d * 1024):F1} MB" : $"{Math.Max(0, bytes) / 1024d:F1} KB";
    internal static void Normalize(XElement root)
    {
        foreach (var a in root.Descendants().Attributes("bkcolor").Where(a => a.Value.StartsWith("#0x"))) a.Value = a.Value[1..];
    }
    internal static Button Button(DuiRenderer renderer, string name, string text)
    {
        var xml = new XElement("Button", new XAttribute("name", name), new XAttribute("text", text),
            new XAttribute("width", "135"), new XAttribute("height", "32"), new XAttribute("font", "23"),
            new XAttribute("normalimage", "file='common_btn_normal.png' corner='14,14,14,14'"),
            new XAttribute("hotimage", "file='common_btn_hover.png' corner='14,14,14,14'"),
            new XAttribute("pushedimage", "file='common_btn_press.png' corner='14,14,14,14'"),
            new XAttribute("disabledimage", "file='common_btn_disable.png' corner='14,14,14,14'"));
        var button = (Button)renderer.BuildElement(xml); button.Width = 135; button.Height = 32; return button;
    }
    internal static CheckBox Choice(DuiRenderer renderer, string name, string text, bool selected)
    {
        var xml = new XElement("CheckBox", new XAttribute("name", name), new XAttribute("text", text),
            new XAttribute("selected", selected ? "true" : "false"), new XAttribute("font", "3"),
            new XAttribute("normalimage", "file='mul_uncheck.png'"), new XAttribute("selectedimage", "file='mul_check.png'"));
        var choice = (CheckBox)renderer.BuildElement(xml);
        choice.Height = 42; choice.HorizontalAlignment = HorizontalAlignment.Stretch;
        return choice;
    }
}

internal sealed class BackupSelectionDialog : StockDialog
{
    internal BackupSelectionDialog(BackupModule[] modules, HashSet<string> selected, Action changed)
        : base("messagebox.xml", 460, 490, root =>
        {
            BackupUi.Normalize(root);
            var body = root.Descendants().First(e => (string?)e.Attribute("name") == "msg_layout").Parent!;
            body.RemoveNodes(); body.Add(new XElement("VerticalLayout", new XAttribute("name", "selection_body")));
            SetText(root, "msgcaption", "Select backup items");
        })
    {
        var rows = new StackPanel { Margin = new(24, 6), Spacing = 0 };
        foreach (var module in modules)
        {
            var choice = BackupUi.Choice(Renderer, "select_" + module.Name,
                BackupUi.Label(module) + " · " + BackupUi.Size(module.Size), selected.Contains(module.Name));
            choice.IsEnabled = module.Supported;
            ToolTip.SetTip(choice, module.Supported ? module.Name : "Not supported by the phone's backup service.");
            choice.IsCheckedChanged += (_, _) => { if (choice.IsChecked == true) selected.Add(module.Name); else selected.Remove(module.Name); changed(); };
            rows.Children.Add(choice);
        }
        var done = BackupUi.Button(Renderer, "done", "Done"); done.Click += (_, _) => Close();
        var layout = new Grid { RowDefinitions = new("*,60") };
        layout.Children.Add(new ScrollViewer { Content = rows });
        var footer = new Border { Child = done, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(footer, 1); layout.Children.Add(footer);
        DuiRenderer.Fill(Renderer.Named["selection_body"], layout);
    }
}

internal sealed class BackupPasswordDialog : StockDialog
{
    private readonly TextBox _password = new() { PasswordChar = '●', Watermark = "Password", Height = 32 };
    private readonly TextBox _confirm = new() { PasswordChar = '●', Watermark = "Confirm password", Height = 32 };
    private readonly TextBox _hint = new() { Watermark = "Password hint (optional)", Height = 32 };
    internal BackupPasswordDialog(bool restore) : base("messagebox.xml", 440, restore ? 310 : 420, root =>
    {
        BackupUi.Normalize(root);
        var body = root.Descendants().First(e => (string?)e.Attribute("name") == "msg_layout").Parent!;
        body.RemoveNodes(); body.Add(new XElement("VerticalLayout", new XAttribute("name", "password_body")));
        SetText(root, "msgcaption", restore ? "Restore backup" : "Encrypt backup");
    })
    {
        var status = new TextBlock { Foreground = Brushes.DarkRed, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var panel = new StackPanel { Margin = new(32, 24), Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = restore ? "Restore will replace the selected phone data.\nEnter the password used to create this backup."
            : "Use 8–32 characters with uppercase, lowercase and a number. Keep this password: it cannot be recovered.", TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        panel.Children.Add(_password);
        if (!restore) { panel.Children.Add(_confirm); panel.Children.Add(_hint); }
        panel.Children.Add(status);
        var accept = BackupUi.Button(Renderer, "accept_password", restore ? "Restore" : "Back Up");
        accept.HorizontalAlignment = HorizontalAlignment.Center;
        accept.Click += (_, _) =>
        {
            string password = _password.Text ?? "";
            if (password.Length is < 8 or > 32 || !password.Any(char.IsUpper) || !password.Any(char.IsLower) || !password.Any(char.IsDigit))
            { status.Text = "Use 8–32 characters, including uppercase, lowercase and a number."; return; }
            if (!restore && password != _confirm.Text) { status.Text = "Passwords do not match."; return; }
            Close((password, _hint.Text ?? ""));
        };
        panel.Children.Add(accept);
        DuiRenderer.Fill(Renderer.Named["password_body"], panel);
        Closed += (_, _) => { _password.Text = ""; _confirm.Text = ""; _hint.Text = ""; };
    }
}
