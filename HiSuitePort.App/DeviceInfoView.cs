using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;
using System.Xml.Linq;
using Avalonia.LogicalTree;

namespace HiSuitePort.App;

/// <summary>My Device — the ORIGINAL myphone.xml layout: a 180px function menu
/// (FunctionList colours: hot #E5E5E5, selected #007DFF on white) on the left,
/// and the treeswitch area hosting the module pages on the right. The menu
/// switches between the device dump and the skin-shelled module views.</summary>
public sealed class DeviceInfoView : UserControl
{
    private readonly DuiRenderer _r = new(SkinPages.Root);
    private readonly StackPanel _infoPanel = new() { Spacing = 4 };
    private readonly TextBlock _status = new() { Foreground = Brushes.Gray, Text = "Connect your phone to view device information." };
    private bool _loaded;
    private Panel? _tree;
    private readonly Dictionary<string, Control> _treePages = new();
    private Control _devicePage = null!;
    private readonly List<(string Key, Button Btn)> _menuBtns = new();
    private readonly TextBlock _installed = new() { Text = "Installed", FontSize = 12, Margin = new(42, 6, 0, 6), Foreground = new SolidColorBrush(Color.Parse("#007DFF")), IsVisible = false };
    public string SelectedModule { get; private set; } = "contacts";

    private static readonly (string Key, string Label)[] MenuEntries =
    {
        ("contacts", "Contacts"),
        ("messages", "Messages"),
        ("pictures", "Pictures"),
        ("videos", "Videos"),
        ("files", "File Manager"),
        ("apps", "App Manager"),
    };

    public DeviceInfoView()
    {
        var skin = _r.LoadDocument("myphone.xml");

        _devicePage = new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 10,
                Margin = new(24, 16),
                Children = { _infoPanel, _status }
            }
        };

        if (_r.Named.TryGetValue("functionlist", out var fnHost))
            DuiRenderer.Fill(fnHost, BuildMenu());
        _tree = _r.Named.TryGetValue("treeswitch", out var t) ? t as Panel : null;
        ShowTree("contacts");

        Content = skin;
        AttachedToVisualTree += (_, _) => Refresh();
        ConnectionManager.Instance.ConnectionChanged += connected =>
        {
            int version = ConnectionManager.Instance.ConnectionVersion;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (ConnectionManager.Instance.ConnectionVersion != version || ConnectionManager.Instance.IsConnected != connected) return;
                _loaded = false;
                _infoPanel.Children.Clear();
                _status.Text = connected ? "Loading device information…" : "Phone disconnected. Select USB on Home to reconnect.";
                if (connected) Refresh();
            });
        };
    }

    private Control BuildMenu()
    {
        var menu = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        foreach (var (key, label) in MenuEntries)
        {
            string icon = key switch { "contacts" => "contact_nor.png", "messages" => "sms_nor.png",
                "pictures" => "photo_nor.png", "videos" => "video_nor.png", "files" => "folder_nor.png", _ => "app_nor.png" };
            var btn = (Button)_r.BuildElement(new XElement("Button",
                new XAttribute("name", "module_" + key), new XAttribute("text", label),
                new XAttribute("height", "38"), new XAttribute("font", "3"),
                new XAttribute("align", "left"), new XAttribute("textpadding", "42,0,0,0"),
                new XAttribute("textcolor", "#ff666666"), new XAttribute("hottextcolor", "#ff333333"),
                new XAttribute("normalimage", $"file='{icon}' dest='15,11,31,27'")));
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            btn.PointerEntered += (_, _) => { if (SelectedModule != key) btn.Background = new SolidColorBrush(Color.Parse("#E5E5E5")); };
            btn.PointerExited += (_, _) => MarkSelected(SelectedModule);
            btn.Click += (_, _) => ShowTree(key);
            _menuBtns.Add((key, btn));
            menu.Children.Add(btn);
            if (key == "apps") menu.Children.Add(_installed);
        }
        var outlook = (Button)_r.BuildElement(new XElement("Button", new XAttribute("name", "outlook_unavailable"),
            new XAttribute("text", "Outlook ›"), new XAttribute("font", "3"), new XAttribute("height", "38"),
            new XAttribute("align", "left"), new XAttribute("textpadding", "42,0,0,0"),
            new XAttribute("textcolor", "#ff666666"), new XAttribute("normalimage", "file='contact_email_normal.png' dest='15,11,31,27'")));
        outlook.IsEnabled = false; outlook.Height = 38; outlook.HorizontalAlignment = HorizontalAlignment.Stretch;
        ToolTip.SetTip(outlook, "Outlook synchronization is not available in this Linux build."); menu.Children.Add(outlook);
        menu.Children.Add(new Border { Height = 1, Margin = new Thickness(15, 14, 15, 10), Background = new SolidColorBrush(Color.Parse("#EAEAEA")) });
        var info = new Button { Content = "Device information", FontSize = 12, Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(15, 8) };
        info.Click += (_, _) => ShowTree("device");
        menu.Children.Add(info);
        MarkSelected("contacts");
        return menu;
    }

    private void MarkSelected(string key)
    {
        _installed.IsVisible = key == "apps";
        foreach (var (k, btn) in _menuBtns)
        {
            bool sel = k == key;
            btn.Background = new SolidColorBrush(sel
                ? Colors.White
                : Color.FromRgb(0xF2, 0xF2, 0xF2));
            btn.Foreground = new SolidColorBrush(sel
                ? Color.FromRgb(0x00, 0x7D, 0xFF)
                : Color.FromRgb(0x66, 0x66, 0x66));
            foreach (var text in btn.GetLogicalDescendants().OfType<TextBlock>()) text.Foreground = btn.Foreground;
        }
    }

    private Control ModulePage(string key) => key switch
    {
        "contacts" => GetOrCreate(key, () => new ContactsView()),
        "messages" => GetOrCreate(key, () => new MessagesView()),
        "pictures" => GetOrCreate(key, () => new MediaView(Media.Images)),
        "videos" => GetOrCreate(key, () => new MediaView(Media.Video)),
        "files" => GetOrCreate(key, () => new FilesView()),
        "apps" => GetOrCreate(key, () =>
        {
            var apps = new AppsView(); apps.CountChanged += count => _installed.Text = $"Installed ({count})"; return apps;
        }),
        _ => _devicePage,
    };

    private Control GetOrCreate(string key, Func<Control> make)
    {
        if (!_treePages.TryGetValue(key, out var page))
            page = _treePages[key] = make();
        return page;
    }

    internal void PreviewModule(string key)
    {
        if (App.RenderSkinPath == null) throw new InvalidOperationException("Preview is only available in render mode.");
        ShowTree(key);
        if (ModulePage(key) is ContactsView contacts) contacts.Preview();
        if (ModulePage(key) is MessagesView messages) messages.Preview();
        if (ModulePage(key) is AppsView apps) apps.Preview();
    }

    public void OpenModule(string key) => ShowTree(key);

    private void ShowTree(string key)
    {
        if (_tree == null) return;
        if (key != "device" && !MenuEntries.Any(entry => entry.Key == key)) throw new ArgumentException("Unknown device module", nameof(key));
        SelectedModule = key;
        var page = ModulePage(key);
        // detach any stale visual parent (singleton pages switch trees)
        switch (page.Parent)
        {
            case Panel pp: pp.Children.Remove(page); break;
            case Border pb: pb.Child = null; break;
            case Decorator pd: pd.Child = null; break;
            case ContentControl pc: pc.Content = null; break;
        }
        _tree.Children.Clear();
        _tree.Children.Add(page);
        MarkSelected(key);
        if (key == "device") Refresh();
    }

    /// <summary>Load the cmd-205 device dump (idempotent, best effort).</summary>
    public void Refresh()
    {
        if (_loaded || !ConnectionManager.Instance.IsConnected) return;
        _loaded = true;
        _ = Load();
    }

    private async System.Threading.Tasks.Task Load()
    {
        var manager = ConnectionManager.Instance;
        int version = manager.ConnectionVersion;
        _status.Text = "Loading device information…";
        try
        {
            var info = await ConnectionManager.Instance.GetDeviceInfoAsync();
            if (!manager.IsConnected || manager.ConnectionVersion != version) return;
            var summary = DeviceSummary.FromFields(info);
            _infoPanel.Children.Clear();
            _infoPanel.Children.Add(new TextBlock { Text = summary.Model.Length > 0 ? summary.Model : "My device",
                Classes = { "h1" } });
            foreach (var (label, value) in summary.Details().Where(item => item.Value.Length > 0))
            {
                _infoPanel.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = label, Foreground = Brushes.DimGray, Width = 160 },
                        new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, MaxWidth = 500 },
                    }
                });
            }
            _status.Text = "Reported by your phone. Storage capacity does not include free-space information.";
        }
        catch (Exception e)
        {
            if (manager.ConnectionVersion != version) return;
            _loaded = false;
            _status.Text = $"Unable to load device information: {e.Message}";
        }
    }
}
