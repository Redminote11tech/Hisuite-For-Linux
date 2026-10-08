using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HiSuitePort.App;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;
using System.Xml.Linq;

/// <summary>The shipped setting.xml layout; firmware verification is a Linux extension.</summary>
public sealed class SettingsDialog : StockDialog
{
    private PortSettings _settings = PortSettings.Load();
    private readonly CheckBox _readBack = new() { Content = "Full read-back verification over USB" };
    private readonly CheckBox _verbose = new() { Content = "Verbose diagnostic logging" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    public SettingsDialog() : base("setting.xml", 700, 500, root =>
    {
        var firmware = root.Descendants().First(e => (string?)e.Attribute("name") == "upgrade_firmware_setting");
        firmware.SetAttributeValue("visible", "true");
        SetText(root, "upgrade_firmware_setting", "Firmware");
        foreach (var e in root.Descendants().Where(e => new[] { "autolaunch", "autolaunchBtn", "mintotray", "mintotrayBtn", "playsound", "playsoundBtn", "exit", "exitBtn" }.Contains((string?)e.Attribute("name"))))
        { e.SetAttributeValue("enabled", "false"); e.SetAttributeValue("selected", "false"); e.SetAttributeValue("tooltip", "Not implemented in this Linux build"); }
        root.Descendants().First(e => (string?)e.Attribute("name") == "exit").SetAttributeValue("selected", "true");
        SetText(root, "connect_wizard_otherways_btn", "Connect using USB on the Home page.");
        SetText(root, "connect_faq_btn", "Hisuite-For-Linux · Linux implementation of the original layouts");
    })
    {
        Title = "Settings";
        _readBack.IsChecked = _settings.FullReadBackVerification;
        _verbose.IsChecked = PortLog.VerboseEnabled;
        if (Renderer.Named.GetValueOrDefault("backup_setting") is Control backup)
        { backup.IsEnabled = false; ToolTip.SetTip(backup, "HiSuite backup is not implemented yet."); }
        _readBack.Margin = new(0, 12, 0, 0);
        var clear = new Button { Content = "Clear downloaded firmware", Margin = new(0, 10, 0, 0) };
        clear.Click += async (_, _) =>
        {
            clear.IsEnabled = false;
            try { long bytes = await ConnectionManager.Instance.ClearFirmwareCacheAsync(); _status.Text = $"Removed {bytes / (1024d * 1024 * 1024):0.00} GiB from the desktop cache."; }
            catch (Exception e) { _status.Text = e.Message; }
            finally { clear.IsEnabled = true; }
        };
        var firmwarePanel = new StackPanel { Margin = new(30), Spacing = 12, Children =
        {
            new TextBlock { Text = "Firmware verification", FontSize = 14, Foreground = Brushes.Black },
            new TextBlock { Text = "By default, the phone computes SHA-256 and returns the digest. ADB hashing is tried if the agent cannot access the file. Missing hashes or mismatches block installation.", TextWrapping = TextWrapping.Wrap },
            _readBack,
            new TextBlock { Text = "Full read-back transfers every staged byte back to the computer and hashes it as a stream. It needs no second firmware-sized local file, but adds a full USB transfer.", TextWrapping = TextWrapping.Wrap },
            clear, _verbose, _status,
        } };
        Renderer.Clicked += (name, _) =>
        {
            if (name == "OK")
            {
                try { (_settings with { FullReadBackVerification = _readBack.IsChecked == true }).Save(); PortLog.VerboseEnabled = _verbose.IsChecked == true; Close(); }
                catch (Exception e) { _status.Text = e.Message; SelectFirmware(); }
            }
            else if (name == "regular_setting") SelectPage(0, name);
            else if (name == "screenshot_setting") SelectScreenshot();
            else if (name == "upgrade_firmware_setting") SelectFirmware();
        };
        void SelectFirmware() { DuiRenderer.Fill(Renderer.Named["tabs"], firmwarePanel); SelectOption("upgrade_firmware_setting"); }
        void SelectScreenshot()
        {
            SelectPage(2, "screenshot_setting");
            if (Renderer.Named.GetValueOrDefault("shotDir") is TextBox dir)
                dir.Text = _settings.ScreenshotDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "HiSuite");
        }
        Renderer.Clicked += async (name, _) =>
        {
            if (name == "shotDirEditBtn")
            {
                var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Screenshot directory" });
                if (folders.Count > 0 && Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(folders[0]) is string dir)
                { _settings = _settings with { ScreenshotDirectory = dir }; if (Renderer.Named["shotDir"] is TextBox edit) edit.Text = dir; }
            }
            else if (name == "shotDirOpenBtn")
            {
                string dir = _settings.ScreenshotDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "HiSuite");
                if (Directory.Exists(dir)) await Launcher.LaunchUriAsync(new Uri(dir));
            }
        };
        SelectOption("regular_setting");
    }
    private void SelectPage(int index, string name)
    {
        var page = new XElement(Renderer.NamedXml["tabs"].Elements().ElementAt(index));
        DuiRenderer.Fill(Renderer.Named["tabs"], Renderer.BuildElement(page));
        SelectOption(name);
    }
    private void SelectOption(string selected)
    {
        foreach (string name in new[] { "regular_setting", "screenshot_setting", "upgrade_firmware_setting" })
            if (Renderer.Named.GetValueOrDefault(name) is Button button)
            { button.Foreground = name == selected ? new SolidColorBrush(Color.Parse("#007DFF")) : Brushes.DimGray; button.Background = name == selected ? Brushes.White : Brushes.Transparent;
              if (button.Content is Panel panel)
                  foreach (var text in panel.Children.OfType<TextBlock>()) text.Foreground = button.Foreground; }
    }
}
