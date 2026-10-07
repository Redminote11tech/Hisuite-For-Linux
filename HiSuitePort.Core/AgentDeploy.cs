using System.Diagnostics;

namespace HiSuitePort.Core;

/// <summary>Deploys the bundled HiSuite device agent to the phone the same way
/// Windows HiSuite does: check → push → install → launch → wait for the
/// loopback listener on tcp:9987.</summary>
public static class AgentDeploy
{
    public const string Package = "com.huawei.hisuite";

    /// <summary>Locate the bundled HiSuite.apk (installed package, app assets,
    /// or the development tree).</summary>
    public static string? FindApk()
    {
        string[] candidates =
        {
            "/opt/hisuite-port/HiSuite.apk",
            Path.Combine(AppContext.BaseDirectory, "Assets", "HiSuite.apk"),
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        // development tree: walk up from the binary looking for extracted/
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
        {
            string dev = Path.Combine(dir.FullName, "extracted", "APK", "HiSuite.apk");
            if (File.Exists(dev)) return dev;
        }
        return null;
    }

    private static (int Code, string Out, string Err) Adb(string? serial, params string[] args)
    {
        var psi = new ProcessStartInfo("adb")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        if (!string.IsNullOrEmpty(serial))
        {
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(serial);
        }
        foreach (var a in args) psi.ArgumentList.Add(a);
        return AdbProcess.Run(psi, 120_000);
    }

    public static bool IsInstalled(string? serial)
    {
        var (code, output, _) = Adb(serial, "shell", "pm", "path", Package);
        return code == 0 && output.Contains("package:");
    }

    /// <summary>Push + install the bundled agent. The phone may show an
    /// "install via USB" confirmation — the caller should tell the user.</summary>
    public static bool Install(string? serial, string apkPath, Action<string>? log = null)
    {
        log?.Invoke($"installing HiSuite agent apk ({new FileInfo(apkPath).Length / 1024 / 1024} MB) " +
                    "— confirm on the phone if it asks…");
        // adb install streams a LOCAL file itself — no separate push needed
        var install = Adb(serial, "install", "-r", "-g", apkPath);
        if (install.Code != 0)
        {
            log?.Invoke($"install failed: {(install.Err.Length > 0 ? install.Err : install.Out).Trim()}");
            return false;
        }
        log?.Invoke("agent installed");
        return true;
    }

    public static void Launch(string? serial)
    {
        Adb(serial, "shell", "monkey", "-p", Package,
            "-c", "android.intent.category.LAUNCHER", "1");
    }

    /// <summary>Quick check that the agent's loopback listener answers AT.</summary>
    public static bool ProbeListener(int localPort)
    {
        try
        {
            using var transport = Transport.Connect("127.0.0.1", localPort, timeoutMs: 4000);
            transport.AtCommand(ProtocolConsts.AtSetProto);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Full ensure flow: install if missing, launch, wait for the
    /// listener. Returns false if the agent is still unreachable.</summary>
    public static bool EnsureRunning(string? serial, int localPort,
        Action<string>? log = null, int timeoutSeconds = 30)
    {
        if (!IsInstalled(serial))
        {
            var apk = FindApk();
            if (apk == null)
            {
                log?.Invoke("HiSuite agent apk not found next to the app — cannot auto-install.");
                return false;
            }
            if (!Install(serial, apk, log)) return false;
        }
        if (!ProbeListener(localPort))
        {
            log?.Invoke("launching HiSuite agent on the phone…");
            Launch(serial);
        }
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (ProbeListener(localPort)) return true;
            Thread.Sleep(1000);
            if (!ProbeListener(localPort) && DateTime.UtcNow < deadline)
                Launch(serial);   // keep nudging until the listener is up
        }
        return ProbeListener(localPort);
    }
}
