using Avalonia.Controls;
using Avalonia.Layout;
using HiSuitePort.App;

public sealed class AboutDialog : StockDialog
{
    public AboutDialog() : base("About.xml", 660, 520, root =>
    {
        foreach (var e in root.Descendants().Where(e => (string?)e.Attribute("textid") == "IDS_ABOUT_HUAWEIMOBILEASSISTANT"))
        { e.Attribute("textid")?.Remove(); e.SetAttributeValue("text", "Hisuite-For-Linux"); }
        SetText(root, "HiSuiteShownVersion", "1.0.0 · Unofficial Linux implementation");
        SetText(root, "Copyright_About_Label", "Made by RedmiNote11Tech");
        SetText(root, "OfficialWebSite_About", "RedmiNote11Tech on GitHub");
        SetText(root, "OfficialWebSiteBBS_About", "MIT license");
        SetText(root, "open_source_license", "MIT · Original project source");
        SetText(root, "User_About", "Artwork © Huawei");
    })
    {
        Title = "About Hisuite-For-Linux";
        Renderer.Clicked += async (name, _) =>
        {
            if (name == "OfficialWebSite_About")
                await Launcher.LaunchUriAsync(new Uri("https://github.com/RedmiNote11Tech"));
            else if (name == "OfficialWebSiteBBS_About")
            {
                string path = Path.Combine(AppContext.BaseDirectory, "LICENSE");
                string notices = Path.Combine(AppContext.BaseDirectory, "THIRD_PARTY_NOTICES");
                var text = (File.Exists(path) ? File.ReadAllText(path) : "MIT license — project source only.") + "\n\n" +
                    (File.Exists(notices) ? File.ReadAllText(notices) : "Original Huawei assets retain their own rights.");
                var close = new Button { Content = "Close", HorizontalAlignment = HorizontalAlignment.Right };
                var dialog = new Window { Title = "License and third-party notices", Width = 640, Height = 480 };
                close.Click += (_, _) => dialog.Close();
                var panel = new DockPanel { Margin = new(16) };
                DockPanel.SetDock(close, Dock.Bottom); panel.Children.Add(close);
                panel.Children.Add(new ScrollViewer { Content = new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap } });
                dialog.Content = panel; await dialog.ShowDialog(this);
            }
        };
    }
}
