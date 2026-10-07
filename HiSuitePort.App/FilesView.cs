using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;

namespace HiSuitePort.App;

/// <summary>Files — rendered from the ORIGINAL filemanager.xml skin chrome;
/// the functional push/pull panel lives in the skin's page switch slot.</summary>
public sealed class FilesView : UserControl
{
    private readonly DuiRenderer _r = new(SkinPages.Root);

    public FilesView()
    {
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
                    new TextBlock
                    {
                        Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap,
                        Text = "Writable paths on the device (agent allow-list, l.h canonical check):\n" +
                               "/data/update/cloud_rom/  ·  /storage/emulated/0/  ·  $updateDir/HiSuiteOUC"
                    }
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
        var local = new TextBox { Watermark = "local file", MinWidth = 420 };
        var remote = new TextBox { Text = "/data/update/cloud_rom/", MinWidth = 420 };
        var browse = new Button { Content = "Browse…", Padding = new(10, 8) };
        var push = new Button { Content = "Push", Classes = { "primary" } };
        var progress = new ProgressBar { MinHeight = 6, Width = 280 };
        var status = new TextBlock { Foreground = Brushes.Gray };

        browse.Click += async (_, _) =>
        {
            try
            {
                var files = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(
                    new FilePickerOpenOptions { AllowMultiple = false, Title = "Choose file to push" });
                if (files.Count > 0) local.Text = files[0].TryGetLocalPath();
            }
            catch { /* headless / unsupported */ }
        };

        push.Click += async (_, _) =>
        {
            push.IsEnabled = false;
            try
            {
                await ConnectionManager.Instance.PushAsync(local.Text?.Trim() ?? "",
                    ResolveRemote(local.Text, remote.Text),
                    (done, total) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        progress.IsIndeterminate = total <= 0;
                        progress.Maximum = total > 0 ? total : 1;
                        progress.Value = done;
                        status.Text = $"{done}/{total} bytes";
                    }));
                status.Text = "File copied to device";
            }
            catch (Exception e) { status.Text = $"failed: {e.Message}"; }
            finally { push.IsEnabled = true; }
        };

        return new Border
        {
            Classes = { "card" },
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Push to device", FontWeight = FontWeight.SemiBold },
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
        var remote = new TextBox { Watermark = "remote path on device", MinWidth = 420 };
        var local = new TextBox { Watermark = "local destination file", MinWidth = 420 };
        var pull = new Button { Content = "Pull", Classes = { "primary" } };
        var progress = new ProgressBar { MinHeight = 6, Width = 280 };
        var status = new TextBlock { Foreground = Brushes.Gray };

        pull.Click += async (_, _) =>
        {
            pull.IsEnabled = false;
            try
            {
                await ConnectionManager.Instance.PullAsync(remote.Text?.Trim() ?? "",
                    local.Text?.Trim() ?? "",
                    (done, total) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        progress.IsIndeterminate = total <= 0;
                        progress.Maximum = total > 0 ? total : 1;
                        progress.Value = done;
                        status.Text = $"{done}/{total} bytes";
                    }));
                status.Text = "pulled ✓";
            }
            catch (Exception e) { status.Text = $"failed: {e.Message}"; }
            finally { pull.IsEnabled = true; }
        };

        return new Border
        {
            Classes = { "card" },
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Pull from device", FontWeight = FontWeight.SemiBold },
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
