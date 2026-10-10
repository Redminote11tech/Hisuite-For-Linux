using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Input;
using Avalonia.Interactivity;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;

namespace HiSuitePort.App;

/// <summary>The whole window IS the original HiSuite skin: skin.xml is parsed
/// by DuiRenderer and its named controls (minbtn/closebtn/menu, top tabs,
/// home tiles, progress bars…) are wired to Hisuite-For-Linux behaviour.</summary>
public partial class MainWindow : Window
{
    private Control? _currentPage;
    private Bitmap? _screenBitmap;
    private bool _capturing;
    private ConnectView? _connectView;
    private Window? _connectWindow;
    private ConnectView ConnectionPage
    {
        get
        {
            if (_connectView == null) { _connectView = new ConnectView(); _connectView.GoHome += () => { _connectWindow?.Close(); SwitchToHome(); }; }
            return _connectView;
        }
    }
    private readonly ConnectionManager _cm = ConnectionManager.Instance;
    private DuiRenderer? _renderer;
    private Panel? _switch;                 // skin TabLayout container
    private Control? _homeBody;             // rendered home.xml subtree
    private readonly DeviceInfoView _deviceView = new();
    private readonly ContactsView _contactsView = new();
    private readonly MessagesView _messagesView = new();
    private readonly MediaView _picturesView = new(Media.Images);
    private readonly MediaView _videosView = new(Media.Video);
    private readonly AppsView _appsView = new();
    private readonly FilesView _filesView = new();
    private readonly UpdateView _updateView = new();
    private readonly DiagnosticsView _diagView = new();

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.GetPosition(this).Y >= 80) return;
            for (var source = e.Source as Control; source != null; source = source.Parent as Control)
                if (source is Button) return;
            BeginMoveDrag(e);
        }, RoutingStrategies.Tunnel);
        var asmVer = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "?";
        PortLog.Info($"Hisuite-For-Linux {asmVer} started — rendering original skin (skin.xml)");
        LoadSkin();
        PortLog.Info("skin loaded: " + _renderer!.Named.Count + " named controls");
        _cm.ConnectionChanged += OnConnectionChanged;
        _cm.LogLine += m => _diagView.AppendLog(m);
        OnConnectionChanged(_cm.IsConnected);
        // when a device is (already) attached, start the auto agent setup flow
        // immediately instead of waiting for a USB-button click
        if (App.RenderPageName?.StartsWith("update-", StringComparison.Ordinal) == true)
        {
            _updateView.Preview(App.RenderPageName[7..]);
            ShowPage(_updateView);
        }
        else if (App.RenderPageName == "update")
            ShowPage(_updateView);
        else if (App.RenderPageName is "settings" or "about" or "backup" or "backup-result" or "restore" or "restore-progress" or "restore-result" or "backup-password" or "restore-password")
        {
            Window dialog = App.RenderPageName switch { "settings" => new SettingsDialog(), "restore" or "restore-progress" or "restore-result" => new RestoreDialog(), "backup-password" => new BackupPasswordDialog(false), "restore-password" => new BackupPasswordDialog(true), "backup" or "backup-result" => new BackupDialog(), _ => new AboutDialog() };
            if (dialog is BackupDialog backup) backup.Preview(App.RenderPageName == "backup-result" ? "result" : "selection");
            if (dialog is RestoreDialog restore && App.RenderPageName != "restore") restore.Preview(App.RenderPageName == "restore-result" ? "result" : "progress");
            var content = dialog.Content; dialog.Content = null; Content = content; MinWidth = dialog.Width; MinHeight = dialog.Height; Width = dialog.Width; Height = dialog.Height;
        }
        else if (App.RenderPageName == "contacts") ShowPage(_contactsView);
        else if (App.RenderPageName == "messages") ShowPage(_messagesView);
        else if (App.RenderPageName == "pictures") ShowPage(_picturesView);
        else if (App.RenderPageName == "videos") ShowPage(_videosView);
        else if (App.RenderPageName == "files") ShowPage(_filesView);
        else if (App.RenderPageName?.StartsWith("device-", StringComparison.Ordinal) == true)
        { _deviceView.PreviewModule(App.RenderPageName[7..]); SelectTopTab(true); ShowPage(_deviceView); }
        else if (App.RenderPageName == "device") ShowPage(_deviceView);
        else if (App.RenderPageName is "transfer" or "screen")
        {
            Window dialog = App.RenderPageName == "transfer" ? new FileTransferDialog() : new PhoneScreenWindow();
            if (dialog is RestoreDialog restore && App.RenderPageName != "restore") restore.Preview(App.RenderPageName == "restore-result" ? "result" : "progress");
            var content = dialog.Content; dialog.Content = null; Content = content;
            MinWidth = dialog.Width; MinHeight = dialog.Height; Width = dialog.Width; Height = dialog.Height;
        }
        else if (App.RenderPageName is "connect" or "connect-progress")
        { if (App.RenderPageName == "connect-progress") ConnectionPage.PreviewConnecting(); ShowPage(ConnectionPage); }
        else if (App.RenderPageName == "home-tools")
        {
            SwitchToHome();
            if (_renderer!.Named.GetValueOrDefault("screen_function_btn_layout") is Control tools) tools.IsVisible = true;
        }
        else if (!ConnectionManager.Instance.IsConnected)
            SwitchToHome();   // its ctor auto-runs AutoBegin()
        Closed += (_, _) =>
        {
            _cm.ConnectionChanged -= OnConnectionChanged;
            _cm.Disconnect();
            _screenBitmap?.Dispose();
        };
        // layout-dependent tweaks (body colour, initial texts) after measuring
        Opened += (_, _) =>
        {
            GreifyBody(RootHost);
            if (!ConnectionManager.Instance.IsConnected)
            {
                if (_renderer?.Named.TryGetValue("device_name_text", out var n) == true && n is TextBlock t)
                    t.Text = "Device not connected";
                if (_renderer?.Named.TryGetValue("screenshot_connect_text", out var s) == true && s is TextBlock st)
                    st.Text = "Device not connected";
            }
        };
    }

    private void LoadSkin()
    {
        string skinRoot = Path.Combine(AppContext.BaseDirectory, "Assets", "skin", "hisuite");
        _renderer = new DuiRenderer(skinRoot);
        _renderer.MaterializeHidden.Add("screen_function_btn_layout");
        _renderer.MaterializeHidden.Add("device_info_Btn");
        var root = _renderer.LoadDocument("skin.xml");
        RootHost.Content = root;
        ConfigureHomeActions(_renderer);

        var icon = DuiNinePatch.LoadBitmap("hisuite_default.ico", skinRoot);
        if (icon != null) Icon = new WindowIcon(icon);

        // tab layout container: keep the rendered home subtree for switching
        if (_renderer.Named.TryGetValue("switch", out var sw) && sw is Panel p && p.Children.Count > 0)
        {
            _switch = p;
            _homeBody = p.Children[0];
        }

        if (_renderer.Named.GetValueOrDefault("screen_function_btn_layout") is Control previewTools)
        {
            // The stock float rectangle has a zero right edge: DuiLib stretches
            // it across the phone, whereas an Avalonia Canvas needs a width.
            previewTools.Width = 208;
            if (_renderer.Named.GetValueOrDefault("btn_screenshot_option") is Control arrow) arrow.Width = 12;
            previewTools.IsVisible = false;
            if (previewTools.Parent is Control previewArea)
            {
                previewArea.PointerEntered += (_, _) => previewTools.IsVisible = _cm.IsConnected;
                previewArea.PointerExited += (_, _) => previewTools.IsVisible = false;
            }
        }
        _renderer.Clicked += OnSkinClick;
        _updateView.GoHome += SwitchToHome;

        // compat: the installed 14.0.0.370_OVE paints the body light grey and
        // shows the product name + version in the status bar
        GreifyBody(RootHost);
        if (_renderer.Named.TryGetValue("sotfware_version", out var verBtn))
        {
            var tb = FindTextBlock(verBtn);
            if (tb != null) tb.Text = "Hisuite-For-Linux " +
                (typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "?");
        }
        else Console.Error.WriteLine("[compat] sotfware_version NOT in Named");
    }

    /// <summary>The installed 14.0.0.370_OVE paints the body light grey
    /// (the shipped skin.xml says white — installed build differs).</summary>
    private static void GreifyBody(Control c)
    {
        if (c is Border b && b.Background is SolidColorBrush sc
            && sc.Color.Equals(Colors.White) && b.Child != null
            && c.Bounds.Height > 500)
        {
            b.Background = new SolidColorBrush(Color.FromRgb(0xF0, 0xF0, 0xF0));
            return;
        }
        if (c is Panel p)
            foreach (var child in p.Children) GreifyBody(child);
        else if (c is Border bd && bd.Child is Control bc) GreifyBody(bc);
        else if (c is ContentControl cc && cc.Content is Control cc2) GreifyBody(cc2);
    }

    private static TextBlock? FindTextBlock(Control c)
    {
        if (c is TextBlock tb) return tb;
        if (c is Panel p)
            foreach (var child in p.Children)
            {
                var r = FindTextBlock(child);
                if (r != null) return r;
            }
        if (c is Border b && b.Child is Control bc) return FindTextBlock(bc);
        if (c is ContentControl cc && cc.Content is Control cc2) return FindTextBlock(cc2);
        return null;
    }

    internal static void ConfigureHomeActions(DuiRenderer renderer)
    {
        // Update contains a PC-only archive workflow, so its entry stays available
        // without a phone. Device query/install controls enforce authentication.
        foreach (var control in renderer.Groups.GetValueOrDefault("upload") ?? new())
            control.IsEnabled = true;
        foreach (var control in renderer.Groups.GetValueOrDefault("repair") ?? new())
        {
            control.IsEnabled = false;
            ToolTip.SetTip(control, "System recovery is not available in this Linux build.");
        }
    }

    private void OnSkinClick(string name, Control ctl)
    {
        switch (name)
        {
            case "minbtn": WindowState = WindowState.Minimized; break;
            case "restorebtn":
            case "maxbtn":
                WindowState = WindowState == WindowState.Maximized
                    ? WindowState.Normal : WindowState.Maximized;
                break;
            case "closebtn": _cm.Disconnect(); Close(); break;
            case "menu": OpenMenu(ctl); break;
            case "top_connect_text": SwitchToHome(); break;
            case "myphone": SwitchToDevice(); break;
            case "device_Click_Connect_Btn":
                if (_cm.IsConnected) _ = RefreshPreview();
                else ShowConnectionDialog();
                break;
            case "refresh_screen": _ = RefreshPreview(); break;
            case "btn_screenshot": _ = SaveScreenshot(); break;
            case "btn_screenshot_option":
                var clipboard = new MenuItem { Header = "Copy screenshot to clipboard", IsEnabled = false };
                ToolTip.SetTip(clipboard, "Image clipboard export is not available in this Linux build.");
                var captureMenu = new ContextMenu { Items = { MenuItem("Save screenshot to file", () => _ = SaveScreenshot()), clipboard } };
                captureMenu.Open(ctl); break;
            case "open_screenshot_folder": OpenScreenshotFolder(); break;
            case "device_info_Btn": SwitchToDevice(); _deviceView.OpenModule("device"); break;
            case "play_screen":
                if (_cm.IsConnected) new PhoneScreenWindow().Show(this);
                break;
            case "contact_link_Btn": SwitchToDevice(); _deviceView.OpenModule("contacts"); break;
            case "sms_link_Btn": SwitchToDevice(); _deviceView.OpenModule("messages"); break;
            case "photo_link_Btn": SwitchToDevice(); _deviceView.OpenModule("pictures"); break;
            case "video_link_Btn": SwitchToDevice(); _deviceView.OpenModule("videos"); break;
            case "sys_update_btn":
            case "xxxxxxxxxxxxxx": ShowPage(_updateView); break;
            case "backup_btn": new BackupDialog().Show(this); break;
            case "restore_btn": new RestoreDialog().Show(this); break;
            case "sotfware_version": new AboutDialog().Show(this); break;
            default:
            {
                // unnamed group buttons (repair icon/text) matched by label
                var text = FindText(ctl);
                if (text == "系统修复" || text == "System Recovery")
                    ShowPage(new PlaceholderView("System Recovery",
                        "System recovery is not available in this Linux build yet. " +
                        "A normal firmware update does not replace recovery of a phone that cannot boot."));
                break;
            }
        }
    }

    private void ShowConnectionDialog()
    {
        if (_connectWindow != null) { _connectWindow.Activate(); return; }
        _connectWindow = new Window { Width = 662, Height = 452, CanResize = false,
            SystemDecorations = SystemDecorations.None, Title = "Connect to Device", Content = ConnectionPage,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        _connectWindow.Closed += (_, _) => { if (_connectWindow != null) _connectWindow.Content = null; _connectWindow = null; };
        _connectWindow.Opened += async (_, _) => { if (!_cm.IsConnected) await ConnectionPage.AutoBegin(); };
        _connectWindow.Show(this);
    }

    private void OpenScreenshotFolder()
    {
        try
        {
            string dir = PortSettings.Load().ScreenshotDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "HiSuite");
            Directory.CreateDirectory(dir);
            var start = new System.Diagnostics.ProcessStartInfo("xdg-open") { UseShellExecute = false };
            start.ArgumentList.Add(dir);
            System.Diagnostics.Process.Start(start);
        }
        catch (Exception e) { PortLog.Warn("Could not open screenshot folder: " + e.Message); }
    }

    private async Task SaveScreenshot()
    {
        if (!_cm.IsConnected) return;
        try
        {
            int version = _cm.ConnectionVersion;
            byte[] bytes = await _cm.ScreenshotAsync();
            if (_cm.ConnectionVersion != version || !_cm.IsConnected) return;
            string dir = PortSettings.Load().ScreenshotDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "HiSuite");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"Screenshot_{DateTime.Now:yyyyMMdd_HHmmss_fff}.jpg");
            await File.WriteAllBytesAsync(path, bytes);
            PortLog.Info("Screenshot saved: " + path);
        }
        catch (Exception e) { PortLog.Warn("Screenshot failed: " + e.Message); }
    }

    private static string? FindText(Control c)
    {
        if (c is TextBlock tb) return tb.Text;
        if (c is Panel p)
            foreach (var child in p.Children)
            {
                var t = FindText(child);
                if (t != null) return t;
            }
        if (c is Border b && b.Child is Control bc) return FindText(bc);
        return null;
    }

    private void OpenMenu(Control anchor)
    {
        var menu = new ContextMenu
        {
            Items =
            {
                MenuItem("Settings…", () => new SettingsDialog().Show(this)),
                MenuItem("System Update", () => ShowPage(_updateView)),
                new Separator(),
                MenuItem("Diagnostics (Linux)", () => ShowPage(_diagView)),
                MenuItem("About…", () => new AboutDialog().Show(this)),
            }
        };
        menu.Open(anchor);
    }

    private static MenuItem MenuItem(string header, System.Action click)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += (_, _) => click();
        return mi;
    }

    private void SwitchToHome()
    {
        if (_switch == null || _homeBody == null) return;
        _currentPage = _homeBody;
        SelectTopTab(false);
        _switch.Children.Clear();
        _switch.Children.Add(_homeBody);
    }

    private void SwitchToDevice()
    {
        if (_switch == null) return;
        _deviceView.Refresh();
        SelectTopTab(true);
        ShowPage(_deviceView);
    }

    private void SelectTopTab(bool device)
    {
        if (_renderer == null) return;
        foreach (string name in new[] { "top_connect_text", "myphone" })
            if (_renderer.Named.TryGetValue(name, out var tab)) SelectDot(tab, name == "myphone" ? device : !device);
    }

    private static void SelectDot(Control control, bool selected)
    {
        if (control is Image image && image.Tag is "dot") image.IsVisible = selected;
        if (control is Panel panel) foreach (var child in panel.Children) SelectDot(child, selected);
        else if (control is Border border && border.Child != null) SelectDot(border.Child, selected);
        else if (control is ContentControl content && content.Content is Control child) SelectDot(child, selected);
    }

    private void ShowPage(Control page)
    {
        if (_switch != null)
        {
            if (ReferenceEquals(_currentPage, page)) return;
            _currentPage = page;
            _switch.Children.Clear();
            // singleton pages may still carry a visual parent from the last
            // page switch — detach or Avalonia throws (the SIGABRT crash)
            switch (page.Parent)
            {
                case Panel pp: pp.Children.Remove(page); break;
                case Border pb: pb.Child = null; break;
                case Decorator pd: pd.Child = null; break;
                case ContentControl pc: pc.Content = null; break;
            }
            _switch.Children.Add(new Border { Child = page });
        }
    }

    private void OnConnectionChanged(bool connected)
    {
        int version = _cm.ConnectionVersion;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_cm.ConnectionVersion != version || _cm.IsConnected != connected) return;
            if (App.RenderPageName != null) return;   // render-page mode: keep page
            if (connected)
                SwitchToHome();                    // the Dui-rendered home page
            else if (_currentPage is not ConnectView && _currentPage is not UpdateView)
                SwitchToHome(); // Preserve the update result while recovery reboots the phone.
            if (_renderer == null ||
                !_renderer.Named.TryGetValue("device_name_text", out var nameCtl)) return;
            var nameText = nameCtl as TextBlock;
            var connectText = _renderer.Named.GetValueOrDefault("screenshot_connect_text") as TextBlock;
            if (connected)
            {
                if (nameText != null) nameText.Text = _cm.DeviceName ?? "My Device";
                if (connectText != null) { connectText.Text = ""; connectText.IsVisible = false; }
                if (_renderer.Named.TryGetValue("screenshot_img", out var imgHost))
                    SwapSkinImage(imgHost, "connecting.png");
                if (_renderer.Named.TryGetValue("screen_function_btn_layout", out var tools)) tools.IsVisible = false;
                if (_renderer.Named.TryGetValue("device_Click_Connect_Btn", out var usb)) usb.IsVisible = false;
                if (_renderer.Named.TryGetValue("device_info_Btn", out var info)) info.IsVisible = true;
                _ = LoadStorage();
                _ = RefreshPreview();
            }
            else
            {
                if (nameText != null) nameText.Text = "Device not connected";
                if (connectText != null) { connectText.Text = "Device not connected"; connectText.IsVisible = true; }
                if (_renderer.Named.TryGetValue("screenshot_img", out var imgHost))
                    { SwapSkinImage(imgHost, "disconnect_screenshot.png"); if (imgHost is Border border) border.Background = null; }
                if (_renderer.Named.TryGetValue("screen_function_btn_layout", out var tools)) tools.IsVisible = false;
                if (_renderer.Named.TryGetValue("device_Click_Connect_Btn", out var usb)) usb.IsVisible = true;
                if (_renderer.Named.TryGetValue("device_info_Btn", out var info)) info.IsVisible = false;
                if (_renderer.Named.TryGetValue("screenshot_img", out var picture)) { picture.Width = 60; picture.Height = 120; }
                if (_renderer.Named.TryGetValue("screen_shot_tip_icon", out var row)) row.Height = 120;
                _screenBitmap?.Dispose(); _screenBitmap = null;
                SetProgress("Internal_Progress", 0);
                SetProgress("External_Progress", 0);
            }
        });
    }

    private async Task RefreshPreview()
    {
        if (_capturing || !_cm.IsConnected) return;
        int version = _cm.ConnectionVersion;
        _capturing = true;
        try
        {
            byte[] bytes = await _cm.ScreenshotAsync(version);
            if (!_cm.IsConnected || _cm.ConnectionVersion != version) return;
            using var stream = new MemoryStream(bytes);
            var bitmap = Bitmap.DecodeToWidth(stream, 200);
            if (_renderer?.Named.GetValueOrDefault("screenshot_img") is not Control host)
            { bitmap.Dispose(); return; }
            var image = FindImage(host);
            if (image == null)
            {
                image = new Image();
                if (host is Border border) { border.Background = null; border.Child = image; }
                else { bitmap.Dispose(); return; }
            }
            host.Width = 193; host.Height = 346;
            if (host is Border previewBorder) previewBorder.Background = Brushes.Black;
            if (_renderer.Named.GetValueOrDefault("screen_shot_tip_icon") is Control row) row.Height = 346;
            image.Stretch = Stretch.Uniform;
            image.Source = bitmap;
            _screenBitmap?.Dispose(); _screenBitmap = bitmap;
        }
        catch (Exception e)
        {
            PortLog.Warn("Phone preview unavailable: " + e.Message);
            if (_renderer?.Named.GetValueOrDefault("screenshot_connect_text") is TextBlock text)
                text.Text = "Screen preview unavailable";
        }
        finally { _capturing = false; }
    }

    private async System.Threading.Tasks.Task LoadStorage()
    {
        int version = _cm.ConnectionVersion;
        try
        {
            var fields = await _cm.GetDeviceInfoAsync();
            if (!_cm.IsConnected || _cm.ConnectionVersion != version) return;
            var info = DeviceSummary.FromFields(fields);
            if (info.Model.Length > 0)
            {
                _cm.DeviceName = info.Model;
                _updateView.PrefillModel(info.Model);
                if (_renderer?.Named.GetValueOrDefault("device_name_text") is TextBlock name)
                    name.Text = info.Model;
            }
            if (_renderer?.Named.GetValueOrDefault("Internal_Capacity_status") is TextBlock capacity)
                capacity.Text = string.Join(" · ", new[]
                {
                    info.Ram.Length > 0 ? $"RAM {info.Ram}" : "",
                    info.Storage.Length > 0 ? $"Storage {info.Storage}" : "",
                }.Where(text => text.Length > 0));
            // cmd 205 reports formatted capacity, not free/used bytes.
            SetProgress("Internal_Progress", 0);
        }
        catch (Exception e) { PortLog.Warn("Device summary unavailable: " + e.Message); }
    }

    private void SetProgress(string name, double value)
    {
        if (_renderer?.Named.TryGetValue(name, out var p) == true && p is DuiProgress dp)
            dp.Value = value;
    }

    private static void SwapSkinImage(Control host, string file)
    {
        var img = FindImage(host);
        if (img == null && host is Border border)
        { img = new Image(); border.Background = null; border.Child = img; }
        if (img != null)
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", "skin",
                "hisuite", file);
            if (File.Exists(path)) img.Source = new Bitmap(path);
        }
    }

    private static Image? FindImage(Control c)
    {
        if (c is Image i) return i;
        if (c is Panel p)
            foreach (var child in p.Children)
            {
                var img = FindImage(child);
                if (img != null) return img;
            }
        if (c is Border b && b.Child is Control bc) return FindImage(bc);
        return null;
    }
}
