using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;
using System.Xml.Linq;

namespace HiSuitePort.App;

/// <summary>Original restore shell. Only completed, fully verified Linux archives are accepted.</summary>
public sealed class RestoreDialog : StockDialog
{
    private readonly ConnectionManager _cm = ConnectionManager.Instance;
    private readonly int _generation;
    private bool _busy, _closed, _result;
    private CancellationTokenSource? _operation;
    private NativeBackupManifest? _manifest;
    private string? _directory;
    private readonly StackPanel _records = new() { Margin = new(24, 16), Spacing = 10 };
    private readonly TextBlock _status = new() { FontSize = 13, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    internal bool CanStart => !_busy && !_closed && _manifest != null && _cm.IsConnected && _cm.ConnectionVersion == _generation;

    public RestoreDialog() : base("restore.xml", 700, 560, root =>
    {
        BackupUi.Normalize(root);
        foreach (string name in new[] { "restore_cancel_btn", "restore_btnspace" })
            root.Descendants().First(e => (string?)e.Attribute("name") == name).SetAttributeValue("visible", "true");
        var tabs = root.Descendants().First(e => (string?)e.Attribute("name") == "restore_base_tab_layout");
        var page = tabs.Elements().First(e => (string?)e.Attribute("name") == "restore_ui_layout");
        tabs.Elements().Where(e => e != page).Remove();
        var records = page.Descendants().First(e => (string?)e.Attribute("name") == "restore_backup_record_list");
        records.SetAttributeValue("minheight", "0");
        SetText(root, "restore_ok_btn", "Restore");
        var unavailable = root.Descendants().First(e => (string?)e.Attribute("name") == "restore_cannot_restore_btn");
        unavailable.SetAttributeValue("visible", "false");
    })
    {
        Title = "Restore"; _generation = _cm.ConnectionVersion;
        Visible("restore_cancel_btn", false); Visible("restore_btnspace", false);
        _records.Children.Add(new TextBlock { Text = "Choose a completed Hisuite-For-Linux backup folder.", FontSize = 16 });
        _records.Children.Add(new TextBlock { Text = "All files are verified before transfer. Only the same phone model and supported modules can be restored. Windows backup import is not supported yet.", TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 13 });
        _records.Children.Add(_status);
        DuiRenderer.Fill(Renderer.Named["restore_backup_record_list"], new ScrollViewer { Content = _records });
        Renderer.Named["restore_ok_btn"].IsEnabled = false;
        Renderer.Clicked += async (name, _) =>
        {
            try
            {
                if (name == "restore_closebtn") { if (_busy) Cancel(); else Close(); }
                else if (name == "restore_minbtn") WindowState = WindowState.Minimized;
                else if (name is "backDirEditBtn" or "backDirOpenBtn") await ChooseFolder();
                else if (name == "restore_cancel_btn") Cancel();
                else if (name == "restore_ok_btn") { if (_result) Close(); else await Start(); }
            }
            catch (Exception error) { _status.Text = error.Message; }
        };
        _cm.ConnectionChanged += ConnectionChanged;
        Closing += (_, e) => { if (_busy) { e.Cancel = true; Cancel(); } };
        Closed += (_, _) => { _closed = true; _operation?.Cancel(); _cm.ConnectionChanged -= ConnectionChanged; };
    }
    private void ConnectionChanged(bool connected) => Dispatcher.UIThread.Post(() =>
    {
        if (_closed || _cm.ConnectionVersion == _generation) return;
        _operation?.Cancel(); Renderer.Named["restore_ok_btn"].IsEnabled = false;
        if (!_busy) _status.Text = "The connection changed. Close and reopen Restore after connecting.";
    });
    private void SetLabel(string name, string text) { if (Renderer.Named.GetValueOrDefault(name) is TextBlock label) { label.Text = text; label.TextWrapping = Avalonia.Media.TextWrapping.Wrap; } }
    private void Visible(string name, bool value) { if (Renderer.Named.GetValueOrDefault(name) is Control control) control.IsVisible = value; }
    private async Task ChooseFolder()
    {
        if (_busy) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose completed backup", AllowMultiple = false });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } path) return;
        _manifest = null; _directory = null; _busy = true; _operation = new();
        Renderer.Named["restore_ok_btn"].IsEnabled = false; _status.Text = "Verifying every backup file…";
        try
        {
            var manifest = await Task.Run(() => NativeBackupArchive.Verify(path, _operation.Token));
            if (_closed) return;
            _manifest = manifest; _directory = path;
            if (Renderer.Named["backDirEdit"] is TextBox edit) edit.Text = path;
            _records.Children.Clear(); _records.Children.Add(new TextBlock { Text = $"{manifest.Model} · {manifest.Created.ToLocalTime():g}", FontSize = 16 });
            _records.Children.Add(new TextBlock { Text = manifest.Build, FontSize = 13 });
            _records.Children.Add(new TextBlock { Text = string.Join("\n", manifest.Modules.Select(BackupUi.Label)), TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 13 });
            _records.Children.Add(_status); _status.Text = $"Verified {manifest.Files.Length} files · {BackupUi.Size(manifest.Files.Sum(f => f.Size))}\nRestore will replace all listed backup items on the phone.";
        }
        catch (Exception error) { _status.Text = "Backup cannot be restored: " + error.Message; }
        finally { _busy = false; _operation.Dispose(); _operation = null; Renderer.Named["restore_ok_btn"].IsEnabled = CanStart; }
    }
    private void Cancel() { _operation?.Cancel(); Renderer.Named["restore_cancel_btn"].IsEnabled = false; SetLabel("restore_tip_label", "Cancelling. Some phone data may already have been restored."); }
    private async Task Start()
    {
        if (!CanStart) return;
        var password = await new BackupPasswordDialog(true).ShowDialog<(string Password, string Hint)?>(this);
        if (password == null || !CanStart) return;
        _busy = true; _operation = new();
        ShowProgress();
        try
        {
            await _cm.RestoreBackupAsync(_directory!, password.Value.Password, _generation, progress => Dispatcher.UIThread.Post(() =>
            {
                if (_closed || !_busy || _cm.ConnectionVersion != _generation) return;
                SetLabel("restore_module_name", progress.Step); SetLabel("restore_progress_speed", $"{progress.Done}/{progress.Total}");
                SetLabel("restore_progress_percent", progress.Total > 0 ? $"{100d * progress.Done / progress.Total:F0}%" : "");
                if (Renderer.Named["restore_progressbar"] is DuiProgress bar) bar.Value = progress.Total > 0 ? 100d * progress.Done.GetValueOrDefault() / progress.Total.GetValueOrDefault() : 0;
            }), _operation.Token);
            Complete("Restore completed", "The phone's native service reported completion for all selected modules.", true);
        }
        catch (OperationCanceledException) { Complete("Restore cancelled", "Some data may already have been restored. Check the phone before retrying.", false); }
        catch (Exception error) { Complete("Restore failed", error.Message + "\nSome data may already have been restored. Check the phone before retrying.", false); }
        finally { _busy = false; _operation.Dispose(); _operation = null; password = null; }
    }
    private void ShowProgress()
    {
        var progressPage = new XElement(Renderer.NamedXml["restore_progress_layout"]); progressPage.SetAttributeValue("visible", "true");
        progressPage.Descendants().First(e => (string?)e.Attribute("name") == "restore_result_layout").SetAttributeValue("visible", "true");
        var innerTabs = Renderer.NamedXml["restore_progress_layout"].Parent!;
        string tabsName = (string?)innerTabs.Attribute("name") ?? throw new InvalidOperationException("Missing original restore tab.");
        DuiRenderer.Fill(Renderer.Named[tabsName], Renderer.BuildElement(progressPage));
        Visible("restore_result_layout", false);
        Visible("restore_cancel_btn", true); Visible("restore_btnspace", true); Renderer.Named["restore_cancel_btn"].IsEnabled = true; Renderer.Named["restore_ok_btn"].IsEnabled = false;
        SetLabel("restore_tip_label", "Keep the phone connected. Restored data may replace existing data.");
    }
    internal void Preview(string state)
    {
        if (App.RenderSkinPath == null) throw new InvalidOperationException("Render mode required.");
        ShowProgress();
        if (state == "result") Complete("Restore completed", "Example only: the phone's native service reported completion for the selected modules.", true);
        else
        {
            SetLabel("restore_module_name", "Restoring clock settings…");
            SetLabel("restore_progress_speed", "1/2 modules");
            SetLabel("restore_progress_percent", "50%");
            if (Renderer.Named["restore_progressbar"] is DuiProgress bar) bar.Value = 50;
        }
    }
    private void Complete(string title, string detail, bool success)
    {
        _result = true; Visible("restore_process_layout", false); Visible("restore_result_layout", true); Visible("restore_done_icon", success); Visible("restore_cancel_btn", false); Visible("restore_btnspace", false);
        SetLabel("restore_resulttip_label", title);
        DuiRenderer.Fill(Renderer.Named["restore_state_list"], new TextBlock { Text = detail, Margin = new(16), TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 13 });
        if (Renderer.Named["restore_ok_btn"] is Button button)
        {
            button.IsEnabled = true;
            if (button.Content is Panel panel) foreach (var label in panel.Children.OfType<TextBlock>()) label.Text = "Close";
        }
    }
}
