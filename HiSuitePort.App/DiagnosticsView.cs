using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HiSuitePort.Core;

namespace HiSuitePort.App;

/// <summary>Diagnostics page: live log viewer (level colouring) with filter
/// and "Save log file…" export to ~/Downloads for sharing.</summary>
public sealed class DiagnosticsView : UserControl
{
    private static readonly object Gate = new();
    private readonly TextBox _log = new()
    {
        IsReadOnly = true,
        FontFamily = new FontFamily("DejaVu Sans Mono, monospace"),
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 460,
    };
    private readonly TextBox _filter = new() { Watermark = "filter…", MinWidth = 260 };

    public DiagnosticsView()
    {
        var saveBtn = new Button
        {
            Content = "Save log file…",
            Classes = { "primary" },
        };
        var clearBtn = new Button { Content = "Clear view", Padding = new(10, 6) };
        saveBtn.Click += (_, _) => Save();
        clearBtn.Click += (_, _) => _log.Text = "";
        _filter.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) Render();
        };

        Content = new StackPanel
        {
            Spacing = 10,
            Margin = new(24, 16),
            Children =
            {
                new TextBlock { Text = "Diagnostics", Classes = { "h1" } },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { saveBtn, clearBtn, _filter },
                },
                new Border
                {
                    Classes = { "card" },
                    Child = _log,
                },
                new TextBlock
                {
                    Foreground = Brushes.Gray,
                    TextWrapping = TextWrapping.Wrap,
                    Text = "Enable verbose frame logging in ☰ → Settings, reproduce the " +
                           "problem, then press \"Save log file…\" and share the exported file.",
                },
            }
        };

        PortLog.Logged += _ => Avalonia.Threading.Dispatcher.UIThread.Post(Render);
        Render();
    }

    private void Render()
    {
        string filter = _filter.Text?.Trim() ?? "";
        var sb = new System.Text.StringBuilder();
        lock (Gate)
        {
            foreach (var e in PortLog.Snapshot())
            {
                string line = $"{e.Time:HH:mm:ss.fff} [{e.Level.ToString().ToLower(),-7}] {e.Message}";
                if (filter.Length > 0 && !line.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;
                sb.AppendLine(line);
            }
        }
        _log.Text = sb.ToString();
    }

    private void Save()
    {
        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                $"hisuite-port-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            PortLog.Export(path);
            _log.Text += $"\n--- log exported: {path} ---";
            PortLog.Info("log exported");
        }
        catch (Exception e)
        {
            _log.Text += $"\n--- export failed: {e.Message} ---";
        }
    }

    public void AppendLog(string message) { /* ConnectionManager feeds PortLog directly */ }
}
