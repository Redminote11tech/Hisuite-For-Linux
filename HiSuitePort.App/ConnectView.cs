using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HiSuitePort.Core;
using HiSuitePort.App.DuiLib;
using System.Xml.Linq;
using Avalonia;

namespace HiSuitePort.App;

/// <summary>Connect page with the same flow as the original: when a device is
/// detected the HiSuite agent is installed and launched automatically — only
/// then is the 8-digit code (which the freshly launched agent displays)
/// requested. No chicken-and-egg code entry.</summary>
public sealed class ConnectView : UserControl
{
    private readonly ComboBox _serialBox = new() { MinWidth = 260 };
    private readonly TextBox _codeBox = new() { Watermark = "8-digit verification code", MaxLength = 8 };
    private readonly TextBox _captureBox = new() { Watermark = "optional capture file (raw frames)" };
    private readonly Button _refreshBtn = new() { Content = "⟳", Padding = new(8, 8) };
    private readonly Button _connectBtn = new() { Content = "Connect", Classes = { "primary" } };
    private readonly Button _usbBtn = new() { Content = "Re-run agent setup", Padding = new(14, 8) };
    private readonly TextBlock _status = new() { Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };
    private readonly Border _page = new();
    private Control _codePage = null!;
    private Control _progressPage = null!;
    private DuiProgress? _progress;
    private bool _authenticating;
    private readonly Avalonia.Threading.DispatcherTimer _animation = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private bool _prepared;
    private bool _busy;
    private string? _preparedSerial;

    public event Action? GoHome;

    public ConnectView()
    {
        var skin = Path.Combine(AppContext.BaseDirectory, "Assets", "skin", "hisuite");
        var renderer = new DuiRenderer(skin);
        renderer.LoadDocument("connectionwizard.xml");
        var document = XDocument.Load(Path.Combine(skin, "connectionwizard.xml"));
        var tabs = document.Descendants().First(e => (string?)e.Attribute("name") == "connect_wizard_tablayout");
        var header = document.Root!.Elements().First(e => e.Name.LocalName == "VerticalLayout").Elements().First();
        var layout = new XElement("VerticalLayout", new XAttribute("width", 660), new XAttribute("height", 450),
            new XElement(header), new XElement(tabs.Elements().Last()));
        var codeRow = layout.Descendants().First(e => (string?)e.Attribute("name") == "connect_code_edit").Parent!;
        var instructions = codeRow.Parent!.Elements().First();

        var instruction = instructions.Descendants("Text").First(); instruction.SetAttributeValue("name", "code_instructions");
        var phoneArt = layout.Descendants("Control").First(e => (string?)e.Attribute("bkimage") == "connect_wizard_wifi_connect_step.png");
        phoneArt.SetAttributeValue("pos", "62,22,198,280"); // Float canvas starts after the right panel's 42px inset.
        var codeColumn = codeRow.Parent!; codeColumn.SetAttributeValue("height", "420");
        var original = renderer.BuildElement(layout);
        if (renderer.Named.GetValueOrDefault("code_instructions") is TextBlock instructionsText)
        { instructionsText.TextWrapping = TextWrapping.Wrap; instructionsText.LineHeight = 18; instructionsText.MaxWidth = 335; }
        _codePage = original;
        var connecting = tabs.Elements().First(e => e.Descendants().Any(c => (string?)c.Attribute("name") == "usb_connecting_progress"));
        _progressPage = renderer.BuildElement(new XElement("VerticalLayout", new XElement(header), new XElement(connecting)));
        _progress = renderer.Named["usb_connecting_progress"] as DuiProgress;
        _animation.Tick += (_, _) => { if (_progress != null) _progress.Value = (_progress.Value + 2) % 100; };
        DetachedFromVisualTree += (_, _) => _animation.Stop();
        _codeBox = (TextBox)renderer.Named["connect_code_edit"];
        _codeBox.MaxLength = 8;
        _codeBox.PasswordChar = '\0';
        _codeBox.Watermark = "8-digit code";
        _connectBtn = (Button)renderer.Named["verify_connect_btn"];
        if (renderer.Named["usbverify_tip"] is TextBlock tip) _status = tip;
        _status.Text = "";
        renderer.Clicked += (name, _) => { if (name == "connect_wizard_close_btn" && !_busy) GoHome?.Invoke(); };
        _page.Width = 662; _page.Height = 452; _page.Background = Brushes.White;
        _page.BorderBrush = Brushes.LightGray; _page.BorderThickness = new(1); _page.Child = original;
        _page.HorizontalAlignment = HorizontalAlignment.Center; _page.VerticalAlignment = VerticalAlignment.Center;
        Content = _page;
        // Device selection is only needed when several phones are attached.
        // Keep transport/setup controls out of the stock code-entry dialog.
        _serialBox.IsVisible = false;
        _page.Child = null;
        _serialBox.HorizontalAlignment = HorizontalAlignment.Left;
        _serialBox.VerticalAlignment = VerticalAlignment.Bottom;
        _serialBox.Margin = new(32, 0, 0, 20);
        _codePage = new Grid { Children = { original, _serialBox } };
        _page.Child = _codePage;

        _serialBox.SelectionChanged += (_, _) =>
        {
            if (_serialBox.SelectedItem as string != _preparedSerial)
            {
                _prepared = false;
                _preparedSerial = null;
                _codeBox.Text = "";
            }
        };
        _refreshBtn.Click += async (_, _) => await AutoBegin();
        _usbBtn.Click += async (_, _) =>
        {
            _prepared = false;
            await AutoBegin();
        };
        _connectBtn.Click += async (_, _) => await DoConnect();
        _codeBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter && !_busy && _codeBox.Text?.Length == 8)
                await DoConnect();
        };

        _codeBox.TextChanged += (_, _) => UpdateConnectEnabled();
        _connectBtn.IsEnabled = false;
        if (ConnectionManager.Instance.IsConnected)
        {
            Status("already connected");
        }
        else if (App.RenderSkinPath == null)
        {
            Status("looking for a device…");
            _ = AutoBegin();
        }
    }

    public async System.Threading.Tasks.Task RefreshSerials()
    {
        try
        {
            var devices = await ConnectionManager.Instance.ListDevicesAsync();
            _serialBox.ItemsSource = devices;
            if (devices.Count > 0) _serialBox.SelectedIndex = 0;
        }
        catch { }
    }

    /// <summary>Detect the device and auto-install/launch the agent.</summary>
    public async System.Threading.Tasks.Task AutoBegin()
    {
        if (_busy) return;
        SetBusy(true);
        _prepared = false;
        _preparedSerial = null;
        _codeBox.IsEnabled = false;
        try
        {
            var devices = await ConnectionManager.Instance.ListDevicesAsync();
            var selected = _serialBox.SelectedItem as string;
            _serialBox.IsVisible = devices.Count > 1;
            _serialBox.ItemsSource = devices;
            _serialBox.SelectedItem = selected != null && devices.Contains(selected) ? selected : devices.FirstOrDefault();
            if (devices.Count == 0)
            {
                Status("no device found — plug the phone in (USB debugging authorised)");
                return;
            }

            var serial = _serialBox.SelectedItem as string ?? devices[0];
            Status($"device found: {serial} — installing/launching the HiSuite agent…");
            bool up = await ConnectionManager.Instance.PrepareDeviceAsync(serial,
                log: m => Status(m));
            if (!up)
            {
                Status("agent setup failed — plug out/in and retry (see Diagnostics)");
                return;
            }

            _prepared = true;
            _preparedSerial = serial;
            _codeBox.IsEnabled = true;
            _codeBox.Focus();
            Status("ready — enter the 8-digit verification code now shown on the phone");
        }
        catch (Exception e) { Status($"failed: {e.Message}"); }
        finally { SetBusy(false); }
    }

    private async System.Threading.Tasks.Task DoConnect()
    {
        if (_busy) return;
        if (!_prepared || _preparedSerial != _serialBox.SelectedItem as string)
        {
            await AutoBegin();
            return;
        }
        var code = _codeBox.Text?.Trim() ?? "";
        if (code.Length != 8 || code.Any(c => c < '0' || c > '9'))
        { Status("enter the 8-digit code"); return; }
        _authenticating = true;
        SetBusy(true);
        Status("connecting…");
        try
        {
            await ConnectionManager.Instance.ConnectAsync(
                _preparedSerial ?? (_serialBox.SelectedItem as string),
                code,
                string.IsNullOrWhiteSpace(_captureBox.Text) ? null : _captureBox.Text!.Trim());
            Status("connected");
            _codeBox.Text = "";
            GoHome?.Invoke();
        }
        catch (AuthRejected)
        {
            Status("code rejected — enter the new code shown on the phone");
            _codeBox.Text = "";
        }
        catch (Exception e)
        {
            Status($"failed: {e.Message}");
        }
        finally { _authenticating = false; SetBusy(false); }
    }

    internal void PreviewConnecting()
    {
        if (App.RenderSkinPath == null) throw new InvalidOperationException("Render mode required.");
        _page.Child = _progressPage; if (_progress != null) _progress.Value = 33;
    }

    private void UpdateConnectEnabled() => _connectBtn.IsEnabled = !_busy && _prepared &&
        _codeBox.Text?.Length == 8 && _codeBox.Text.All(c => c >= '0' && c <= '9');

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UpdateConnectEnabled();
        _page.Child = busy && _authenticating ? _progressPage : _codePage;
        if (busy && _authenticating) _animation.Start(); else _animation.Stop();
        _refreshBtn.IsEnabled = !busy;
        _usbBtn.IsEnabled = !busy;
        _serialBox.IsEnabled = !busy;
    }

    private void Status(string text) => Avalonia.Threading.Dispatcher.UIThread.Post(
        () => _status.Text = text);
}
