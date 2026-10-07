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
        instructions.SetAttributeValue("height", "60");
        var original = renderer.BuildElement(layout);
        _codeBox = (TextBox)renderer.Named["connect_code_edit"];
        _codeBox.MaxLength = 8;
        _codeBox.Watermark = "8-digit code";
        _connectBtn = (Button)renderer.Named["verify_connect_btn"];
        if (renderer.Named["usbverify_tip"] is TextBlock tip) _status = tip;
        _status.Text = "";
        renderer.Clicked += (name, _) => { if (name == "connect_wizard_close_btn" && !_busy) GoHome?.Invoke(); };
        Content = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Spacing = 12,
            Children =
            {
                new Border { Width = 662, Height = 452, Background = Brushes.White,
                    BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(1), Child = original },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { _serialBox, _refreshBtn, _usbBtn } }
            }
        };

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
        SetBusy(true);
        Status("connecting…");
        try
        {
            await ConnectionManager.Instance.ConnectAsync(
                _preparedSerial ?? (_serialBox.SelectedItem as string),
                code,
                string.IsNullOrWhiteSpace(_captureBox.Text) ? null : _captureBox.Text!.Trim());
            Status("connected");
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
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _connectBtn.IsEnabled = !busy;
        _refreshBtn.IsEnabled = !busy;
        _usbBtn.IsEnabled = !busy;
        _serialBox.IsEnabled = !busy;
    }

    private void Status(string text) => Avalonia.Threading.Dispatcher.UIThread.Post(
        () => _status.Text = text);
}
