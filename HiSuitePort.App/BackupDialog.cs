using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;
using System.Xml.Linq;

namespace HiSuitePort.App;

/// <summary>Original backup selection/progress shell, backed by native completion and verified files.</summary>
public sealed class BackupDialog : StockDialog
{
    private readonly ConnectionManager _cm = ConnectionManager.Instance;
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private BackupModule[] _modules = [];
    private int _generation;
    private bool _busy, _closed, _updating, _result;
    private CancellationTokenSource? _operation;
    private string _destination = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "HiSuite", "backup");
    internal bool CanStart => !_busy && !_closed && _cm.IsConnected && _cm.ConnectionVersion == _generation && _selected.Count > 0;

    public BackupDialog() : base("backup.xml", 700, 560, root =>
    {
        BackupUi.Normalize(root);
        foreach (string name in new[] { "backup_progress_layout", "backup_result_layout", "CancelBtn", "BtnSpace" })
            root.Descendants().First(e => (string?)e.Attribute("name") == name).SetAttributeValue("visible", "true");
        foreach (var item in root.Descendants().Where(e => ((string?)e.Attribute("name"))?.EndsWith("_module_tip") == true))
            if (item.Name.LocalName == "Button") { item.SetAttributeValue("width", "72"); item.SetAttributeValue("endellipsis", "true"); }
        SetText(root, "backup_avilable_space", "Connect a phone to load supported backup items.");
        SetText(root, "backDirEdit", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "HiSuite", "backup"));
        SetText(root, "OKBtn", "Back Up");
        foreach (var item in root.Descendants().Where(e => e.Name.LocalName is "Button" or "CheckBox"))
            if ((string?)item.Attribute("name") is not ("backup_minbtn" or "backup_closebtn" or "backDirEditBtn" or "backDirOpenBtn"))
                item.SetAttributeValue("enabled", "false");
    })
    {
        Title = "Back Up";
        Visible("backup_progress_layout", false); Visible("backup_result_layout", false); Visible("CancelBtn", false); Visible("BtnSpace", false);
        _generation = _cm.ConnectionVersion;
        Renderer.Clicked += async (name, _) =>
        {
            try
            {
                if (name == "backup_closebtn") { if (_busy) Cancel(); else Close(); }
                else if (name == "backup_minbtn") WindowState = WindowState.Minimized;
                else if (name == "backDirEditBtn") await ChooseFolder();
                else if (name == "backDirOpenBtn") OpenFolder();
                else if (name == "CancelBtn") Cancel();
                else if (name == "OKBtn") { if (_result) Close(); else await Start(); }
                else if (!_busy && (name.EndsWith("_module_tip") || name.EndsWith("_module_arrow")))
                {
                    string category = name.Split("_module_")[0];
                    var modules = _modules.Where(m => BackupUi.Category(m) == category).ToArray();
                    if (modules.Any(m => m.Supported)) await new BackupSelectionDialog(modules, _selected, RenderSelection).ShowDialog(this);
                }
            }
            catch (Exception error) { SetLabel("backup_avilable_space", error.Message); }
        };
        foreach (var pair in Renderer.Named.Where(p => p.Key.EndsWith("_module_checkbox") && p.Value is CheckBox).ToArray())
        {
            string category = pair.Key.Split("_module_")[0]; var box = (CheckBox)pair.Value;
            box.IsCheckedChanged += (_, _) =>
            {
                if (_updating || _busy) return;
                foreach (var module in _modules.Where(m => m.Supported && BackupUi.Category(m) == category))
                    if (box.IsChecked == true) _selected.Add(module.Name); else _selected.Remove(module.Name);
                RenderSelection();
            };
        }
        if (Renderer.Named["backup_selectall_cb"] is CheckBox all)
            all.IsCheckedChanged += (_, _) =>
            {
                if (_updating || _busy) return;
                _selected.Clear(); if (all.IsChecked == true) foreach (var module in _modules.Where(m => m.Supported)) _selected.Add(module.Name);
                RenderSelection();
            };
        _cm.ConnectionChanged += ConnectionChanged;
        Opened += async (_, _) => { if (App.RenderSkinPath == null) await LoadModules(); };
        Closing += (_, e) => { if (_busy) { e.Cancel = true; Cancel(); } };
        Closed += (_, _) => { _closed = true; _operation?.Cancel(); _cm.ConnectionChanged -= ConnectionChanged; };
        RenderSelection();
    }
    private void SetLabel(string name, string text) { if (Renderer.Named.GetValueOrDefault(name) is TextBlock label) { label.Text = text; label.TextWrapping = Avalonia.Media.TextWrapping.Wrap; } }
    private void Visible(string name, bool value) { if (Renderer.Named.GetValueOrDefault(name) is Control control) control.IsVisible = value; }
    private void ConnectionChanged(bool connected) => Dispatcher.UIThread.Post(() =>
    {
        if (_closed || _cm.ConnectionVersion == _generation) return;
        _operation?.Cancel(); _selected.Clear(); _modules = [];
        if (!_busy) { SetLabel("backup_avilable_space", "The connection changed. Close and reopen Back Up after connecting."); RenderSelection(); }
    });
    private async Task LoadModules()
    {
        if (!_cm.IsConnected) return;
        _busy = true; _operation = new(); SetLabel("backup_avilable_space", "Loading the phone's backup service…");
        try { _modules = await _cm.GetBackupModulesAsync(_generation, _operation.Token); }
        catch (Exception error) { SetLabel("backup_avilable_space", "Could not load backup items: " + error.Message); }
        finally { _busy = false; _operation.Dispose(); _operation = null; RenderSelection(); }
    }
    private void RenderSelection()
    {
        _updating = true;
        try
        {
            foreach (var pair in Renderer.Named.Where(p => p.Key.EndsWith("_module_checkbox") && p.Value is CheckBox))
            {
                var modules = _modules.Where(m => BackupUi.Category(m) == pair.Key.Split("_module_")[0]).ToArray();
                var supported = modules.Where(m => m.Supported).ToArray(); string prefix = pair.Key[..^"checkbox".Length];
                var box = (CheckBox)pair.Value; box.IsEnabled = supported.Length > 0 && !_busy;
                box.IsChecked = supported.Length > 0 && supported.All(m => _selected.Contains(m.Name));
                SetLabel(prefix + "count", supported.Length == 0 ? "—" : $"{supported.Count(m => _selected.Contains(m.Name))}/{supported.Length}");
                foreach (string suffix in new[] { "tip", "arrow" })
                    if (Renderer.Named.GetValueOrDefault(prefix + suffix) is Control item)
                    { item.IsEnabled = box.IsEnabled; if (item is TextBlock label) label.Foreground = supported.Length == 0 ? Avalonia.Media.Brushes.LightGray : Avalonia.Media.Brushes.Black; ToolTip.SetTip(item, supported.Length == 0 ? "Not supported by the phone's backup service." : "Choose individual backup items."); }
            }
            Renderer.Named["backup_selectall_cb"].IsEnabled = !_busy && _modules.Any(m => m.Supported);
            if (Renderer.Named["backup_selectall_cb"] is CheckBox all) all.IsChecked = _selected.Count > 0 && _modules.Where(m => m.Supported).All(m => _selected.Contains(m.Name));
            Renderer.Named["OKBtn"].IsEnabled = _result || CanStart;
            if (_modules.Length > 0 && !_busy) SetLabel("backup_avilable_space", $"Selected: {_selected.Count} items · estimated {BackupUi.Size(_modules.Where(m => _selected.Contains(m.Name)).Sum(m => m.Size))}");
        }
        finally { _updating = false; }
    }
    private async Task ChooseFolder()
    {
        if (_busy) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Back up to computer", AllowMultiple = false });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } path) return;
        _destination = path; if (Renderer.Named["backDirEdit"] is TextBox edit) edit.Text = path;
    }
    private void OpenFolder()
    {
        if (!Directory.Exists(_destination)) return;
        var start = new System.Diagnostics.ProcessStartInfo("xdg-open") { UseShellExecute = false }; start.ArgumentList.Add(_destination); System.Diagnostics.Process.Start(start);
    }
    private void Cancel() { _operation?.Cancel(); Renderer.Named["CancelBtn"].IsEnabled = false; SetLabel("backup_tip_label", "Cancelling. Keep the phone connected until the service stops."); }
    private async Task Start()
    {
        if (!CanStart) return;
        var names = _selected.Order(StringComparer.Ordinal).ToArray();
        var password = await new BackupPasswordDialog(false).ShowDialog<(string Password, string Hint)?>(this);
        if (password is null || !CanStart) return;
        _busy = true; _operation = new();
        Visible("backup_home_layout", false); Visible("backup_progress_layout", true); Visible("CancelBtn", true); Visible("BtnSpace", true);
        Renderer.Named["CancelBtn"].IsEnabled = true; Renderer.Named["OKBtn"].IsEnabled = false;
        SetLabel("backup_tip_label", "Keep the phone connected. Native completion and file hashes are required.");
        try
        {
            var result = await _cm.SaveBackupAsync(names, _destination, password.Value.Password, _generation, password.Value.Hint, progress => Dispatcher.UIThread.Post(() =>
            {
                if (_closed || !_busy || _cm.ConnectionVersion != _generation) return;
                SetLabel("backup_module_name", progress.Step);
                SetLabel("backup_progress_speed", $"{progress.Done}/{progress.Total}");
                SetLabel("backup_progress_percent", progress.Total > 0 ? $"{100d * progress.Done / progress.Total:F0}%" : "");
                if (Renderer.Named["backup_progressbar"] is DuiProgress bar) bar.Value = progress.Total > 0 ? 100d * progress.Done.GetValueOrDefault() / progress.Total.GetValueOrDefault() : 0;
            }), _operation.Token);
            _destination = result.Directory;
            Complete("Backup completed and verified", result.Directory + (result.PhoneCleanupAcknowledged ? "\nPhone cleanup was acknowledged." : "\nPhone cleanup was not acknowledged."), true);
        }
        catch (OperationCanceledException) { Complete("Backup cancelled", "An incomplete backup is not available for restore.", false); }
        catch (Exception error) { Complete("Backup failed", error.Message + "\nNo completed archive was created.", false); }
        finally { _busy = false; _operation.Dispose(); _operation = null; password = null; }
    }
    private void Complete(string title, string detail, bool success)
    {
        _result = true; Visible("backup_process_layout", false); Visible("backup_result_layout", true); Visible("CancelBtn", false); Visible("BtnSpace", false);
        Visible("backup_done_icon", success); SetLabel("backup_resulttip_label", title);
        DuiRenderer.Fill(Renderer.Named["backup_state_list"], new TextBlock { Text = detail, Margin = new(16), TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 13 });
        if (Renderer.Named["OKBtn"] is Button button) { button.IsEnabled = true; if (button.Content is Panel p) foreach (var label in p.Children.OfType<TextBlock>()) label.Text = "Close"; }
    }
    internal void Preview(string state)
    {
        if (App.RenderSkinPath == null) throw new InvalidOperationException("Render mode required.");
        _modules = [new("clock", 4, [], 1, 1024, true), new("setting", 4, [], 1, 4096, true), new("calendar", 4, [], 0, 0, false), new("com.example.app", 5, [], 1, 12 * 1024 * 1024, true)];
        _selected.Add("clock"); RenderSelection();
        if (state == "result") { Visible("backup_home_layout", false); Visible("backup_progress_layout", true); Complete("Backup completed and verified", "Example backup folder · render preview", true); }
    }
}
