using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HiSuitePort.Core;

/// <summary>Settings dialog (mirrors the original setting.xml spirit):
/// verbose raw-frame logging toggle + where the exported log goes.</summary>
public sealed class SettingsDialog : Window
{
    public SettingsDialog()
    {
        Title = "Settings";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;

        var verbose = new CheckBox
        {
            Content = "Verbose logging (record raw frames in the log)",
            IsChecked = PortLog.VerboseEnabled,
        };
        verbose.IsCheckedChanged += (_, _) => PortLog.VerboseEnabled = verbose.IsChecked == true;

        var saveDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        var proxy = new TextBox { Text = FirmwareNetwork.ProxyUrl,
            Watermark = "http://127.0.0.1:7777" };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var save = new Button { Content = "Save proxy settings", Classes = { "primary" } };
        save.Click += (_, _) =>
        {
            try
            {
                FirmwareNetwork.Save(proxy.Text);
                status.Text = "Saved. New firmware requests use this proxy. Restart to apply to cached search sessions.";
            }
            catch (Exception e) { status.Text = e.Message; }
        };
        var clearCache = new Button { Content = "Clear downloaded firmware" };
        clearCache.Click += async (_, _) =>
        {
            try
            {
                long bytes = await HiSuitePort.App.ConnectionManager.Instance.ClearFirmwareCacheAsync();
                status.Text = $"Removed {bytes / (1024d * 1024 * 1024):0.00} GiB of downloaded firmware. Manifests retained.";
            }
            catch (Exception e) { status.Text = e.Message; }
        };
        var ok = new Button { Content = "Close", Classes = { "primary" } };
        ok.Click += (_, _) => Close();

        Content = new StackPanel
        {
            Margin = new(16),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "Settings", FontWeight = FontWeight.SemiBold, FontSize = 16 },
                new TextBlock { Text = "Firmware verification", FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = "Full SHA-256 read-back verification is always enabled. Every staged package is read back from the phone and hashed without creating a second local firmware copy. Clearing downloads does not disable verification.", TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "Firmware proxy", FontWeight = FontWeight.SemiBold },
                proxy,
                new TextBlock { Text = "Enter your HISuite-Proxy HTTP address, or leave blank for system proxy settings. HTTPS interception requires its certificate to be trusted by Linux.", TextWrapping = TextWrapping.Wrap },
                save,
                status,
                clearCache,
                verbose,
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Brushes.DimGray,
                    Text = "Verbose logging records every raw frame (hex, first 96 bytes) into the " +
                           "diagnostics log. Enable it, reproduce the problem, then open Diagnostics " +
                           "and press \"Save log file…\".",
                },
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Brushes.Gray,
                    Text = $"Log files are exported to: {saveDir}",
                },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { ok } },
            }
        };
    }
}
