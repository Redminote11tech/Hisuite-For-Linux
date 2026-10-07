using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;

namespace HiSuitePort.App;

/// <summary>Messages — rendered from the ORIGINAL sms.xml skin: the skin's own
/// search edit and conversation list area carry the functional content; the
/// skin's toolbar buttons (refresh/delete) are wired where supported.</summary>
public sealed class MessagesView : ListPage
{
    private readonly DuiRenderer _r = new(SkinPages.Root);
    private List<SmsEntry> _all = new();
    private readonly Button _refresh = new() { Content = "Refresh", Classes = { "primary" } };

    public MessagesView()
    {
        _refresh.Click += async (_, _) => await Load();

        Content = BuildShell("Messages", _refresh);
    }

    private async System.Threading.Tasks.Task Load()
    {
        if (!_refresh.IsEnabled) return;
        int version = CurrentVersion;
        Status("loading SMS (cmd 422) — the phone will prompt for permissions…");
        _refresh.IsEnabled = false;
        try
        {
            var items = await ConnectionManager.Instance.GetSmsAsync();
            if (!IsCurrent(version)) return;
            _all = items;
            LoadedConnectionVersion = version;
            Status($"{_all.Count} messages");
            Render();
        }
        catch (Exception e) { Status($"failed: {e.Message}"); }
        finally { _refresh.IsEnabled = true; }
    }

    private void Render()
    {
        Rows.Children.Clear();
        string filter = Search.Text?.Trim() ?? "";
        foreach (var m in _all.OrderByDescending(m => m.Date))
        {
            if (filter.Length > 0 &&
                !(m.Address.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                  m.Body.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                continue;
            Rows.Children.Add(Row(
                Cell(DateTimeOffset.FromUnixTimeMilliseconds(m.Date).LocalDateTime
                    .ToString("yyyy-MM-dd HH:mm"), 150),
                Cell(m.Address, 160, bold: true),
                Cell(m.Body, 480),
                Cell(m.SmsType == 1 ? "inbox" : m.SmsType == 2 ? "sent" : "other", 60)));
        }
    }

    protected override void ResetDeviceData() => _all.Clear();

    protected override void ApplyFilter() => Render();
}

public sealed class AppsView : ListPage
{
    private List<AppEntry> _all = new();
    private readonly Button _refresh = new() { Content = "Refresh", Classes = { "primary" } };
    private readonly Button _install = new() { Content = "Install APK…" };
    private readonly Button _uninstall = new() { Content = "Uninstall selected" };

    public AppsView()
    {
        _refresh.Click += async (_, _) => await Load();
        _install.Click += async (_, _) => await Install();
        _uninstall.Click += async (_, _) => await Uninstall();
        Content = BuildShell("Apps", _refresh, _install, _uninstall);
    }

    private async System.Threading.Tasks.Task Install()
    {
        int version = CurrentVersion;
        try
        {
            var files = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions { AllowMultiple = false, Title = "Choose APK to install",
                    FileTypeFilter = new[] { new FilePickerFileType("APK") { Patterns = new[] { "*.apk" } } } });
            if (files.Count == 0) return;
            string apk = files[0].TryGetLocalPath()!;
            Status($"pushing + installing {Path.GetFileName(apk)}…");
            long status = await ConnectionManager.Instance.InstallAppAsync(apk,
                (done, total) => Status($"pushing {done}/{total}"), version);
            Status($"install: {StatusText.DescribeInstall(status)}");
            if (IsCurrent(version)) await Load();
        }
        catch (Exception e) { Status($"install failed: {e.Message}"); }
    }

    private async System.Threading.Tasks.Task Uninstall()
    {
        int version = LoadedConnectionVersion ?? -1;
        var sel = _all.Where(a => _selectedApps.Contains(a.Package)).ToList();
        if (sel.Count == 0) { Status("select an app first (click its row)"); return; }
        try
        {
            foreach (var app in sel)
            {
                Status($"uninstalling {app.Package}…");
                long status = await ConnectionManager.Instance.UninstallAppAsync(app.Package, version);
                Status($"{app.Package}: {StatusText.DescribeInstall(status)}");
            }
            if (IsCurrent(version)) await Load();
        }
        catch (Exception e) { Status($"uninstall failed: {e.Message}"); }
    }

    private async System.Threading.Tasks.Task Load()
    {
        if (!_refresh.IsEnabled) return;
        int version = CurrentVersion;
        Status("loading installed apps (cmd 38)…");
        _refresh.IsEnabled = false;
        try
        {
            var items = await ConnectionManager.Instance.GetAppsAsync();
            if (!IsCurrent(version)) return;
            _all = items;
            LoadedConnectionVersion = version;
            Status($"{_all.Count} apps");
            Render();
        }
        catch (Exception e) { Status($"failed: {e.Message}"); }
        finally { _refresh.IsEnabled = true; }
    }

    private readonly HashSet<string> _selectedApps = new();

    private void Render()
    {
        Rows.Children.Clear();
        string filter = Search.Text?.Trim() ?? "";
        foreach (var a in _all.OrderBy(a => a.Label, StringComparer.OrdinalIgnoreCase))
        {
            if (filter.Length > 0 &&
                !(a.Label.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                  a.Package.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                continue;
            var row = Row(
                Cell(a.Label, 220, bold: true),
                Cell(a.Package, 240),
                Cell(a.Version, 100),
                Cell(a.Size, 110),
                Cell(a.SourceDir, 280));
            row.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
            row.Opacity = _selectedApps.Contains(a.Package) ? 0.55 : 1;
            var entry = a;
            row.PointerReleased += (_, _) =>
            {
                if (!_selectedApps.Add(entry.Package)) _selectedApps.Remove(entry.Package);
                row.Opacity = _selectedApps.Contains(entry.Package) ? 0.55 : 1;
            };
            Rows.Children.Add(row);
        }
    }

    protected override void ResetDeviceData()
    {
        _all.Clear();
        _selectedApps.Clear();
    }

    protected override void ApplyFilter() => Render();
}
