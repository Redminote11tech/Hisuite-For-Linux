using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;
using System.Xml.Linq;

namespace HiSuitePort.App;

/// <summary>Original Windows HiSuite systemupdate.xml, wired to the shared native-gated firmware service.</summary>
public sealed class UpdateView : UserControl
{
    private readonly ConnectionManager _cm = ConnectionManager.Instance;
    private readonly string _skin = Path.Combine(AppContext.BaseDirectory, "Assets", "skin", "hisuite");
    private readonly XDocument _document;
    private DuiRenderer _renderer = null!;
    private DeviceSummary? _device;
    private OfficialOtaOffer? _offer;
    private StagedOtaBundle? _staged;
    private int _version;
    private long _progressTick;
    private string _progressStep = "";
    private bool _busy, _installRequested;
    private CancellationTokenSource? _cancel;
    private string _current = "", _message = "Connect your device to check for updates.", _page = "lasted_tab";
    public event Action? GoHome;

    public UpdateView()
    {
        _document = XDocument.Load(Path.Combine(_skin, "systemupdate.xml"));
        Show("lasted_tab");
    }

    public void PrefillModel(string model) { }

    private void Show(string page)
    {
        _page = page;
        _renderer = new DuiRenderer(_skin);
        // Load fonts/language before building a cloned stock page.
        _renderer.LoadDocument("systemupdate.xml");
        var element = new XElement(_document.Descendants().First(e => (string?)e.Attribute("name") == page));
        foreach (string name in new[] { "sysupdate_switchversion_alreadypage", "sysupdate_switchnext_newpage", "sysupdate_otherver_changelog", "sysupdate_version_tab_one" })
            foreach (var e in element.Descendants().Where(e => (string?)e.Attribute("name") == name)) e.SetAttributeValue("visible", "true");
        foreach (var badge in element.Descendants().Where(e => (string?)e.Attribute("name") == "version_image"))
        {
            if (_device == null) badge.SetAttributeValue("visible", "false");
            else badge.SetAttributeValue("bkimage", _device.IsHarmonyOs ? "sysup_harmonyOS.png" : "sysup_emui.png");
        }
        foreach (var button in element.Descendants().Where(e => (string?)e.Attribute("name") == "sys_iknow_btn"))
            button.SetAttributeValue("width", "180");
        foreach (var heading in element.Descendants().Where(e => (string?)e.Attribute("textid") == "IDS_SYSTEMUPDATE_FEATUREDCONTENT"))
        {
            heading.Attribute("textid")?.Remove(); heading.SetAttributeValue("text", "Packages");
        }
        foreach (var label in element.Descendants().Where(e => new[] { "sysup_download_label", "sysup_install_label", "sysup_done_label" }.Contains((string?)e.Attribute("name"))))
            label.SetAttributeValue("width", "196");
        // The banner pages include their own title bar, as in the Windows dialog.
        bool banner = page is "newversion_tab" or "switch_tab";
        var layout = new XElement("VerticalLayout", new XAttribute("width", 660), new XAttribute("height", 455));
        if (!banner) layout.Add(new XElement(_document.Descendants().First(e => (string?)e.Attribute("name") == "systemupdate_install_top")));
        element.SetAttributeValue("height", banner ? "455" : "417");
        layout.Add(element);
        var body = _renderer.BuildElement(layout);
        if (page == "rollback_tip_tab")
        {
            // Keep every stock wipe warning reachable with Linux font metrics.
            var warning = element.Descendants().First(e => (string?)e.Attribute("name") == "show_rollback_tip_tab");
            var text = _renderer.BuildElement(new XElement(warning.Elements().First()));
            var buttonXml = element.Descendants().First(e => (string?)e.Attribute("name") == "rollback_btn");
            var button = _renderer.BuildElement(new XElement(buttonXml));
            button.Width = 135; button.Height = 32;
            button.HorizontalAlignment = HorizontalAlignment.Center;
            var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 30) };
            grid.Children.Add(new ScrollViewer { Content = text });
            Grid.SetRow(button, 1); grid.Children.Add(button);
            DuiRenderer.Fill(_renderer.Named["show_rollback_tip_tab"], grid);
        }
        _renderer.Clicked += OnClick;
        var custom = SkinPages.Button(_renderer, "Custom firmware…");
        custom.IsEnabled = !_installRequested && _staged == null;
        custom.Click += async (_, _) => { if (!_busy) await OpenCustom(); };
        var archive = SkinPages.Button(_renderer, "Save firmware…");
        archive.IsVisible = _offer != null && !_installRequested && _staged == null;
        var zip = new MenuItem { Header = "Save verified ZIP packages…" };
        var app = new MenuItem { Header = "Save ZIPs and extract UPDATE.APP…" };
        zip.Click += async (_, _) => { if (!_busy) await DownloadToComputer(false); };
        app.Click += async (_, _) => { if (!_busy) await DownloadToComputer(true); };
        archive.ContextMenu = new ContextMenu { ItemsSource = new[] { zip, app } };
        archive.Click += (_, _) => archive.ContextMenu.Open(archive);
        var local = SkinPages.Button(_renderer, "Local firmware…");
        local.Click += (_, _) =>
        {
            if (_busy) return;
            var view = new LocalFirmwareView(_device?.Model ?? "");
            view.Back += () => Show(_page); Content = view;
        };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 8),
            Children = { local, archive, custom } };
        footer.IsVisible = page is "lasted_tab" or "newversion_tab" or "switch_tab";
        var shell = new StackPanel();
        shell.Children.Add(body);
        shell.Children.Add(new Border { BorderBrush = new SolidColorBrush(Color.Parse("#E5E5E5")),
            BorderThickness = new Thickness(0, 1, 0, 0), Child = footer, IsVisible = footer.IsVisible });
        Content = new Border { Width = 662, Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.Parse("#CFCFCF")), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = shell };
        Set("label_sysupdate_alreadyversion", _message);
        Set("sysupdate_cur_ver_already", _current);
        Set("sys_iknow_btn", "Check for updates");
        Set("sysupdate_switchversion_alreadypage", "Switch to an earlier version");
        Set("sysupdate_switchnext_newpage", "Switch to an earlier version");
        Set("sysupdate_version_tab_one", "Current version");
        Set("sysupdate_curversion", _current);
        if (_offer != null)
        {
            Set("sysupdate_new_version", _offer.Target.Versions.Base);
            Set("sysupdate_display_otherver", _offer.Target.Versions.Base);
            Set("sysupdate_new_version_down", _offer.Target.Versions.Base);
            string details = string.Join("\n", _offer.Packages.Select(p => p.VersionNumber));
            Set("changelogInfo", details);
            Set("sysupdate_display_otherver_changelog", details);
        }
        Set("sysup_download_label", "Download");
        Set("sysupexception_name", _message);
        if (page == "done_tab")
        {
            Set("sysupdate_cur_ver", _offer?.Target.Versions.Base ?? _current);
            Set("devicerebooting", _message);
        }
        if (page == "download_tab") Set("sys_download_cancel_btn", _staged == null ? "Cancel download" : "Close");
    }

    private void Set(string name, string text)
    {
        if (!_renderer.Named.TryGetValue(name, out var control)) return;
        if (control is TextBox box) { box.Text = text; return; }
        var block = FindText(control);
        if (block != null) block.Text = text;
    }
    private static TextBlock? FindText(Control c)
    {
        if (c is TextBlock t) return t;
        if (c is Panel p) foreach (var child in p.Children) { var result = FindText(child); if (result != null) return result; }
        if (c is Border b && b.Child != null) return FindText(b.Child);
        if (c is ContentControl cc && cc.Content is Control childControl) return FindText(childControl);
        if (c is Decorator d && d.Child != null) return FindText(d.Child);
        return null;
    }

    private async void OnClick(string name, Control control)
    {
        try
        {
            if (_busy)
            {
                if (name is "sys_query_cancel_btn" or "sys_download_cancel_btn") _cancel?.Cancel();
                return;
            }
            switch (name)
            {
                case "closebtn": case "sys_query_cancel_btn": case "sys_confirm_btn": GoHome?.Invoke(); break;
                case "minbtn": if (TopLevel.GetTopLevel(this) is Window window) window.WindowState = WindowState.Minimized; break;
                case "sys_iknow_btn": await Check(false); break;
                case "sysupdate_switchversion_alreadypage": case "sysupdate_switchnext_newpage": case "sysupdate_version_tab_two": await Check(true); break;
                case "sysupdate_version_tab_one": await Check(false); break;
                case "sys_up_btn": case "sysupdate_switchversion_btn": case "sys_switch_up_btn": case "sysupdate_switch_update_btn":
                    if (_offer?.Rollback == true) Show("rollback_tip_tab"); else await Stage();
                    break;
                case "rollback_btn": await Stage(); break;
                case "sys_download_cancel_btn":
                    if (_staged != null) await Install(); else GoHome?.Invoke();
                    break;
                case "sysupdate_previous_btn": await Check(false); break;
                case "sys_confirm_btn_download": case "sys_try_btn":
                case "sys_iknow_err_btn": case "sys_err_confirm_btn": _message = "Check for updates again."; Show("lasted_tab"); break;
            }
        }
        catch (Exception e) { Error(e); }
    }

    private async Task Check(bool rollback)
    {
        if (!_cm.IsConnected) { Error(new ProtocolException("Connect your phone before checking for updates.")); return; }
        _version = _cm.ConnectionVersion;
        _offer = null; _staged = null; _installRequested = false;
        _busy = true; _cancel = new(); Show("query_tab");
        try
        {
            var fields = await _cm.GetDeviceInfoAsync();
            if (_version != _cm.ConnectionVersion) throw new ProtocolException("Device changed; reconnect and check again.");
            _device = DeviceSummary.FromFields(fields);
            _current = _device.Build;
            var offer = await _cm.QueryOfficialOtaAsync(rollback, _cancel.Token, _version);
            if (_version != _cm.ConnectionVersion) throw new ProtocolException("Device connection changed.");
            _offer = offer;
            _message = offer == null ? rollback ? "No approved earlier version is available." : "No approved update is available." : "";
            Show(offer == null ? "lasted_tab" : rollback ? "switch_tab" : "newversion_tab");
        }
        catch (OperationCanceledException) { _message = "Update check cancelled."; Show("lasted_tab"); }
        catch (Exception e) { Error(e); }
        finally { _busy = false; _cancel.Dispose(); _cancel = null; }
    }

    private async Task OpenCustom()
    {
        if (!_cm.IsConnected) { Error(new ProtocolException("Connect your phone before selecting custom firmware.")); return; }
        _version = _cm.ConnectionVersion; _offer = null; _staged = null;
        _busy = true;
        try
        {
            _device = DeviceSummary.FromFields(await _cm.GetDeviceInfoAsync());
            var context = await _cm.GetCustomFirmwareContextAsync(_version);
            if (_version != _cm.ConnectionVersion) throw new ProtocolException("Device connection changed.");
            _current = context.Build;
            ShowCustom(context);
        }
        catch (Exception e) { Error(e); }
        finally { _busy = false; }
    }
    private void ShowCustom(CustomFirmwareContext context)
    {
        var view = new CustomFirmwareView(context);
        view.Back += () => { _message = "Check for updates or select custom firmware."; Show("lasted_tab"); };
        view.Check += async query =>
        {
            if (_busy) return;
            _busy = true; _cancel = new(); Show("query_tab");
            try
            {
                _offer = await _cm.QueryCustomFirmwareAsync(query, _cancel.Token, _version);
                if (_version != _cm.ConnectionVersion) throw new ProtocolException("Device connection changed.");
                _message = "Custom firmware authorization accepted by the phone.";
                Show(query.Rollback ? "switch_tab" : "newversion_tab");
            }
            catch (OperationCanceledException) { Content = view; view.ReportError("Authorization check cancelled."); }
            catch (Exception e)
            {
                if (_version == _cm.ConnectionVersion) { Content = view; view.ReportError(e.Message); }
                else Error(e);
            }
            finally { _busy = false; _cancel.Dispose(); _cancel = null; }
        };
        Content = view;
    }

    private static string CacheRoot => OfficialOta.CacheRoot;

    private async Task DownloadToComputer(bool extractUpdateApp)
    {
        if (_offer == null || _staged != null || _installRequested) return;
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top == null) return;
            var folders = await top.StorageProvider.OpenFolderPickerAsync(new() { Title = "Keep firmware on this computer", AllowMultiple = false });
            if (folders.Count == 0) return;
            string? destination = Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(folders[0]);
            if (destination == null) throw new IOException("Choose a local writable folder.");
            _busy = true; _cancel = new(); Show("download_tab");
            var result = await _cm.DownloadFirmwareToComputerAsync(_offer, destination, extractUpdateApp, Progress, _cancel.Token, _version);
            _message = $"Saved {result.Packages.Length} verified ZIPs to {result.Directory}. " +
                (extractUpdateApp ? result.UpdateApps.Length > 0 ? $"Extracted {result.UpdateApps.Length} UPDATE.APP files. " : "These ZIPs contain no UPDATE.APP. " : "") +
                "Computer only; nothing staged or installed on the phone.";
            Show("lasted_tab");
        }
        catch (OperationCanceledException) { _message = "Local download cancelled. No firmware sent to the phone."; Show("lasted_tab"); }
        catch (Exception e) { Error(e); }
        finally { _busy = false; _cancel?.Dispose(); _cancel = null; }
    }

    private async Task Stage()
    {
        if (_offer == null) return;
        _busy = true; _cancel = new(); _staged = null; Show("download_tab");
        try
        {
            _staged = await _cm.DownloadAndStageOfficialOtaAsync(_offer, CacheRoot, Progress, _cancel.Token, _version);
            Set("sysup_progress_download_label", "Verified");
            Set("sysup_progress_install_label", "Staged");
            Set("sysupdate_new_version_down", "Packages verified on the phone. Ready to install.");
            Set("sys_download_cancel_btn", _offer.Rollback ? "Erase and install" : "Install update");
            if (_renderer.Named.GetValueOrDefault("sys_download_cancel_btn") is Button readyButton) readyButton.IsEnabled = true;
        }
        catch (OperationCanceledException) { _message = "Download cancelled. No install requested."; Show("lasted_tab"); }
        catch (Exception e) { Error(e); }
        finally { _busy = false; _cancel.Dispose(); _cancel = null; }
    }

    private void Progress(OtaProgress progress)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (progress.Done != null && progress.Done != progress.Total && progress.Step == _progressStep &&
            now - _progressTick < System.Diagnostics.Stopwatch.Frequency / 10) return;
        _progressTick = now; _progressStep = progress.Step;
        Dispatcher.UIThread.Post(() =>
    {
        Set("sysupdate_new_version_down", progress.Step.StartsWith("Reading back", StringComparison.Ordinal) ? "Verifying package on the phone…" : progress.Step);
        bool transfer = progress.Step.StartsWith("Transferring", StringComparison.Ordinal) || progress.Step.StartsWith("Reading back", StringComparison.Ordinal);
        if (transfer)
        {
            Set("sys_download_cancel_btn", "Verifying…");
            if (_renderer.Named.GetValueOrDefault("sys_download_cancel_btn") is Button busyButton) busyButton.IsEnabled = false;
        }
        string barName = transfer ? "sysup_progress_install" : "sysup_progress_download";
        if (progress.Done is { } done && progress.Total is > 0)
        {
            double percent = Math.Clamp(100d * done / progress.Total.Value, 0, 100);
            if (_renderer.Named.GetValueOrDefault(barName) is DuiProgress bar) bar.Value = percent;
            Set(barName + "_label", $"{percent:0}%");
        }
    });
    }

    private async Task Install()
    {
        if (_staged == null || _installRequested) return;
        _busy = true;
        try
        {
            await _cm.InstallOfficialOtaAsync(_staged, Progress, _version);
            _installRequested = true;
            _message = "Recovery installation requested. Check the phone after restart to confirm the result.";
            Show("done_tab");
            // Only this offer's own cache files, after the successful native install acknowledgement.
            string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                System.Text.Json.JsonSerializer.Serialize(_offer!.Packages))))[..24];
            string directory = Path.Combine(CacheRoot, key);
            try { foreach (string file in Directory.EnumerateFiles(directory, "*.zip")) File.Delete(file); }
            catch (IOException e) { PortLog.Warn("Install accepted; cache cleanup failed: " + e.Message); }
            catch (UnauthorizedAccessException e) { PortLog.Warn("Install accepted; cache cleanup failed: " + e.Message); }
        }
        catch (Exception e) { Error(e); }
        finally { _busy = false; }
    }

    internal void Preview(string state)
    {
        if (App.RenderSkinPath == null) return;
        _device = DeviceSummary.FromFields(new Dictionary<int, object> { [56] = 1L, [54] = "2.0.1" });
        _current = "NAM-AL00 2.0.1.272(C00E260R2P2)";
        var versions = new OtaInstalledVersions("NAM-LGRP1-CHN 103.0.0.163", "NAM-AL00-CUST 103.0.0.160(C00)", "NAM-AL00-PRELOAD 103.0.0.7(C00R2)");
        _offer = new("NAM-AL00", _current, state == "rollback", new("NAM-AL00", "all-cn", "C00", versions),
            [new(versions.Base, "preview", ""), new(versions.Cust, "preview", ""), new(versions.Preload, "preview", "")]);
        if (state is "local" or "local-missing")
        {
            var local = new LocalFirmwareView("NOH-AN00", "4.2.0.196", "C00");
            if (state == "local-missing") local.PreviewMissingModel();
            Content = local;
            return;
        }
        if (state.StartsWith("custom"))
        { ShowCustom(new("NAM-AL00", _current, _offer.Target));
          if (state == "custom-advanced" && Content is CustomFirmwareView custom) custom.PreviewAdvanced();
          return; }
        Show(state switch { "offer" => "newversion_tab", "rollback" => "rollback_tip_tab", "switch" => "switch_tab", "progress" => "download_tab", _ => "lasted_tab" });
        if (state == "progress") Progress(new("Downloading update_full_base.zip", 55, 100));
    }

    private void Error(Exception e)
    {
        _message = e.Message;
        Show("err_tab");
    }
}
