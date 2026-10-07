using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using HiSuitePort.Core;
using System;

namespace HiSuitePort.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        try { FirmwareNetwork.Load(); }
        catch (Exception e) { PortLog.Error("Could not load network settings: " + e.Message); }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            PortLog.Error("fatal unhandled exception: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            PortLog.Error("unobserved task exception: " + e.Exception);
            e.SetObserved();
        };
        // offscreen self-verification: HiSuitePort.App --render-skin out.png
        int renderIdx = Array.IndexOf(args, "--render-skin");
        if (renderIdx >= 0 && renderIdx + 1 < args.Length)
        {
            App.RenderSkinPath = args[renderIdx + 1];
            if (renderIdx + 2 < args.Length) App.RenderPageName = args[renderIdx + 2];
            BuildAvaloniaApp(true).StartWithClassicDesktopLifetime(Array.Empty<string>());
            return;
        }
        BuildAvaloniaApp(false).StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp(bool headless)
    {
        var b = AppBuilder.Configure<App>();
        b = headless
            ? b.UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
            : b.UsePlatformDetect();
        return b.LogToTrace();
    }
}

internal static class AppBuilderExt
{
    public static AppBuilder If(this AppBuilder b, bool cond, Func<AppBuilder, AppBuilder> f)
        => cond ? f(b) : b;
}
