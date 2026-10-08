using Avalonia.Controls;
using Avalonia;
using HiSuitePort.App.DuiLib;
using System.Xml.Linq;
using HiSuitePort.Core;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace HiSuitePort.App;

/// <summary>A live, read-only phone display; capture is never confused with input control.</summary>
public sealed class PhoneScreenWindow : Window
{
    private readonly ConnectionManager _manager = ConnectionManager.Instance;
    private readonly int _version;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _status = new() { Text = "Loading phone screen…", TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private Bitmap? _bitmap;
    private byte[]? _frame;
    private readonly LayoutTransformControl _rotationHost = new();
    private bool _busy;
    private bool _closed;
    private bool _paused;
    private double _rotation;

    public PhoneScreenWindow()
    {
        Title = "Hisuite-For-Linux — Phone screen";
        Width = 400; Height = 760;
        _version = _manager.ConnectionVersion;
        Background = new SolidColorBrush(Color.Parse("#181818"));
        var dock = new DockPanel { Background = Background };
        var renderer = new DuiRenderer(SkinPages.Root);
        renderer.LoadDocument("full_screen_play.xml");
        var controls = new StackPanel { Spacing = 24, Width = 50, VerticalAlignment = VerticalAlignment.Center };
        foreach (string name in new[] { "btn_play", "btn_resume", "btn_left", "btn_right", "btn_screenshot", "btn_exit" })
        {
            var xml = new XElement(renderer.NamedXml[name == "btn_resume" ? "btn_play" : name]);
            xml.SetAttributeValue("name", name);
            if (name == "btn_resume")
            {
                xml.SetAttributeValue("normalimage", "file='full_play_nor.png'");
                xml.SetAttributeValue("hotimage", "file='full_play_hover.png'");
                xml.SetAttributeValue("pushedimage", "file='full_play_hover.png'");
                xml.SetAttributeValue("tooltip", "Resume"); xml.Attribute("tooltipid")?.Remove();
            }
            xml.Attribute("pos")?.Remove(); xml.Attribute("float")?.Remove();
            xml.SetAttributeValue("width", name == "btn_exit" ? "40" : "30"); xml.SetAttributeValue("height", name == "btn_exit" ? "40" : "30");
            var button = (Button)renderer.BuildElement(xml);
            button.Width = name == "btn_exit" ? 40 : 30; button.Height = button.Width;
            button.HorizontalAlignment = HorizontalAlignment.Center;
            button.IsVisible = name != "btn_resume";
            controls.Children.Add(button);
        }
        renderer.Clicked += async (name, _) =>
        {
            if (name == "btn_exit") Close();
            else if (name is "btn_play" or "btn_resume")
            {
                _paused = !_paused;
                renderer.Named["btn_play"].IsVisible = !_paused; renderer.Named["btn_resume"].IsVisible = _paused;
                _status.Text = _paused ? "Screen preview paused" : "Live screen preview";
                if (!_paused) await Capture();
            }
            else if (name is "btn_left" or "btn_right")
            {
                _rotation += name == "btn_left" ? -90 : 90;
                _rotationHost.LayoutTransform = new RotateTransform(_rotation);
            }
            else if (name == "btn_screenshot") await SaveCurrentFrame();
        };
        DockPanel.SetDock(controls, Dock.Left); dock.Children.Add(controls);
        var footer = new StackPanel { Spacing = 6, Margin = new(12), Children =
        {
            _status,
            new TextBlock { Text = "Screen preview only. Operate the phone directly.", Foreground = Brushes.Gray },
        } };
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer); _rotationHost.Child = _image; dock.Children.Add(_rotationHost); Content = dock;
        _status.Foreground = Brushes.White;
        _timer.Tick += async (_, _) => await Capture();
        Opened += async (_, _) => { _timer.Start(); await Capture(); };
        Closed += (_, _) => { _closed = true; _timer.Stop(); _bitmap?.Dispose(); };
    }

    private async Task SaveCurrentFrame()
    {
        try
        {
            if (_frame == null) return;
            string dir = PortSettings.Load().ScreenshotDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "HiSuite");
            Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(Path.Combine(dir, $"Screenshot_{DateTime.Now:yyyyMMdd_HHmmss_fff}.jpg"), _frame);
            _status.Text = "Screenshot saved";
        }
        catch (Exception e) { _status.Text = "Screenshot unavailable: " + e.Message; }
    }

    private async Task Capture()
    {
        if (_busy || _closed || _paused) return;
        if (!_manager.IsConnected || _manager.ConnectionVersion != _version)
        { _timer.Stop(); _status.Text = "Phone disconnected. Reconnect and reopen the preview."; return; }
        _busy = true;
        try
        {
            byte[] data = await _manager.ScreenshotAsync(_version);
            if (_closed || !_manager.IsConnected || _manager.ConnectionVersion != _version) return;
            using var stream = new MemoryStream(data);
            var bitmap = Bitmap.DecodeToWidth(stream, 500);
            _frame = data;
            _image.Source = bitmap;
            _bitmap?.Dispose(); _bitmap = bitmap;
            _status.Text = "Live screen preview";
        }
        catch (Exception e) { if (!_closed) _status.Text = "Preview unavailable: " + e.Message; }
        finally { _busy = false; }
    }
}
