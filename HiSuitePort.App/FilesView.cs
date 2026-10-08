using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using HiSuitePort.Core;
using Avalonia.Layout;
using Avalonia.Media;
using HiSuitePort.App.DuiLib;

namespace HiSuitePort.App;

/// <summary>The original File Manager shell. Directory browsing remains unavailable;
/// the existing exact-path transfers are an explicit Linux extension.</summary>
public sealed class FilesView : UserControl
{
    private readonly DuiRenderer _renderer = new(SkinPages.Root);
    public FilesView()
    {
        var skin = _renderer.LoadDocument("filemanager.xml", root =>
        {
            var tabs = root.Descendants().First(e => (string?)e.Attribute("name") == "file_manager_switch");
            foreach (var extra in tabs.Elements().Skip(1).ToList()) extra.Remove();
            foreach (var e in root.Descendants().Where(e => (string?)e.Attribute("bkcolor") == "#FF3300"))
                e.SetAttributeValue("bkcolor", "0xffffffff");
        });
        var listing = new Grid { RowDefinitions = new RowDefinitions("38,*") };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), Background = new SolidColorBrush(Color.Parse("#F2F2F2")) };
        int column = 0;
        foreach (string label in new[] { "Name", "Type", "Date modified", "Size" })
        {
            var text = new TextBlock { Text = label, FontSize = 14, Foreground = Brushes.Gray,
                Margin = new(20, 9, 0, 0) };
            Grid.SetColumn(text, column++); header.Children.Add(text);
        }
        listing.Children.Add(header);
        var explanation = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Spacing = 12, MaxWidth = 430, Children =
            {
                new TextBlock { Text = "Folder browsing is not available yet", FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = "You can import or export a file using its exact path with Manual transfer.",
                    TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, TextAlignment = TextAlignment.Center }
            } };
        Grid.SetRow(explanation, 1); listing.Children.Add(explanation);
        DuiRenderer.Fill(_renderer.Named["file_storein_list"], listing);
        DuiRenderer.Fill(_renderer.Named["file_storein_path_layout"], new TextBlock { Text = "Internal storage", FontSize = 12 });
        foreach (var pair in _renderer.Named.Where(p => p.Value is Button or TextBox))
        {
            pair.Value.IsEnabled = false;
            ToolTip.SetTip(pair.Value, "Folder browsing is not implemented in this Linux version.");
        }
        if (_renderer.Named["file_storein_progress"] is Control storage) storage.IsVisible = false;
        var manual = new Button { Content = "Manual transfer…", FontSize = 12, Background = Brushes.Transparent,
            Foreground = new SolidColorBrush(Color.Parse("#007DFF")), HorizontalAlignment = HorizontalAlignment.Left, Padding = new(8, 0) };
        ToolTip.SetTip(manual, "Linux extension: transfer a file by its exact phone path.");
        manual.Click += (_, _) => { if (TopLevel.GetTopLevel(this) is Window owner) new FileTransferDialog().Show(owner); };
        DuiRenderer.Fill(_renderer.Named["file_storein_layout"], manual);
        Content = skin;
    }
}

internal sealed class FileTransferDialog : StockDialog
{
    public FileTransferDialog() : base("setting.xml", 700, 500, root =>
    {
        var header = root.Descendants("Text").First(); header.Attribute("textid")?.Remove(); header.SetAttributeValue("text", "Manual file transfer · Linux");
        var sidebar = root.Descendants("Option").First().Parent!; sidebar.SetAttributeValue("visible", "false");
        sidebar.ElementsAfterSelf().First().SetAttributeValue("visible", "false");
    })
    {
        Title = "Manual file transfer";
        Renderer.Clicked += (name, _) => { if (name == "OK") Close(); };
        // Keep the original dialog border/header; replace its settings content.
        if (Renderer.Named.GetValueOrDefault("tabs") is Control slot)
            DuiRenderer.Fill(slot, new ManualTransferView());
        else Content = new ManualTransferView();
    }
}
internal sealed class ManualTransferView : UserControl
{
    private readonly DuiRenderer _r = new(SkinPages.Root);
    private Button ActionButton(string text)
    {
        var xml = new XElement(_r.NamedXml["OK"]); xml.SetAttributeValue("name", "manual_" + text);
        xml.Attribute("textid")?.Remove(); xml.SetAttributeValue("text", text); xml.SetAttributeValue("width", "120");
        var button = (Button)_r.BuildElement(xml); button.Width = 120; button.Height = 32; return button;
    }

    public ManualTransferView()
    {
        _r.LoadDocument("setting.xml");
        var functional = new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 12,
                Margin = new(24, 16),
                Children =
                {
                    BuildPushCard(),
                    BuildPullCard(),
                    new TextBlock { Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Text = "Choose an exact phone path. File transfers require a connected phone." }
                }
            }
        };
        Content = functional;
    }

    private static string ResolveRemote(string? local, string? remote)
    {
        string path = remote?.Trim() ?? "";
        return path.EndsWith('/') ? path + Path.GetFileName(local?.Trim()) : path;
    }

    private Control BuildPushCard()
    {
        var local = new TextBox { Watermark = "local file", MinWidth = 300 };
        var remote = new TextBox { Text = "/storage/emulated/0/Download/", MinWidth = 300 };
        var browse = ActionButton("Browse…");
        var push = ActionButton("Import");
        var progress = new ProgressBar { MinHeight = 6, Width = 280 };
        var status = new TextBlock { Foreground = Brushes.Gray };

        browse.Click += async (_, _) =>
        {
            try
            {
                var files = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(
                    new FilePickerOpenOptions { AllowMultiple = false, Title = "Import file" });
                if (files.Count > 0) local.Text = files[0].TryGetLocalPath();
            }
            catch { /* headless / unsupported */ }
        };

        push.Click += async (_, _) =>
        {
            push.IsEnabled = false;
            int version = ConnectionManager.Instance.ConnectionVersion;
            var notifications = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await ConnectionManager.Instance.PushAsync(local.Text?.Trim() ?? "",
                    ResolveRemote(local.Text, remote.Text),
                    (done, total) =>
                    {
                        if (done < total && notifications.ElapsedMilliseconds < 100) return;
                        notifications.Restart();
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                        if (ConnectionManager.Instance.ConnectionVersion != version) return;
                        progress.IsIndeterminate = total <= 0;
                        progress.Maximum = total > 0 ? total : 1;
                        progress.Value = done;
                        status.Text = $"{done}/{total} bytes";
                        });
                    }, version);
                if (ConnectionManager.Instance.ConnectionVersion == version) status.Text = "File copied to device";
            }
            catch (Exception e) { status.Text = $"failed: {e.Message}"; }
            finally { push.IsEnabled = true; }
        };

        return new Border
        {
            Padding = new(0, 10),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Import to phone", FontWeight = FontWeight.SemiBold },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                        Children = { local, browse } },
                    remote,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                        Children = { push, progress } },
                    status,
                }
            }
        };
    }

    private Control BuildPullCard()
    {
        var remote = new TextBox { Watermark = "remote path on device", MinWidth = 300 };
        var local = new TextBox { Watermark = "local destination file", MinWidth = 300 };
        var pull = ActionButton("Export");
        var progress = new ProgressBar { MinHeight = 6, Width = 280 };
        var status = new TextBlock { Foreground = Brushes.Gray };

        pull.Click += async (_, _) =>
        {
            pull.IsEnabled = false;
            int version = ConnectionManager.Instance.ConnectionVersion;
            var notifications = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await ConnectionManager.Instance.PullAsync(remote.Text?.Trim() ?? "",
                    local.Text?.Trim() ?? "",
                    (done, total) =>
                    {
                        if (done < total && notifications.ElapsedMilliseconds < 100) return;
                        notifications.Restart();
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                        if (ConnectionManager.Instance.ConnectionVersion != version) return;
                        progress.IsIndeterminate = total <= 0;
                        progress.Maximum = total > 0 ? total : 1;
                        progress.Value = done;
                        status.Text = $"{done}/{total} bytes";
                        });
                    }, version);
                if (ConnectionManager.Instance.ConnectionVersion == version) status.Text = "File saved to computer";
            }
            catch (Exception e) { status.Text = $"failed: {e.Message}"; }
            finally { pull.IsEnabled = true; }
        };

        return new Border
        {
            Padding = new(0, 10),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Export to computer", FontWeight = FontWeight.SemiBold },
                    remote,
                    local,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                        Children = { pull, progress } },
                    status,
                }
            }
        };
    }
}
