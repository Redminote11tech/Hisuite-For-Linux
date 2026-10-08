using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;

namespace HiSuitePort.App;

/// <summary>Pictures / Videos page — rendered from the ORIGINAL picture.xml /
/// video.xml skins; the media grid lives in the skin's list slot, thumbnails
/// pull via the stream channel, delete runs cmd 358.</summary>
public sealed class MediaView : UserControl
{
    private int _loadGeneration;
    private int _category;
    private int _deviceVersion = -1;
    private readonly Dictionary<long, Image> _images = new();
    private readonly List<Bitmap> _bitmaps = new();
    private readonly int _mediaType;
    private readonly string _title;
    private readonly DuiRenderer _r;
    private readonly WrapPanel _grid = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock _status = new() { Foreground = Brushes.Gray };
    private readonly Button _refresh = new() { Content = "Refresh", Classes = { "primary" } };
    private readonly HashSet<long> _selected = new();
    private MediaListResult _list = new(0, Array.Empty<MediaEntry>(), Array.Empty<MediaThumb>());

    public MediaView(int mediaType)
    {
        ConnectionManager.Instance.ConnectionChanged += connected =>
        {
            int version = ConnectionManager.Instance.ConnectionVersion;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (ConnectionManager.Instance.ConnectionVersion != version || ConnectionManager.Instance.IsConnected != connected) return;
                _loadGeneration++;
                _deviceVersion = -1;
                _selected.Clear();
                _list = new(_mediaType, Array.Empty<MediaEntry>(), Array.Empty<MediaThumb>());
                ClearItems(); UpdateCount();
                Status(connected ? "Connected. Select Refresh to load media." : "Phone disconnected. Select USB on Home to reconnect.");
            });
        };
        _mediaType = mediaType;
        _title = mediaType == Media.Images ? "Pictures" : "Videos";
        _r = new DuiRenderer(SkinPages.Root);
        _refresh.Click += async (_, _) => await Load();
        var deleteBtn = new Button { Content = "Delete selected" };
        deleteBtn.Click += async (_, _) => await DeleteSelected();

        var pullBtn = new Button { Content = "Save selected…" };
        pullBtn.Click += async (_, _) => await PullSelected();
        _r.MaterializeHidden.Add(mediaType == Media.Images ? "picturelistLayout" : "videolistLayout");
        var skin = _r.LoadDocument(mediaType == Media.Images ? "picture.xml" : "video.xml");
        string slot = mediaType == Media.Images ? "pictures" : "camera_videos";
        _r.Named[mediaType == Media.Images ? "picturelistLayout" : "videolistLayout"].IsVisible = true;
        DuiRenderer.Fill(_r.Named[slot], new ScrollViewer { Content = _grid });
        var tabs = _r.Named.GetValueOrDefault(mediaType == Media.Images ? "picture_tab_layout" : "video_tab_layout");
        if (tabs != null) tabs.IsVisible = true;
        foreach (string name in new[] { "add_pircture", "add_video", "picture_AllGroupShrink_layout" })
            if (_r.Named.TryGetValue(name, out var unavailable)) unavailable.IsVisible = false;
        _r.Clicked += async (name, _) =>
        {
            if (name is "camera_picture_tab" or "shotscreen_picture_tab" or "wallpeper_picture_tab" or "other_picture_tab" or "camera_video_tab" or "other_video_tab")
            {
                _category = name.StartsWith("camera_") ? 0 : name.StartsWith("shotscreen_") ? 1 : name.StartsWith("wallpeper_") ? 2 : 3;
                _selected.Clear(); ApplyCategory(); UpdateCount();
            }
            else if (name is "refresh_pircture" or "refresh_video") await Load();
            else if (name is "delete_pircture" or "delete_video") await DeleteSelected();
            else if (name is "export_pircture" or "export_video") await PullSelected();
        };
        string selectName = mediaType == Media.Images ? "pircture_selectall_cb" : "video_selectall_cb";
        if (_r.Named.GetValueOrDefault(selectName) is CheckBox all)
        {
            all.IsEnabled = true;
            all.IsCheckedChanged += (_, _) =>
            {
                _selected.Clear();
                if (all.IsChecked == true) foreach (var item in VisibleItems()) _selected.Add(item.Id);
                foreach (var pair in _images)
                    if (pair.Value.Parent?.Parent is Border card) card.BorderBrush = _selected.Contains(pair.Key)
                        ? new SolidColorBrush(Color.Parse("#007DFF")) : Brushes.Transparent;
                UpdateCount();
            };
        }
        ApplyCategory();
        UpdateCount();
        var toolbar = new Border { Padding = new(12, 4), Child = _status };
        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(toolbar, Dock.Bottom);
        dock.Children.Add(toolbar);
        dock.Children.Add(skin);
        var spinner = new DuiAnimatedImage(Path.Combine(SkinPages.Root, "loading.gif"))
            { Width = 72, Height = 72, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center };
        _r.Named["active_loading"] = spinner;
        Content = new Grid { Children = { dock, spinner } };
        AttachedToVisualTree += async (_, _) =>
        {
            if (ConnectionManager.Instance.IsConnected && _deviceVersion != ConnectionManager.Instance.ConnectionVersion) await Load();
        };
    }

    /// <summary>Download every selected item into ~/Downloads (click an item
    /// to select/deselect it).</summary>
    private async System.Threading.Tasks.Task PullSelected()
    {
        if (_selected.Count == 0) { Status("click items to select them first"); return; }
        int version = _deviceVersion;
        var items = _list.Items.Where(item => _selected.Contains(item.Id)).ToList();
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(
            new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = "Save selected media" });
        if (folders.Count == 0) return;
        string? dir = Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(folders[0]);
        if (dir == null) return;
        int ok = 0;
        foreach (var item in items)
        {
            if (!ConnectionManager.Instance.IsConnected || ConnectionManager.Instance.ConnectionVersion != version)
            { Status("Connection changed; remaining transfers stopped."); return; }
            string name = Path.GetFileName(item.Path);
            if (string.IsNullOrWhiteSpace(name)) name = $"media-{item.Id}";
            string dest = Path.Combine(dir, name);
            if (File.Exists(dest)) dest = Path.Combine(dir, $"{item.Id}-{name}");
            if (File.Exists(dest)) { Status($"Already saved: {name}"); continue; }
            try
            {
                Status($"pulling {item.Title}…");
                await ConnectionManager.Instance.PullAsync(item.Path, dest,
                    (done, total) => Status($"pulling {item.Title}: {done}/{total}"), version);
                ok++;
            }
            catch (Exception e) { Status($"pull failed ({item.Title}): {e.Message}"); }
        }
        Status($"pulled {ok}/{items.Count} → {dir}");
    }

    private async System.Threading.Tasks.Task Load()
    {
        if (!_refresh.IsEnabled) return;
        int generation = ++_loadGeneration;
        _status.Text = $"Loading {_title.ToLower()}…";
        SetLoading(true);
        _refresh.IsEnabled = false;
        ClearItems();
        int version = ConnectionManager.Instance.ConnectionVersion;
        try
        {
            var list = await ConnectionManager.Instance.GetMediaAsync(_mediaType);
            if (generation != _loadGeneration || !ConnectionManager.Instance.IsConnected ||
                ConnectionManager.Instance.ConnectionVersion != version) return;
            _deviceVersion = version;
            _list = list;
            _selected.Clear();
            Status($"{_list.Items.Count} items");
            UpdateCount();
            RenderRows(); ApplyCategory();
            // Keep all items visible even when there is no thumbnail.
            foreach (var item in _list.Items.Take(40))
            {
                var thumb = Media.ThumbPathFor(_list, item.Id);
                if (thumb != null) await LoadThumb(item, thumb, generation, version);
                if (_images.GetValueOrDefault(item.Id)?.Source == null && _mediaType == Media.Images && item.Size <= 8 * 1024 * 1024)
                    await LoadThumb(item, item.Path, generation, version);
                if (generation != _loadGeneration) return;
            }
        }
        catch (Exception e) { Status($"failed: {e.Message}"); }
        finally { _refresh.IsEnabled = true; SetLoading(false); }
    }

    private async Task LoadThumb(MediaEntry item, string thumbPath, int generation, int version)
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"hisuite-thumb-{Guid.NewGuid():N}.jpg");
        try
        {
            await ConnectionManager.Instance.PullAsync(thumbPath, tmp, (d, t) => { }, version);
            using var stream = File.OpenRead(tmp);
            var bitmap = Bitmap.DecodeToWidth(stream, 150);
            if (generation != _loadGeneration || !_images.TryGetValue(item.Id, out var image))
            { bitmap.Dispose(); return; }
            _bitmaps.Add(bitmap);
            image.Source = bitmap;
        }
        catch (Exception e) { PortLog.Warn($"Thumbnail unavailable for {item.Id}: {e.Message}"); }
        finally { File.Delete(tmp); }
    }

    private void ClearItems()
    {
        _grid.Children.Clear();
        _images.Clear();
        foreach (var bitmap in _bitmaps) bitmap.Dispose();
        _bitmaps.Clear();
    }

    private void RenderRows()
    {
        foreach (var item in _list.Items)
        {
            var image = new Image { Width = 150, Height = 100, Stretch = Stretch.Uniform };
            _images[item.Id] = image;
            var card = new Border
            {
                Background = Brushes.White, BorderBrush = Brushes.Transparent, BorderThickness = new(2), Padding = new(8), Margin = new(4),
                Child = new StackPanel { Spacing = 4, Children =
                {
                    image,
                    new TextBlock { Text = item.Title, Width = 150,
                        TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = $"{item.Size:N0} bytes", FontSize = 11 },
                } }
            };
            AttachItemEvents(card, item);
            _grid.Children.Add(card);
        }
    }

    private static int Category(MediaEntry item)
    {
        string path = item.Path.Replace('\\', '/');
        if (path.Contains("/DCIM/Camera/", StringComparison.OrdinalIgnoreCase)) return 0;
        if (path.Contains("/Pictures/Screenshots/", StringComparison.OrdinalIgnoreCase)) return 1;
        if (path.Contains("/wallpaper/", StringComparison.OrdinalIgnoreCase)) return 2;
        return 3;
    }
    private IEnumerable<MediaEntry> VisibleItems() => _list.Items.Where(item =>
        _mediaType == Media.Video ? (_category == 0 ? Category(item) == 0 : Category(item) != 0) : Category(item) == _category);
    private void ApplyCategory()
    {
        var ids = VisibleItems().Select(item => item.Id).ToHashSet();
        foreach (var pair in _images)
            if (pair.Value.Parent?.Parent is Border card) card.IsVisible = ids.Contains(pair.Key);
        string[] names = _mediaType == Media.Images ? ["camera_picture_tab", "shotscreen_picture_tab", "wallpeper_picture_tab", "other_picture_tab"] : ["camera_video_tab", "other_video_tab"];
        for (int i = 0; i < names.Length; i++)
            if (_r.Named.GetValueOrDefault(names[i]) is Button button)
            {
                bool selected = i == (_mediaType == Media.Video && _category != 0 ? 1 : _category);
                button.Foreground = selected ? Brushes.Black : Brushes.Gray;
                if (button.Content is Panel textPanel)
                    foreach (var text in textPanel.Children.OfType<TextBlock>()) text.Foreground = button.Foreground;
                if (button.Content is Panel panel)
                    foreach (var image in panel.Children.OfType<Image>().Where(image => image.Tag as string == "dot")) image.IsVisible = selected;
            }
    }

    private void AttachItemEvents(Control c, MediaEntry item)
    {
        // single handler: click selects/deselects; pulling goes through the
        // "Pull selected" button (two handlers here used to pull AND toggle
        // on the same click)
        c.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        c.PointerReleased += (_, _) =>
        {
            if (_selected.Contains(item.Id))
            {
                _selected.Remove(item.Id);
                if (c is Border border) border.BorderBrush = Brushes.Transparent;
            }
            else
            {
                _selected.Add(item.Id);
                if (c is Border border) border.BorderBrush = new SolidColorBrush(Color.Parse("#007DFF"));
            }
            UpdateCount();
        };
    }

    private async System.Threading.Tasks.Task DeleteSelected()
    {
        if (_selected.Count == 0) { Status("nothing selected"); return; }
        try
        {
            var (requested, deleted) = await ConnectionManager.Instance.DeleteMediaAsync(
                _mediaType, _selected.ToList(), _deviceVersion);
            Status($"deleted {deleted}/{requested}");
            await Load();
        }
        catch (Exception e) { Status($"delete failed: {e.Message}"); }
    }

    private void UpdateCount()
    {
        bool current = ConnectionManager.Instance.IsConnected && _deviceVersion == ConnectionManager.Instance.ConnectionVersion;
        foreach (string action in _mediaType == Media.Images ? new[] { "export_pircture", "delete_pircture" } : new[] { "export_video", "delete_video" })
            if (_r.Named.TryGetValue(action, out var button)) button.IsEnabled = current && _selected.Count > 0 && _refresh.IsEnabled;

        string name = _mediaType == Media.Images ? "pircture_selectcount" : "video_selectcount";
        if (_r.Named.GetValueOrDefault(name) is TextBlock count) count.Text = $"{_selected.Count} selected";
    }

    private void SetLoading(bool loading)
    {
        if (_r.Named.TryGetValue("active_loading", out var spinner)) spinner.IsVisible = loading;
    }

    private void Status(string text)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) _status.Text = text;
        else Avalonia.Threading.Dispatcher.UIThread.Post(() => _status.Text = text);
    }
}
