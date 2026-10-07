using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;

namespace HiSuitePort.App;

/// <summary>Native, scrollable firmware workflow using the HiSuite palette.
/// Search, package selection, local extraction and update progress share a
/// layout that does not depend on fixed-size Windows dialog coordinates.</summary>
public sealed class FirmwareToolsView : UserControl
{
    private static string SkinRoot => Path.Combine(
        AppContext.BaseDirectory, "Assets", "skin", "hisuite");

    private readonly DuiRenderer _r = new(SkinRoot);
    private Panel? _tabHost;
    private readonly Dictionary<string, Control> _tabs = new();

    // injected functional controls (live in the switch_tab content slot)
    private readonly TextBox _modelBox = new() { Watermark = "model (e.g. NAM-AL00)", MinWidth = 150 };
    private readonly ListBox _results = new() { MinHeight = 96 };
    private readonly TextBox _localPath = new() { Watermark = "UPDATE.APP / full OTA zip", MinWidth = 260 };
    private readonly TextBlock _summary = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(Color.FromRgb(0x00, 0x00, 0x00)),
        FontSize = 12,
    };
    private readonly CheckBox _skipApproval = new()
    {
        Content = "Skip catalogue check",
        IsChecked = false,
        FontSize = 11,
    };
    private readonly CheckBox _rollback = new() { Content = "Downgrade", IsChecked = false, FontSize = 11 };
    private readonly CheckBox _dryRun = new() { Content = "Dry run", IsChecked = false, FontSize = 11 };
    private readonly CheckBox _extractOnly = new()
    {
        Content = "Extract to PC only",
        IsChecked = false,
        FontSize = 11,
    };
    private readonly Button _extractBtn = new() { Content = "Extract…", IsVisible = false };
    private readonly TextBox _urlBox = new()
    {
        Watermark = "or paste a firmware URL (dbankcdn / listing site)",
        MinWidth = 300,
    };
    private readonly Button _verifyUrlBtn = new() { Content = "Verify URL" };

    private sealed record Hit(string Source, string BuildName, string Date,
        string ModelCust, IReadOnlyList<string> FilelistUrls);
    private List<Hit> _hits = new();
    private Hit? _selected;
    private readonly List<string> _downloadedFiles = new();
    private FirmwareInfo? _info;
    private bool _approved;
    private bool _rollbackConfirmed;
    private bool _busy;

    /// <summary>Raised when the dialog's close/back buttons want the home page.</summary>
    public event Action? GoHome;

    public FirmwareToolsView()
    {
        _tabHost = new StackPanel();
        var back = new Button { Content = "Back to Home" };
        back.Click += (_, _) => { if (!_busy) GoHome?.Invoke(); };
        Content = new Border
        {
            Classes = { "card" }, Margin = new Thickness(24),
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new DockPanel { Children =
                    {
                        back,
                        new TextBlock { Text = "System Update", FontSize = 24,
                            FontWeight = FontWeight.SemiBold, Margin = new Thickness(20, 0, 0, 0) }
                    } },
                    new TextBlock { Text = "Firmware tools · Official upgrade and rollback are currently validated in the CLI; this screen uses the legacy flow.",
                        Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap },
                    _tabHost
                }
            }
        };
        foreach (var option in new[] { _skipApproval, _rollback, _dryRun, _extractOnly })
            option.Margin = new Thickness(0, 0, 16, 0);
        InjectSwitchContent();
        AddStatusTab("query_tab", "Searching firmware…", Array.Empty<string>());
        AddStatusTab("lasted_tab", "Firmware search", new[] { "label_sysupdate_alreadyversion", "sysupdate_cur_ver_already" });
        AddStatusTab("err_tab", "Unable to continue", new[] { "sysupexception_name" });
        AddStatusTab("done_tab", "Transfer complete", new[] { "sysupdate_cur_ver", "devicerebooting" });
        var warning = AddStatusTab("rollback_tip_tab", "Confirm downgrade", Array.Empty<string>());
        warning.Children.Insert(1, new TextBlock { Text = "A downgrade can erase device data. Back up your files and confirm that this firmware matches your model and region.", TextWrapping = TextWrapping.Wrap });
        var confirm = new Button { Content = "Confirm downgrade", Classes = { "primary" } };
        confirm.Click += async (_, _) => { _rollbackConfirmed = true; await BeginUpgrade(); };
        warning.Children.Add(confirm);
        var progress = AddStatusTab("download_tab", "Updating your device", new[] { "sysupdate_new_version_down" });
        foreach (var step in new[] { "download", "install" })
        {
            var label = new TextBlock { Text = step == "download" ? "Download package" : "Transfer to phone" };
            _r.Named["sysup_" + step + "_label"] = label;
            progress.Children.Add(label);
            var bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 8 };
            _r.Named["sysup_progress_" + step] = bar;
            progress.Children.Add(bar);
            var value = new TextBlock();
            _r.Named["sysup_progress_" + step + "_label"] = value;
            progress.Children.Add(value);
        }
        ShowTab("switch_tab");
    }

    private StackPanel AddStatusTab(string name, string title, string[] labels)
    {
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 20 });
        foreach (var label in labels)
        {
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
            _r.Named[label] = text;
            panel.Children.Add(text);
        }
        if (name != "download_tab" && name != "query_tab")
        {
            var back = new Button { Content = "Back to firmware" };
            back.Click += (_, _) => { if (!_busy) ShowTab("switch_tab"); };
            panel.Children.Add(back);
        }
        _tabs[name] = panel;
        return panel;
    }

    private void ShowTab(string name)
    {
        if (_tabHost == null) return;
        _tabHost.Children.Clear();
        _tabHost.Children.Add(_tabs[name]);
    }

    private void InjectSwitchContent()
    {
        var searchBtn = new Button { Content = "Search", Classes = { "primary" } };
        var scanBtn = new Button { Content = "Scan CDN" };
        searchBtn.Click += async (_, _) => await SearchFirmware();
        scanBtn.Click += async (_, _) => await ScanCdn();
        _results.Height = 120;
        _results.SelectionChanged += async (_, _) =>
        {
            if (_busy) return;
            int idx = _results.SelectedIndex;
            _approved = false;
            _info = null;
            if (idx < 0 || idx >= _hits.Count) { _selected = null; return; }
            _localPath.Text = "";
            _selected = _hits[idx];
            _rollbackConfirmed = false;
            await VerifySelection();
        };
        var chooseBtn = new Button { Content = "Choose file…" };
        chooseBtn.Click += async (_, _) => await PickLocalFile();
        _extractBtn.Click += async (_, _) => await ExtractAll();
        _verifyUrlBtn.Click += async (_, _) => await VerifyUrl();
        _extractOnly.IsCheckedChanged += (_, _) => _extractBtn.IsVisible = _extractOnly.IsChecked == true;
        _localPath.TextChanged += (_, _) =>
        {
            _selected = null; _approved = false; _info = null;
            _rollbackConfirmed = false; SummarizeLocal();
        };
        var upgrade = new Button { Content = "Update", Classes = { "primary" } };
        upgrade.Click += async (_, _) => await BeginUpgrade();
        _tabs["switch_tab"] = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { _modelBox, searchBtn, scanBtn } },
                _results,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { _urlBox, _verifyUrlBtn } },
                new TextBlock { Text = "Local firmware", FontWeight = FontWeight.SemiBold },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { _localPath, chooseBtn, _extractBtn } },
                new WrapPanel { Orientation = Orientation.Horizontal,
                    Children = { _skipApproval, _rollback, _dryRun, _extractOnly } },
                _summary,
                upgrade,
            }
        };
    }

    private void OnSkinClick(string name, Control ctl)
    {
        switch (name)
        {
            case "closebtn":
                if (_busy) return;
                GoHome?.Invoke();
                break;
            case "sys_query_cancel_btn":
                ShowTab("switch_tab");
                break;
            case "sys_iknow_btn":
                ShowTab("switch_tab");
                break;
            case "sysupdate_switch_update_btn":
                _ = BeginUpgrade();
                break;
            case "sysupdate_previous_btn":
                if (!_busy) GoHome?.Invoke();
                break;
            case "sys_confirm_btn_download":
                ShowTab("switch_tab");
                break;
            case "sys_confirm_btn":
                if (!_busy) GoHome?.Invoke();
                break;
            case "rollback_btn":
                _rollbackConfirmed = true;
                _ = BeginUpgrade();
                break;
            // the dialog's own min buttons: no window handle here — ignore
        }
    }

    // -- search ----------------------------------------------------------------
    private void Log(string text) => _summary.Text = text;

    private async System.Threading.Tasks.Task SearchFirmware()
    {
        if (_busy) return;
        string model = _modelBox.Text?.Trim() ?? "";
        if (model.Length == 0)
        {
            var m = System.Text.RegularExpressions.Regex.Match(
                DeviceSummary(), @"model:\s*([\w-]+)");
            model = m.Success ? m.Groups[1].Value : "";
        }
        if (model.Length == 0) { Log("type a model to search (or connect the device)"); return; }

        ShowTab("query_tab");
        _busy = true;
        var cacheDir = Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.UserProfile), ".local", "share", "hisuite-port");
        try
        {
            var team = await FirmwareSearch.SearchAsync(model,
                Path.Combine(cacheDir, "firmwards.hash"));
            var user = await UserSubmissions.SearchAsync(model,
                Path.Combine(cacheDir, "usersub_firmwards.hash"));

            _hits.Clear();
            _results.Items.Clear();
            foreach (var r in team.OrderByDescending(r => r.Date))
                _hits.Add(new Hit("Team MT", r.BuildName, r.Date,
                    r.ModelCust, new[] { r.FilelistUrl }));
            foreach (var r in user.OrderByDescending(r =>
                     r.Packages.Count > 0 ? r.Packages[0].Name : ""))
                _hits.Add(new Hit("User", r.CustVendor + " — " +
                    string.Join(" / ", r.Packages.Select(p => p.Name)),
                    "", r.Model, r.Packages.Select(p => p.FilelistUrl).ToList()));

            foreach (var h in _hits)
                _results.Items.Add($"[{h.Source}] {h.BuildName}  ({h.ModelCust})");

            if (_hits.Count == 0)
            {
                ShowTab("lasted_tab");
                SetNamedText("label_sysupdate_alreadyversion",
                    $"no firmware found for {model} in either database");
                SetNamedText("sysupdate_cur_ver_already",
                    "use a URL from a firmware listing site with the CDN scanner, or a local file");
            }
            else
            {
                Log($"{_hits.Count} builds found ({team.Count} archive + {user.Count} " +
                    "user-submitted) — pick one, then Update installs it.");
                ShowTab("switch_tab");
            }
        }
        catch (Exception e)
        {
            ShowTab("err_tab");
            SetNamedText("sysupexception_name", "search failed: " + e.Message);
        }
        finally { _busy = false; }
    }

    private async System.Threading.Tasks.Task ScanCdn()
    {
        if (_busy) return;
        string seed = _selected?.FilelistUrls[0] ?? "";
        if (seed.Length == 0) { Log("select a build first — the scanner needs a v-shaped seed URL"); return; }
        ShowTab("query_tab");
        _busy = true;
        try
        {
            var parsed = FirmwareScan.SeedFromUrl(seed);
            int start = parsed?.SeedVersion ?? 0;
            var hits = await FirmwareScan.ScanAsync(seed, start, 500, concurrency: 6);
            int added = 0;
            foreach (var h in hits)
            {
                if (_hits.Any(x => x.FilelistUrls.Contains(h.FilelistUrl))) continue;
                _hits.Add(new Hit("CDN", $"v{h.VersionId} — {h.Package}",
                    "", $"{h.Size / 1048576.0:F0} MB", new[] { h.FilelistUrl }));
                _results.Items.Add($"[CDN] v{h.VersionId} — {h.Package}  ({h.Size / 1048576.0:F0} MB)");
                added++;
            }
            Log(added == 0 ? "scan finished — no new builds found."
                : $"{added} new build(s) added — pick one.");
            ShowTab("switch_tab");
        }
        catch (Exception e)
        {
            ShowTab("err_tab");
            SetNamedText("sysupexception_name", "scan failed: " + e.Message);
        }
        finally { _busy = false; }
    }

    /// <summary>Manual mode: verify a pasted firmware URL (dbankcdn or any
    /// listing-site link) and treat it as the selected build.</summary>
    private async System.Threading.Tasks.Task VerifyUrl()
    {
        if (_busy) return;
        _approved = false;
        _info = null;
        _selected = null;
        _localPath.Text = "";
        string url = _urlBox.Text?.Trim() ?? "";
        if (url.Length == 0) { Log("paste a firmware URL first"); return; }
        _busy = true;
        Log("resolving package + approval…");
        try
        {
            _info = await Firmware.InspectAsync(url);
            if (_info.PackageUrl == null)
                throw new ProtocolException("could not resolve the package URL");
            _approved = _info.VersionId != null && await Firmware.ApprovedForInstallationAsync(
                _info.VersionId, LoadTemplate());
            _selected = new Hit("URL", System.IO.Path.GetFileName(_info.PackageUrl),
                "", url, new[] { url });
            _rollbackConfirmed = false;
            Log($"package:   {_info.PackageUrl}\n" +
                $"versionID: {_info.VersionId ?? "-"}  approval: " +
                (_info.VersionId != null
                    ? (_approved ? "APPROVED" : "NOT approved — tick “Skip catalogue check”")
                    : "N/A (user-submitted — recovery verifies the signature)") +
                $"\nsize: {_info.Size} B   md5: {_info.Md5 ?? "-"}\n" +
                "press Update to download and install.");
        }
        catch (Exception e) { Log("URL verify failed: " + e.Message); }
        finally { _busy = false; }
    }

    private async System.Threading.Tasks.Task VerifySelection()
    {
        if (_selected == null) return;
        _busy = true;
        Log("resolving package + approval…");
        try
        {
            _info = await Firmware.InspectAsync(_selected.FilelistUrls[0]);
            _approved = false;
            bool approved = _info.VersionId != null && await Firmware.ApprovedForInstallationAsync(
                _info.VersionId, LoadTemplate());
            _approved = approved;
            Log($"selected: {_info.PackageUrl}\n" +
                $"versionID: {_info.VersionId ?? "-"}  approval: " +
                (_info.VersionId != null
                    ? (approved ? "APPROVED" : "NOT approved — tick “Skip catalogue check”")
                    : "N/A (user-submitted — recovery verifies the signature)") +
                $"\nsize: {_info.Size} B   md5: {_info.Md5 ?? "-"}");
        }
        catch (Exception e) { Log("verify failed: " + e.Message); }
        finally { _busy = false; }
    }

    private static string LoadTemplate()
    {
        var asm = typeof(Firmware).Assembly;
        using var stream = asm.GetManifestResourceStream(
            "HiSuitePort.Core.templates.romapprovedjson.json");
        using var reader = new StreamReader(stream!);
        return reader.ReadToEnd();
    }

    private static string DeviceSummary()
    {
        // cheap: the ConnectionManager logs the device line; the model box is
        // prefilled by MainWindow instead — empty fallback here
        return "";
    }

    public void PrefillModel(string model)
    {
        if (_modelBox.Text is null or "" && model.Length > 0) _modelBox.Text = model;
    }

    // -- local file ------------------------------------------------------------
    private async System.Threading.Tasks.Task PickLocalFile()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = "Choose an UPDATE.APP or an OTA package zip",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Huawei firmware") { Patterns = new[] { "*.app", "*.zip" } },
                    new FilePickerFileType("All files") { Patterns = new[] { "*" } },
                },
            });
        if (files.Count == 0) return;
        string? path = files[0].TryGetLocalPath();
        if (path == null) return;
        _localPath.Text = path;
    }

    private void SummarizeLocal()
    {
        string path = _localPath.Text?.Trim() ?? "";
        if (path.Length == 0) return;
        if (!File.Exists(path)) { Log("file not found: " + path); return; }
        if (path.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var app = UpdateAppFile.Parse(path);
                Log($"UPDATE.APP ok: {app.Entries.Count} chunks, " +
                    $"{app.PayloadSize / 1048576.0:F0} MB payload — " +
                    string.Join(", ", app.Entries.Take(8).Select(e => e.Name)));
            }
            catch (Exception e) { Log("not a readable UPDATE.APP: " + e.Message); }
        }
        else Log("local package: " + path);
    }

    private async System.Threading.Tasks.Task ExtractAll()
    {
        string path = _localPath.Text?.Trim() ?? "";
        if (path.Length == 0 || !File.Exists(path)) { Log("choose an UPDATE.APP first"); return; }
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "Extract images into…" });
        if (folders.Count == 0) return;
        string? outDir = folders[0].TryGetLocalPath();
        if (outDir == null) return;
        try
        {
            int written = await System.Threading.Tasks.Task.Run(() =>
                UpdateAppFile.ExtractAll(path, outDir));
            Log($"extracted {written} images to {outDir}");
        }
        catch (Exception e) { Log("extract failed: " + e.Message); }
    }

    // -- upgrade ---------------------------------------------------------------
    private async System.Threading.Tasks.Task BeginUpgrade()
    {
        if (_busy) return;
        if (_extractOnly.IsChecked == true) { await ExtractAll(); return; }
        string local = _localPath.Text?.Trim() ?? "";
        bool fromLocal = local.Length > 0 && File.Exists(local);
        if (!fromLocal && _selected == null)
        {
            ShowTab("err_tab");
            SetNamedText("sysupexception_name", "pick a build from the list or choose a local file first");
            return;
        }
        if (!ConnectionManager.Instance.IsConnected)
        {
            ShowTab("err_tab");
            SetNamedText("sysupexception_name", "the device is not connected — connect it first");
            return;
        }
        if (_rollback.IsChecked == true && !_rollbackConfirmed)
        {
            ShowTab("rollback_tip_tab");
            return;
        }

        bool rollback = _rollback.IsChecked == true;
        bool dryRun = _dryRun.IsChecked == true;
        bool skip = _skipApproval.IsChecked == true;
        if (!fromLocal && _selected != null && !_approved && !skip)
        {
            ShowTab("err_tab");
            SetNamedText("sysupexception_name",
                "Catalogue check did not approve this build — tick “Skip catalogue check” to continue to device authorization " +
                "(device-specific Huawei authorization is still required)");
            return;
        }

        _busy = true;
        ShowTab("download_tab");
        SetNamedText("sysupdate_new_version_down", "");
        try
        {
            if (fromLocal)
            {
                // local file: no download stage — straight to push + 451
                Stage(1);
                SetStageText("sysup_progress_install_label", "pushing…");
                var (ok, steps) = await ConnectionManager.Instance.InstallLocalPackageAsync(
                    local, rollback: rollback, dryRun: dryRun,
                    progress: p => InstallProgress(p));
                Stage(2);
                Finish(ok, dryRun, steps, rollback, local);
            }
            else
            {
                // download the selected build (all packages of the row)
                Stage(0);
                _downloadedFiles.Clear();
                var selected = _selected!;
                var versionIds = new List<string?>();
                foreach (var pkgUrl in selected.FilelistUrls)
                {
                    var meta = await Firmware.InspectAsync(pkgUrl);
                    if (meta.PackageUrl == null)
                        throw new ProtocolException(
                            "could not resolve the package URL for " + pkgUrl);
                    string dest = Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.UserProfile), "Downloads",
                        "HiSuite", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(pkgUrl)))[..16],
                        Path.GetFileName(new Uri(meta.PackageUrl).AbsolutePath));
                    long total = meta.Size > 0 ? meta.Size : 0;
                    string result = await Firmware.DownloadPackageAsync(meta.PackageUrl, dest,
                        (done, tot) =>
                        {
                            long t = tot ?? total;
                            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            {
                                SetProgress("sysup_progress_download", t > 0 ? 100.0 * done / t : 0);
                                SetStageText("sysup_progress_download_label",
                                    t > 0 ? $"{100.0 * done / t:F0}%" : $"{done} B");
                            });
                        });
                    if (meta.Md5 != null || meta.Sha256 != null)
                    {
                        var (hashOk, _, _) = await PackageVerify.VerifyAsync(result, meta.Md5, meta.Sha256);
                        if (!hashOk)
                        {
                            ShowTab("err_tab");
                            SetNamedText("sysupexception_name",
                                "download corrupted (hash mismatch) — refusing to install");
                            return;
                        }
                    }
                    _downloadedFiles.Add(result);
                    versionIds.Add(meta.VersionId);
                }

                Stage(1);
                var (ok, steps) = await ConnectionManager.Instance.OtaInstallChainAsync(
                    _downloadedFiles, reboot: !dryRun, rollback: rollback, dryRun: dryRun,
                    progress: p => InstallProgress(p), versionIds: versionIds);
                Stage(2);
                Finish(ok, dryRun, steps, rollback, selected.BuildName);
            }
        }
        catch (Exception e)
        {
            ShowTab("err_tab");
            SetNamedText("sysupexception_name", "upgrade failed: " + e.Message);
        }
        finally { _busy = false; }
    }

    private void InstallProgress((string Step, long? Done, long? Total) p)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (p.Done != null && p.Total is > 0)
            {
                SetProgress("sysup_progress_install", 100.0 * p.Done.Value / p.Total.Value);
                SetStageText("sysup_progress_install_label", $"{100.0 * p.Done.Value / p.Total.Value:F0}%");
            }
            else if (!string.IsNullOrEmpty(p.Step))
            {
                SetStageText("sysup_progress_install_label", p.Step.Length > 24 ? p.Step[..24] + "…" : p.Step);
            }
        });
    }

    private void Finish(bool ok, bool dryRun, IReadOnlyList<string> steps,
        bool rollback, string what)
    {
        if (dryRun)
        {
            ShowTab("done_tab");
            SetNamedText("sysupdate_cur_ver", $"DRY RUN complete — {what} pushed, nothing flashed");
            SetNamedText("devicerebooting", "");
            return;
        }
        if (ok)
        {
            ShowTab("done_tab");
            SetNamedText("sysupdate_cur_ver", what);
            // the skin's own rollback tip control ships visible="false" (the
            // renderer skips hidden elements), so fold the advice into the
            // visible status label instead
            SetNamedText("devicerebooting",
                rollback
                    ? "设备正在重启… (rollback — keep the phone plugged in; after a rollback " +
                      "the phone may re-download the newer build — disable WLAN auto-download " +
                      "and night installs if you want to stay on the old version)"
                    : "设备正在重启… (keep the phone plugged in until the flash finishes)");
        }
        else
        {
            ShowTab("err_tab");
            SetNamedText("sysupexception_name", "device refused cmd 451 — see the session log (Diagnostics)");
        }
        foreach (var s in steps) PortLog.Info("[update] " + s);
    }

    // -- skin element helpers --------------------------------------------------
    private void SetNamedText(string name, string text)
    {
        if (_r.Named.TryGetValue(name, out var c))
        {
            switch (c)
            {
                case TextBlock tb: tb.Text = text; break;
                case TextBox tx: tx.Text = text; break;
            }
        }
    }

    private void SetStageText(string name, string text) => SetNamedText(name, text);

    private void SetProgress(string name, double value)
    {
        if (_r.Named.TryGetValue(name, out var p) && p is ProgressBar bar)
            bar.Value = Math.Clamp(value, 0, 100);
    }

    /// <summary>0 = download, 1 = install, 2 = done. Stage dots dim when not
    /// reached (the shipped skin only carries the neutral dot image; HiSuite
    /// recolours at runtime) and the step labels turn HiSuite blue.</summary>
    private void Stage(int stage)
    {
        Dot("sysup_progress_download_stage", stage >= 0);
        Dot("sysup_progress_install_stage", stage >= 1);
        Dot("sysup_progress_finish_stage", stage >= 2);
        LabelActive("sysup_download_label", stage == 0);
        LabelActive("sysup_install_label", stage == 1);
        LabelActive("sysup_done_label", stage == 2);
        SetStageText("sysup_progress_download_label", stage == 0 ? "" :
            stage > 0 ? "✓" : "");
        SetStageText("sysup_progress_install_label", "");
    }

    private void Dot(string name, bool active)
    {
        if (_r.Named.TryGetValue(name, out var c) && c is Border b)
            b.Opacity = active ? 1.0 : 0.35;
    }

    private void LabelActive(string name, bool active)
    {
        if (_r.Named.TryGetValue(name, out var c) && c is TextBlock tb)
            tb.Foreground = new SolidColorBrush(active
                ? Color.FromRgb(0x00, 0x7D, 0xFF)
                : Color.FromRgb(0xC1, 0xC1, 0xC1));
    }
}
