using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using HiSuitePort.Core;
using Avalonia.Layout;
using Avalonia.Media;
using HiSuitePort.App.DuiLib;

namespace HiSuitePort.App;

/// <summary>Original File Manager shell backed by native file listing and operations.</summary>
public sealed class FilesView : UserControl
{
    private readonly DuiRenderer _renderer = new(SkinPages.Root);
    private readonly ConnectionManager _cm = ConnectionManager.Instance;
    private readonly StackPanel _rows = new() { Spacing = 0 };
    private readonly TextBlock _status = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _path = new() { Text = DeviceFiles.StorageRoot, FontSize = 12, BorderThickness = new(0), Padding = new(4, 0) };
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private readonly List<string> _history = [DeviceFiles.StorageRoot];
    private IReadOnlyList<DeviceFileEntry> _entries = [];
    private string _directory = DeviceFiles.StorageRoot;
    private int _generation = -1, _historyIndex;
    private bool _busy;
    private string _filter = "";

    public FilesView()
    {
        var skin = _renderer.LoadDocument("filemanager.xml", root =>
        {
            var tabs = root.Descendants().First(e => (string?)e.Attribute("name") == "file_manager_switch");
            foreach (var extra in tabs.Elements().Skip(1).ToList()) extra.Remove();
            foreach (var e in root.Descendants().Where(e => (string?)e.Attribute("bkcolor") == "#FF3300")) e.SetAttributeValue("bkcolor", "0xffffffff");
        });
        var listing = new Grid { RowDefinitions = new("38,*") };
        var header = RowGrid(); header.Background = new SolidColorBrush(Color.Parse("#F2F2F2"));
        AddCells(header, "Name ↑", "Type", "Date modified", "Size"); listing.Children.Add(header);
        var scroll = new ScrollViewer { Content = _rows }; Grid.SetRow(scroll, 1); listing.Children.Add(scroll);
        DuiRenderer.Fill(_renderer.Named["file_storein_list"], listing);
        DuiRenderer.Fill(_renderer.Named["file_storein_path_layout"], _path);
        if (_renderer.Named["storein_search_edit"] is TextBox search)
            search.TextChanged += (_, _) => { _filter = search.Text ?? ""; Render(); };
        _path.KeyDown += async (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) await Load(_path.Text ?? ""); };
        _renderer.Named["file_storein_progress"].IsVisible = false;
        DuiRenderer.Fill(_renderer.Named["file_storein_layout"], _status);
        foreach (var pair in _renderer.Named.Where(p => p.Value is Button)) pair.Value.IsEnabled = false;
        _renderer.Clicked += async (name, _) =>
        {
            if (_busy) return;
            try
            {
                if (name == "file_storein_fresh_btn") await Load(_directory, false);
                else if (name == "file_storein_BackBtn" && _historyIndex > 0) { _historyIndex--; await Load(_history[_historyIndex], false); }
                else if (name == "file_storein_ForwardBtn" && _historyIndex + 1 < _history.Count) { _historyIndex++; await Load(_history[_historyIndex], false); }
                else if (name == "file_storein_import_btn") await Import();
                else if (name == "file_storein_export_btn") await Export();
                else if (name == "file_storein_delete_btn") await Delete();
                else if (name == "file_storein_new_btn") await NewFolder();
            }
            catch (Exception error) { _status.Text = "File operation failed: " + error.Message; }
        };
        var rename = new MenuItem { Header = "Rename…" }; rename.Click += async (_, _) => await Rename();
        var up = new MenuItem { Header = "Parent folder" }; up.Click += async (_, _) => { if (_directory != DeviceFiles.StorageRoot) await Load(_directory[.._directory.LastIndexOf('/')]); };
        var manual = new MenuItem { Header = "Manual transfer…" }; manual.Click += (_, _) => { if (TopLevel.GetTopLevel(this) is Window owner) new FileTransferDialog().Show(owner); };
        ContextMenu = new ContextMenu { Items = { rename, up, manual } };
        Content = skin;
        AttachedToVisualTree += async (_, _) => { if (_cm.IsConnected && _generation != _cm.ConnectionVersion) await Load(DeviceFiles.StorageRoot); };
        _cm.ConnectionChanged += _ => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_generation == _cm.ConnectionVersion) return;
            _entries = []; _selected.Clear(); _rows.Children.Clear(); _generation = -1;
            _directory = DeviceFiles.StorageRoot; _history.Clear(); _history.Add(_directory); _historyIndex = 0;
            _status.Text = "Connect a phone, then refresh to load internal storage."; UpdateButtons();
        });
        _status.Text = "Connect a phone to browse internal storage."; UpdateButtons();
    }
    private static Grid RowGrid() => new() { ColumnDefinitions = new("2*,*,1.3*,*") };
    private static void AddCells(Grid grid, params string[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            var cell = new TextBlock { Text = values[i], FontSize = 12, Margin = new(12, 10), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(cell, i); grid.Children.Add(cell);
        }
    }
    private bool Current(int generation) => _cm.IsConnected && _cm.ConnectionVersion == generation;
    private void UpdateButtons()
    {
        bool connected = _cm.IsConnected && !_busy;
        bool loaded = connected && _generation == _cm.ConnectionVersion;
        _renderer.Named["file_storein_fresh_btn"].IsEnabled = connected;
        foreach (string suffix in new[] { "import_btn", "new_btn" }) _renderer.Named["file_storein_" + suffix].IsEnabled = loaded;
        _renderer.Named["file_storein_export_btn"].IsEnabled = connected && _generation == _cm.ConnectionVersion && _entries.Any(e => !e.IsDirectory && _selected.Contains(e.Name));
        _renderer.Named["file_storein_delete_btn"].IsEnabled = connected && _generation == _cm.ConnectionVersion && _selected.Count > 0;
        _renderer.Named["file_storein_BackBtn"].IsEnabled = connected && _historyIndex > 0;
        _renderer.Named["file_storein_ForwardBtn"].IsEnabled = connected && _historyIndex + 1 < _history.Count;
    }
    private async Task Load(string path, bool history = true)
    {
        if (_busy || !_cm.IsConnected) return;
        int generation = _cm.ConnectionVersion; _busy = true; UpdateButtons(); _status.Text = "Loading folder…";
        try
        {
            path = DeviceFiles.ValidatePath(path);
            var entries = await _cm.ListFilesAsync(path, generation);
            if (!Current(generation)) return;
            _directory = path; _path.Text = path; _generation = generation; _entries = entries; _selected.Clear();
            if (history && _history[_historyIndex] != path) { _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1); _history.Add(path); _historyIndex++; }
            Render(); _status.Text = $"{entries.Count} items";
        }
        catch (Exception error) { _status.Text = "Could not load folder: " + error.Message; _path.Text = _directory; }
        finally { _busy = false; UpdateButtons(); }
    }
    private void Render()
    {
        _rows.Children.Clear();
        foreach (var entry in _entries.Where(e => e.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase)).OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            var row = RowGrid(); row.MinHeight = 44;
            string date = ""; try { date = DateTimeOffset.FromUnixTimeMilliseconds(entry.Modified).LocalDateTime.ToString("g"); } catch (ArgumentOutOfRangeException) { }
            AddCells(row, "", entry.IsDirectory ? "Folder" : Path.GetExtension(entry.Name), date, entry.IsDirectory ? "" : BackupUi.Size(entry.Size));
            var choice = BackupUi.Choice(_renderer, "file_" + entry.Name, entry.Name, _selected.Contains(entry.Name));
            choice.Margin = new(12, 0); choice.IsCheckedChanged += (_, _) => { if (choice.IsChecked == true) _selected.Add(entry.Name); else _selected.Remove(entry.Name); UpdateButtons(); };
            row.Children.Add(choice);
            row.DoubleTapped += async (_, _) => { if (entry.IsDirectory) await Load(DeviceFiles.ChildPath(_directory, entry.Name)); };
            _rows.Children.Add(new Border { Child = row, BorderBrush = new SolidColorBrush(Color.Parse("#EAEAEA")), BorderThickness = new(0, 0, 0, 1) });
        }
    }
    private async Task NewFolder()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _busy || !Current(_generation)) return;
        int generation = _generation; string directory = _directory;
        string? name = await new FilePromptDialog("New folder", "Folder name", false).ShowDialog<string?>(owner);
        if (name == null || !Current(generation)) return;
        await Operation(() => _cm.CreateFolderAsync(DeviceFiles.ChildPath(directory, name), generation));
    }
    private async Task Rename()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _busy || !Current(_generation) || _selected.Count != 1) return;
        int generation = _generation; string directory = _directory; string name = _selected.Single();
        string? target = await new FilePromptDialog("Rename", "New name", false, name).ShowDialog<string?>(owner);
        if (target == null || !Current(generation)) return;
        await Operation(() => _cm.RenameFileAsync(DeviceFiles.ChildPath(directory, name), DeviceFiles.ChildPath(directory, target), generation));
    }
    private async Task Delete()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _busy || !Current(_generation) || _selected.Count == 0) return;
        int generation = _generation; string directory = _directory; var names = _selected.ToArray();
        bool confirmed = await new FilePromptDialog("Delete files", $"Delete {names.Length} selected items? Folders and their contents will be permanently deleted.", true).ShowDialog<bool>(owner);
        if (!confirmed || !Current(generation)) return;
        await Operation(async () => { foreach (string name in names) await _cm.DeleteFileAsync(DeviceFiles.ChildPath(directory, name), generation); });
    }
    private async Task Import()
    {
        if (TopLevel.GetTopLevel(this) is not TopLevel top || !Current(_generation)) return;
        int generation = _generation; string directory = _directory;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import files", AllowMultiple = true });
        if (!Current(generation) || files.Count == 0) return;
        if (files.Any(f => _entries.Any(e => e.Name == f.Name))) throw new IOException("A selected file already exists in this folder. Rename it before importing.");
        await Operation(async () => { foreach (var file in files) { string local = file.TryGetLocalPath() ?? throw new IOException("Choose a local file."); await _cm.PushAsync(local, DeviceFiles.ChildPath(directory, file.Name), Progress(generation), generation); } });
    }
    private async Task Export()
    {
        if (TopLevel.GetTopLevel(this) is not TopLevel top || !Current(_generation)) return;
        int generation = _generation; string directory = _directory; var entries = _entries.Where(e => !e.IsDirectory && _selected.Contains(e.Name)).ToArray();
        if (entries.Length == 0) return;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Export selected files", AllowMultiple = false });
        if (!Current(generation) || folders.Count == 0 || folders[0].TryGetLocalPath() is not { } local) return;
        if (entries.Any(e => File.Exists(Path.Combine(local, e.Name)) || Directory.Exists(Path.Combine(local, e.Name)))) throw new IOException("A selected file already exists in the destination. Choose another folder.");
        await Operation(async () => { foreach (var entry in entries) await _cm.PullAsync(DeviceFiles.ChildPath(directory, entry.Name), Path.Combine(local, entry.Name), Progress(generation), generation); });
    }
    private Action<long, long> Progress(int generation)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        return (done, total) => { if (done < total && watch.ElapsedMilliseconds < 250) return; watch.Restart(); Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (Current(generation)) _status.Text = $"Transferring {BackupUi.Size(done)} / {BackupUi.Size(total)}"; }); };
    }
    private async Task Operation(Func<Task> action)
    {
        _busy = true; UpdateButtons();
        string? failure = null;
        try { await action(); _status.Text = "File operation completed."; }
        catch (Exception error) { failure = "File operation failed: " + error.Message; _status.Text = failure; }
        finally { _busy = false; UpdateButtons(); }
        // Refresh only on the same connection; discarded selections never carry across reconnects.
        if (Current(_generation)) await Load(_directory, false);
        if (failure != null) _status.Text = failure;
    }
}

internal sealed class FilePromptDialog : StockDialog
{
    internal FilePromptDialog(string title, string prompt, bool confirmation, string initial = "")
        : base("messagebox.xml", 440, 230, root =>
        {
            BackupUi.Normalize(root);
            var body = root.Descendants().First(e => (string?)e.Attribute("name") == "msg_layout").Parent!;
            body.RemoveNodes(); body.Add(new XElement("VerticalLayout", new XAttribute("name", "file_prompt")));
            SetText(root, "msgcaption", title);
        })
    {
        var input = new TextBox { Text = initial, Watermark = prompt, Height = 32 };
        var panel = new StackPanel { Margin = new(30, 22), Spacing = 12, Children = { new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, FontSize = 13 } } };
        if (!confirmation) panel.Children.Add(input);
        var error = new TextBlock { Foreground = Brushes.DarkRed, FontSize = 12 }; panel.Children.Add(error);
        var accept = BackupUi.Button(Renderer, "file_accept", confirmation ? "Delete" : "OK"); accept.HorizontalAlignment = HorizontalAlignment.Center;
        accept.Click += (_, _) =>
        {
            if (confirmation) { Close(true); return; }
            try { DeviceFiles.ChildPath(DeviceFiles.StorageRoot, input.Text ?? ""); Close(input.Text); }
            catch (Exception exception) { error.Text = exception.Message; }
        };
        panel.Children.Add(accept); DuiRenderer.Fill(Renderer.Named["file_prompt"], panel);
    }
}

internal sealed class FileTransferDialog : StockDialog
{
    public FileTransferDialog() : base("setting.xml", 700, 500, root =>
    {
        var header = root.Descendants("Text").First(); header.Attribute("textid")?.Remove(); header.SetAttributeValue("text", "Manual file transfer · Linux");
        var sidebar = root.Descendants("Option").First().Parent!; sidebar.SetAttributeValue("visible", "false");
        sidebar.ElementsAfterSelf().First().SetAttributeValue("visible", "false");
    })
    {
        Title = "Manual file transfer";
        Renderer.Clicked += (name, _) => { if (name == "OK") Close(); };
        // Keep the original dialog border/header; replace its settings content.
        if (Renderer.Named.GetValueOrDefault("tabs") is Control slot)
            DuiRenderer.Fill(slot, new ManualTransferView());
        else Content = new ManualTransferView();
    }
}
internal sealed class ManualTransferView : UserControl
{
    private readonly DuiRenderer _r = new(SkinPages.Root);
    private Button ActionButton(string text)
    {
        var xml = new XElement(_r.NamedXml["OK"]); xml.SetAttributeValue("name", "manual_" + text);
        xml.Attribute("textid")?.Remove(); xml.SetAttributeValue("text", text); xml.SetAttributeValue("width", "120");
        var button = (Button)_r.BuildElement(xml); button.Width = 120; button.Height = 32; return button;
    }

    public ManualTransferView()
    {
        _r.LoadDocument("setting.xml");
        var functional = new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 12,
                Margin = new(24, 16),
                Children =
                {
                    BuildPushCard(),
                    BuildPullCard(),
                    new TextBlock { Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Text = "Choose an exact phone path. File transfers require a connected phone." }
                }
            }
        };
        Content = functional;
    }

    private static string ResolveRemote(string? local, string? remote)
    {
        string path = remote?.Trim() ?? "";
        return path.EndsWith('/') ? path + Path.GetFileName(local?.Trim()) : path;
    }

    private Control BuildPushCard()
    {
        var local = new TextBox { Watermark = "local file", MinWidth = 300 };
        var remote = new TextBox { Text = "/storage/emulated/0/Download/", MinWidth = 300 };
        var browse = ActionButton("Browse…");
        var push = ActionButton("Import");
        var progress = new ProgressBar { MinHeight = 6, Width = 280 };
        var status = new TextBlock { Foreground = Brushes.Gray };

        browse.Click += async (_, _) =>
        {
            try
            {
                var files = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(
                    new FilePickerOpenOptions { AllowMultiple = false, Title = "Import file" });
                if (files.Count > 0) local.Text = files[0].TryGetLocalPath();
            }
            catch { /* headless / unsupported */ }
        };

        push.Click += async (_, _) =>
        {
            push.IsEnabled = false;
            int version = ConnectionManager.Instance.ConnectionVersion;
            var notifications = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await ConnectionManager.Instance.PushAsync(local.Text?.Trim() ?? "",
                    ResolveRemote(local.Text, remote.Text),
                    (done, total) =>
                    {
                        if (done < total && notifications.ElapsedMilliseconds < 100) return;
                        notifications.Restart();
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                        if (ConnectionManager.Instance.ConnectionVersion != version) return;
                        progress.IsIndeterminate = total <= 0;
                        progress.Maximum = total > 0 ? total : 1;
                        progress.Value = done;
                        status.Text = $"{done}/{total} bytes";
                        });
                    }, version);
                if (ConnectionManager.Instance.ConnectionVersion == version) status.Text = "File copied to device";
            }
            catch (Exception e) { status.Text = $"failed: {e.Message}"; }
            finally { push.IsEnabled = true; }
        };

        return new Border
        {
            Padding = new(0, 10),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Import to phone", FontWeight = FontWeight.SemiBold },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                        Children = { local, browse } },
                    remote,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                        Children = { push, progress } },
                    status,
                }
            }
        };
    }

    private Control BuildPullCard()
    {
        var remote = new TextBox { Watermark = "remote path on device", MinWidth = 300 };
        var local = new TextBox { Watermark = "local destination file", MinWidth = 300 };
        var pull = ActionButton("Export");
        var progress = new ProgressBar { MinHeight = 6, Width = 280 };
        var status = new TextBlock { Foreground = Brushes.Gray };

        pull.Click += async (_, _) =>
        {
            pull.IsEnabled = false;
            int version = ConnectionManager.Instance.ConnectionVersion;
            var notifications = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await ConnectionManager.Instance.PullAsync(remote.Text?.Trim() ?? "",
                    local.Text?.Trim() ?? "",
                    (done, total) =>
                    {
                        if (done < total && notifications.ElapsedMilliseconds < 100) return;
                        notifications.Restart();
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                        if (ConnectionManager.Instance.ConnectionVersion != version) return;
                        progress.IsIndeterminate = total <= 0;
                        progress.Maximum = total > 0 ? total : 1;
                        progress.Value = done;
                        status.Text = $"{done}/{total} bytes";
                        });
                    }, version);
                if (ConnectionManager.Instance.ConnectionVersion == version) status.Text = "File saved to computer";
            }
            catch (Exception e) { status.Text = $"failed: {e.Message}"; }
            finally { pull.IsEnabled = true; }
        };

        return new Border
        {
            Padding = new(0, 10),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Export to computer", FontWeight = FontWeight.SemiBold },
                    remote,
                    local,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                        Children = { pull, progress } },
                    status,
                }
            }
        };
    }
}
