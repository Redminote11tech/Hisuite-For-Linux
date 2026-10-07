using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HiSuitePort.App;

/// <summary>Shared scaffolding for list pages (toolbar + grid + status).</summary>
public class ListPage : UserControl
{
    protected int? LoadedConnectionVersion;
    protected static int CurrentVersion => ConnectionManager.Instance.ConnectionVersion;
    protected static bool IsCurrent(int version) => ConnectionManager.Instance.IsConnected && CurrentVersion == version;

    protected ListPage()
    {
        ConnectionManager.Instance.ConnectionChanged += connected =>
        {
            int version = CurrentVersion;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (CurrentVersion != version || ConnectionManager.Instance.IsConnected != connected) return;
                LoadedConnectionVersion = null;
                ResetDeviceData();
                Rows.Children.Clear();
                Status(connected ? "Connected. Select Refresh to load items." : "Phone disconnected. Select USB on Home to reconnect.");
            });
        };
    }

    protected virtual void ResetDeviceData() { }

    protected readonly StackPanel Rows = new() { Spacing = 2 };
    protected readonly TextBlock StatusBlock = new() { Foreground = Brushes.Gray, Text = "Connect your phone, then select Refresh to load items.", TextWrapping = TextWrapping.Wrap };

    protected void Status(string text)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) StatusBlock.Text = text;
        else Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusBlock.Text = text);
    }
    protected TextBox Search = new() { Watermark = "filter…", MinWidth = 300 };

    protected Control BuildShell(string title, params Control[] actions)
    {
        var bar = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var a in actions) { a.Margin = new(0, 0, 8, 8); bar.Children.Add(a); }
        bar.Children.Add(Search);
        Search.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) ApplyFilter();
        };
        return new StackPanel
        {
            Spacing = 12,
            Margin = new(24),
            Children =
            {
                new TextBlock { Text = title, Classes = { "h1" } },
                bar,
                new Border
                {
                    Classes = { "card" },
                    Child = new ScrollViewer { MaxHeight = 380, Content = Rows,
                        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto }
                },
                StatusBlock,
            }
        };
    }

    protected virtual void ApplyFilter() { }

    protected static Control Row(params Control[] cells)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        foreach (var c in cells) panel.Children.Add(c);
        return panel;
    }

    protected static TextBlock Cell(string text, int width, bool bold = false) =>
        new()
        {
            Text = text,
            Width = width,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

    protected static void Ui(Control c, System.Action action) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(action);
}
