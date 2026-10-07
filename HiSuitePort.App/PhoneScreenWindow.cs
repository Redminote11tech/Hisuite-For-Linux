using Avalonia.Controls;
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
    private bool _busy;
    private bool _closed;

    public PhoneScreenWindow()
    {
        Title = "Hisuite-For-Linux — Phone screen";
        Width = 400; Height = 760;
        _version = _manager.ConnectionVersion;
        var dock = new DockPanel();
        var footer = new StackPanel { Spacing = 6, Margin = new(12), Children =
        {
            _status,
            new TextBlock { Text = "Screen preview only. Operate the phone directly.", Foreground = Brushes.Gray },
        } };
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer); dock.Children.Add(_image); Content = dock;
        _timer.Tick += async (_, _) => await Capture();
        Opened += async (_, _) => { _timer.Start(); await Capture(); };
        Closed += (_, _) => { _closed = true; _timer.Stop(); _bitmap?.Dispose(); };
    }

    private async Task Capture()
    {
        if (_busy || _closed) return;
        if (!_manager.IsConnected || _manager.ConnectionVersion != _version)
        { _timer.Stop(); _status.Text = "Phone disconnected. Reconnect and reopen the preview."; return; }
        _busy = true;
        try
        {
            byte[] data = await _manager.ScreenshotAsync(_version);
            if (_closed || !_manager.IsConnected || _manager.ConnectionVersion != _version) return;
            using var stream = new MemoryStream(data);
            var bitmap = Bitmap.DecodeToWidth(stream, 500);
            _image.Source = bitmap;
            _bitmap?.Dispose(); _bitmap = bitmap;
            _status.Text = "Live screen preview";
        }
        catch (Exception e) { if (!_closed) _status.Text = "Preview unavailable: " + e.Message; }
        finally { _busy = false; }
    }
}
