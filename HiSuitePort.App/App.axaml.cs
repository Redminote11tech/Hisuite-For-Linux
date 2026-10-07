using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using HiSuitePort.App;
using HiSuitePort.Core;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("HiSuitePort.Core.Tests")]

namespace HiSuitePort.App;

public partial class App : Application
{
    public static string? RenderSkinPath;
    public static string? RenderPageName;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // a UI-thread exception must land in the session log, not kill the app
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            PortLog.Error("UI thread exception: " + e.Exception);
            e.Handled = true;
        };
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
            if (RenderSkinPath != null)
            {
                desktop.MainWindow.Opened += async (_, _) =>
                {
                    await Task.Delay(300);   // let images finish loading
                    var dump = new System.Text.StringBuilder();
                    Dump(desktop.MainWindow, 0, dump);
                    File.WriteAllText("/tmp/duitree.txt", dump.ToString());
                    var png = desktop.MainWindow.CaptureRenderedFrame();
                    if (png != null)
                    {
                        using var fs = File.Create(RenderSkinPath);
                        png.Save(fs);
                        Console.WriteLine($"render-skin: wrote {RenderSkinPath}");
                    }
                    desktop.Shutdown();
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static void Dump(Control c, int depth, System.Text.StringBuilder sb)
    {
        if (depth > 26) return;
        sb.Append(new string(' ', depth * 2));
        sb.AppendLine($"{c.GetType().Name} w={c.Bounds.Width:F0} h={c.Bounds.Height:F0} " +
                      $"x={c.Bounds.X:F0} y={c.Bounds.Y:F0} " +
                      $"mw={c.MinWidth:F0} margin={c.Margin}");
        if (c is Panel p)
            foreach (var child in p.Children) Dump(child, depth + 1, sb);
        else if (c is Border b && b.Child is Control bc) Dump(bc, depth + 1, sb);
        else if (c is ContentControl cc && cc.Content is Control cc2) Dump(cc2, depth + 1, sb);
        else if (c is Decorator d && d.Child is Control dc) Dump(dc, depth + 1, sb);
    }
}
