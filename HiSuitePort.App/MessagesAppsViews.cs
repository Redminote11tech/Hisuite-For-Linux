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
    private long? _thread;
    private bool _loading;
    private readonly StackPanel _messages = new() { Spacing = 12, Margin = new(16) };

    public MessagesView()
    {
        var skin = _r.LoadDocument("sms.xml");
        Search = (TextBox)_r.Named["sms_search_edit"];
        Search.Watermark = "Search messages";
        Search.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Render(); };
        DuiRenderer.Fill(_r.Named["conversionList"], new ScrollViewer { Content = Rows });
        DuiRenderer.Fill(_r.Named["smsList"], new ScrollViewer { Content = _messages });
        _r.Named["sms_loading_label"].IsVisible = false;
        foreach (string name in new[] { "createsms", "deletesms", "importsms", "exportsms", "card_send_btn", "smsedit", "selectAllsms", "sms_look_contact_btn" })
            if (_r.Named.TryGetValue(name, out var control))
            { control.IsEnabled = false; ToolTip.SetTip(control, "This action is not implemented in the Linux client yet."); }
        _r.Clicked += async (name, _) => { if (name == "refreshsms") await Load(); };
        var dock = new DockPanel();
        var status = new Border { Padding = new(12, 4), Child = StatusBlock };
        DockPanel.SetDock(status, Dock.Bottom); dock.Children.Add(status); dock.Children.Add(skin);
        Content = dock;
        AttachedToVisualTree += async (_, _) =>
        { if (ConnectionManager.Instance.IsConnected && LoadedConnectionVersion != CurrentVersion) await Load(); };
    }
    private async Task Load()
    {
        if (_loading) return;
        int version = CurrentVersion;
        _loading = true; _r.Named["sms_loading_label"].IsVisible = true;
        Status("Loading messages… Allow message access on the phone if prompted.");
        try
        {
            var items = await ConnectionManager.Instance.GetSmsAsync();
            if (!IsCurrent(version)) return;
            _all = items; LoadedConnectionVersion = version;
            Status($"{_all.Count} messages"); Render();
        }
        catch (Exception e) { if (CurrentVersion == version) Status(e.Message); }
        finally { _loading = false; _r.Named["sms_loading_label"].IsVisible = false; }
    }
    private void Render()
    {
        Rows.Children.Clear();
        string filter = Search.Text?.Trim() ?? "";
        var threads = _all.GroupBy(m => m.ThreadId).Where(g => filter.Length == 0 ||
            g.Any(m => m.Address.Contains(filter, StringComparison.OrdinalIgnoreCase) || m.Body.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(g => g.Max(m => m.Date)).ToList();
        if (!threads.Any(g => g.Key == _thread)) _thread = threads.FirstOrDefault()?.Key;
        foreach (var group in threads)
        {
            var last = group.MaxBy(m => m.Date)!;
            var row = new Border { Padding = new(12), MinHeight = 66,
                BorderThickness = new(0, 0, 0, 1), BorderBrush = new SolidColorBrush(Color.Parse("#EAEAEA")),
                Background = group.Key == _thread ? new SolidColorBrush(Color.Parse("#CCE5FF")) : Brushes.White,
                Child = new StackPanel { Spacing = 6, Children = { new TextBlock { Text = last.Address, FontSize = 13 },
                    new TextBlock { Text = last.Body, FontSize = 12, Foreground = Brushes.Gray, TextTrimming = TextTrimming.CharacterEllipsis } } } };
            long id = group.Key;
            row.PointerReleased += (_, _) => { _thread = id; Render(); };
            Rows.Children.Add(row);
        }
        _messages.Children.Clear();
        var entries = _all.Where(m => m.ThreadId == _thread).OrderBy(m => m.Date).ToList();
        if (_r.Named["sms_contact_name"] is TextBlock title) title.Text = entries.FirstOrDefault()?.Address ?? "";
        if (_r.Named["sms_contact_number"] is TextBlock number) number.Text = entries.Count == 0 ? "" : $"{entries.Count} messages";
        if (_r.Named["sms_total_count"] is TextBlock count) count.Text = threads.Count.ToString();
        foreach (var m in entries)
        {
            _messages.Children.Add(new TextBlock { Text = DateTimeOffset.FromUnixTimeMilliseconds(m.Date).LocalDateTime.ToString("yyyy-MM-dd HH:mm"),
                HorizontalAlignment = HorizontalAlignment.Center, Foreground = Brushes.Gray, FontSize = 11 });
            _messages.Children.Add(new Border { Padding = new(12), CornerRadius = new(8), MaxWidth = 360,
                HorizontalAlignment = m.SmsType == 2 ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Background = new SolidColorBrush(Color.Parse(m.SmsType == 2 ? "#CCE5FF" : "#EAEAEA")),
                Child = new TextBlock { Text = m.Body, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Black } });
        }
    }
    protected override void ResetDeviceData() { _all.Clear(); _thread = null; Render(); }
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
