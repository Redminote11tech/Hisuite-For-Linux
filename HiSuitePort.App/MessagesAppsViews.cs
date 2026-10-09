using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Media.Imaging;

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
        Search.FontSize = 12; Search.BorderThickness = new(0);
        Search.Background = new SolidColorBrush(Color.Parse("#F2F2F2")); Search.Padding = new(8, 2);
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
    internal void Preview()
    {
        if (App.RenderSkinPath == null) throw new InvalidOperationException("Preview is only available in render mode.");
        long date = new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        _all = new() { new(1, 1, date, "Sample contact", "This is a screen preview.", 1, 1),
            new(2, 1, date + 60000, "Sample contact", "The original HiSuite layout on Linux.", 2, 1),
            new(3, 2, date - 60000, "Another contact", "Example conversation", 1, 1) };
        Render(); Status("3 messages · render preview");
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
    public event Action<int>? CountChanged;
    private readonly Dictionary<string, Bitmap> _icons = new();
    private readonly Dictionary<string, Image> _iconViews = new();
    private readonly DuiRenderer _buttons = new(SkinPages.Root);
    private readonly CheckBox _selectAll = new() { Content = "Select all", FontSize = 12 };
    private readonly TextBlock _selectedCount = new() { Text = "Selected 0", FontSize = 12 };
    private List<AppEntry> _all = new();
    private readonly Button _refresh;
    private readonly Button _install;
    private readonly Button _uninstall;

    public AppsView()
    {
        var renderer = _buttons;
        renderer.LoadDocument("filemanager.xml");
        Button Toolbar(string source, string label)
        {
            var xml = new XElement(renderer.NamedXml[source]);
            xml.SetAttributeValue("name", "apps_" + label); xml.Attribute("textid")?.Remove();
            xml.Attribute("tooltipid")?.Remove(); xml.SetAttributeValue("tooltip", label);
            xml.SetAttributeValue("text", label); xml.SetAttributeValue("enabled", "true");
            var button = (Button)renderer.BuildElement(xml); button.Width = 65; button.Height = 50; return button;
        }
        _refresh = Toolbar("file_storein_fresh_btn", "Refresh");
        _install = Toolbar("file_storein_import_btn", "Install");
        _uninstall = Toolbar("file_storein_delete_btn", "Uninstall");
        _refresh.Click += async (_, _) => await Load();
        _install.Click += async (_, _) => await Install();
        _uninstall.Click += async (_, _) => await Uninstall();
        Search = new TextBox { Watermark = "Search apps", Width = 224, Height = 26,
            FontSize = 12, Margin = new(0, 6, 20, 5), HorizontalAlignment = HorizontalAlignment.Right };
        Search.TextChanged += (_, _) => Render();
        var layout = new Grid { RowDefinitions = new RowDefinitions("38,*,50,24"), Background = Brushes.White };
        Search.IsVisible = false;
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,180,150"), Background = new SolidColorBrush(Color.Parse("#F2F2F2")) };
        int col = 0;
        foreach (var title in new[] { "Name ↑", "Size", "" })
        {
            var text = new TextBlock { Text = title, FontSize = 14, Foreground = Brushes.Gray, Margin = new(20, 9, 0, 0) };
            Grid.SetColumn(text, col++); header.Children.Add(text);
        }
        Grid.SetRow(header, 0); layout.Children.Add(header);
        Rows.Spacing = 0;
        var rows = new ScrollViewer { Content = Rows };
        Grid.SetRow(rows, 1); layout.Children.Add(rows);
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new(0, 0, 20, 0), Spacing = 5, Children = { _uninstall, _refresh } };
        _selectAll.IsCheckedChanged += (_, _) =>
        {
            _selectedApps.Clear(); if (_selectAll.IsChecked == true) foreach (var app in _all) _selectedApps.Add(app.Package);
            Render();
        };
        var selection = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0), Children = { _selectAll, _selectedCount } };
        var bar = new Grid { Children = { selection, toolbar } };
        var installMenu = new ContextMenu { Items = { new MenuItem { Header = "Install APK…" } } };
        ((MenuItem)installMenu.Items[0]!).Click += async (_, _) => await Install();
        ContextMenu = installMenu;
        var footer = new Border { Background = new SolidColorBrush(Color.Parse("#FCFCFC")),
            BorderBrush = new SolidColorBrush(Color.Parse("#EAEAEA")), BorderThickness = new(0, 1, 0, 0), Child = bar };
        Grid.SetRow(footer, 2); layout.Children.Add(footer);
        StatusBlock.FontSize = 12; StatusBlock.Margin = new(12, 3);
        Grid.SetRow(StatusBlock, 3); layout.Children.Add(StatusBlock); Content = layout;
        AttachedToVisualTree += async (_, _) => { if (ConnectionManager.Instance.IsConnected && LoadedConnectionVersion != CurrentVersion) await Load(); };
    }

    internal void Preview()
    {
        if (App.RenderSkinPath == null) throw new InvalidOperationException("Preview is only available in render mode.");
        _all = new() { new("HiSuite", "com.huawei.hisuite", "14.0", "32 MB", "", ""),
            new("Example application", "com.example.app", "1.0", "12 MB", "", "") };
        Render(); CountChanged?.Invoke(_all.Count); Status("2 apps · render preview");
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
        Status("Loading installed apps…");
        _refresh.IsEnabled = false;
        try
        {
            var items = await ConnectionManager.Instance.GetAppsAsync();
            if (!IsCurrent(version)) return;
            _all = items;
            _selectedApps.IntersectWith(_all.Select(app => app.Package));
            LoadedConnectionVersion = version;
            Status($"{_all.Count} apps");
            CountChanged?.Invoke(_all.Count);
            Render();
            foreach (var app in _all.OrderBy(app => app.Label, StringComparer.OrdinalIgnoreCase))
            {
                if (!IsCurrent(version)) break;
                if (_icons.ContainsKey(app.Package)) continue;
                await System.Threading.Tasks.Task.Delay(25);
                try
                {
                    var bytes = await ConnectionManager.Instance.GetAppIconAsync(app.Package, version);
                    if (bytes == null || !IsCurrent(version)) continue;
                    using var stream = new MemoryStream(bytes);
                    var icon = Bitmap.DecodeToWidth(stream, 32);
                    if (_icons.Remove(app.Package, out var previous)) previous.Dispose();
                    _icons[app.Package] = icon;
                    if (_iconViews.TryGetValue(app.Package, out var view)) view.Source = icon;
                }
                catch (Exception e) { if (!IsCurrent(version)) break; PortLog.Warn("App icon unavailable: " + e.Message); }
            }
        }
        catch (Exception e) { Status($"failed: {e.Message}"); }
        finally { _refresh.IsEnabled = true; }
    }

    private readonly HashSet<string> _selectedApps = new();

    private void Render()
    {
        Rows.Children.Clear(); _iconViews.Clear();
        _selectedCount.Text = $"Selected {_selectedApps.Count}";
        _uninstall.IsEnabled = _selectedApps.Count > 0;
        string filter = Search.Text?.Trim() ?? "";
        foreach (var a in _all.OrderBy(a => a.Label, StringComparer.OrdinalIgnoreCase))
        {
            if (filter.Length > 0 &&
                !(a.Label.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                  a.Package.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                continue;
            var cells = new Grid { ColumnDefinitions = new ColumnDefinitions("*,180,150"), Margin = new(20, 8) };
            var selected = new CheckBox { IsChecked = _selectedApps.Contains(a.Package), VerticalAlignment = VerticalAlignment.Center };
            var icon = new Image { Width = 32, Height = 32,
                Source = _icons.GetValueOrDefault(a.Package) ?? DuiNinePatch.LoadBitmap("app_module_icon.png", SkinPages.Root) };
            _iconViews[a.Package] = icon;
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children =
            { selected, icon, new StackPanel { Children = { new TextBlock { Text = a.Label, FontSize = 14 },
                new TextBlock { Text = a.Version, FontSize = 12, Foreground = Brushes.Gray } } } } };
            cells.Children.Add(label);
            var size = new TextBlock { Text = a.Size, FontSize = 12, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(size, 1); cells.Children.Add(size);
            var actionXml = new XElement(_buttons.NamedXml["file_storein_import_btn"]);
            actionXml.SetAttributeValue("name", "uninstall_" + a.Package);
            foreach (string attribute in new[] { "textid", "normalimage", "hotimage", "pushedimage", "disabledimage", "textpadding" }) actionXml.Attribute(attribute)?.Remove();
            actionXml.SetAttributeValue("text", "Uninstall"); actionXml.SetAttributeValue("font", "1");
            actionXml.SetAttributeValue("normalimage", "file='common_btn_normal.png' corner='14,14,14,14'");
            actionXml.SetAttributeValue("hotimage", "file='common_btn_hover.png' corner='14,14,14,14'");
            var uninstall = (Button)_buttons.BuildElement(actionXml);
            uninstall.Width = 135; uninstall.Height = 28; uninstall.VerticalAlignment = VerticalAlignment.Center;
            uninstall.Click += async (_, _) =>
            {
                int version = LoadedConnectionVersion ?? -1;
                uninstall.IsEnabled = false;
                try
                {
                    long result = await ConnectionManager.Instance.UninstallAppAsync(a.Package, version);
                    Status(StatusText.DescribeInstall(result)); if (IsCurrent(version)) await Load();
                }
                catch (Exception e) { Status("Uninstall failed: " + e.Message); }
                finally { uninstall.IsEnabled = true; }
            };
            Grid.SetColumn(uninstall, 2); cells.Children.Add(uninstall);
            var row = new Border { Child = cells, MinHeight = 60, Background = selected.IsChecked == true ? new SolidColorBrush(Color.Parse("#CCE5FF")) : Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#EAEAEA")), BorderThickness = new(0, 0, 0, 1) };
            selected.IsCheckedChanged += (_, _) =>
            {
                if (selected.IsChecked == true) _selectedApps.Add(a.Package); else _selectedApps.Remove(a.Package);
                row.Background = selected.IsChecked == true ? new SolidColorBrush(Color.Parse("#CCE5FF")) : Brushes.White;
                _selectedCount.Text = $"Selected {_selectedApps.Count}"; _uninstall.IsEnabled = _selectedApps.Count > 0;
            };
            Rows.Children.Add(row);
        }
    }

    protected override void ResetDeviceData()
    {
        _all.Clear();
        _selectedApps.Clear(); _iconViews.Clear();
        foreach (var icon in _icons.Values) icon.Dispose(); _icons.Clear(); CountChanged?.Invoke(0);
    }

    protected override void ApplyFilter() => Render();
}
