using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HiSuitePort.Core;
using HiSuitePort.App.DuiLib;
using System.Xml.Linq;
namespace HiSuitePort.App;

/// <summary>Linux firmware-selector extension inside the original System Update shell.</summary>
public sealed class CustomFirmwareView : UserControl
{
    private readonly CustomFirmwareContext _context;
    private readonly ComboBox _source = new() { ItemsSource = new[] { "Firm Finder v2", "User firmwares", "Manual package versions" }, SelectedIndex = 0, Width = 190 };
    private readonly ComboBox _rows = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _selectors = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox[] _expected = Enumerable.Range(0, 3).Select(_ => new TextBox { FontSize = 12 }).ToArray();
    private readonly TextBox[] _query = Enumerable.Range(0, 3).Select(_ => new TextBox { FontSize = 12 }).ToArray();
    private readonly ComboBox _route = new() { ItemsSource = new[] { "BL recovery query", "Normal update query" }, SelectedIndex = 0, Width = 180 };
    private readonly CheckBox _rollback = new() { Content = "Downgrade (erases data when installed)" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button _load = new() { Content = "Load catalogue" };
    private bool _loading;
    public event Action? Back;
    public event Action<CustomFirmwareQuery>? Check;

    public CustomFirmwareView(CustomFirmwareContext context)
    {
        _context = context;
        var renderer = new DuiRenderer(SkinPages.Root);
        renderer.LoadDocument("systemupdate.xml");
        var top = renderer.BuildElement(new XElement(renderer.NamedXml["systemupdate_install_top"]));
        renderer.Clicked += (name, _) => { if (name == "closebtn") Back?.Invoke(); };
        var check = new Button { Content = "Check authorization", Classes = { "primary" } };
        var back = new Button { Content = "Back" };
        back.Click += (_, _) => Back?.Invoke();
        check.Click += (_, _) =>
        {
            try
            {
                var versions = new OtaInstalledVersions(Value(_query[0]), Value(_query[1]), Value(_query[2]));
                var target = context.Installed with { Versions = versions,
                    PackageType = (_rows.SelectedItem as CustomFirmwareCatalogRow)?.PackageType ?? "full" };
                string[] expected = _expected.Select(Value).Where(v => v.Length > 0).ToArray();
                var query = new CustomFirmwareQuery(target, expected, _route.SelectedIndex == 0 ? 2 : 1, _rollback.IsChecked == true);
                Check?.Invoke(query);
            }
            catch (Exception e) { _status.Text = e.Message; }
        };
        _load.Click += async (_, _) => await Load();
        _source.SelectionChanged += (_, _) =>
        {
            _rows.ItemsSource = null; _selectors.ItemsSource = null;
            _load.IsEnabled = _source.SelectedIndex != 2;
            SetVersions(context.Installed.Versions, _query); SetVersions(context.Installed.Versions, _expected);
            _status.Text = _source.SelectedIndex == 2 ? "Enter exact package versions; model and region come from the connected phone." : "Load the public catalogue, then choose a target and query selector.";
        };
        _rows.SelectionChanged += (_, _) =>
        {
            if (_rows.SelectedItem is not CustomFirmwareCatalogRow row) return;
            for (int i = 0; i < 3; i++) _expected[i].Text = row.ExpectedVersions.FirstOrDefault(v => i == 0
                ? !v.Contains("-CUST ") && !v.Contains("-PRELOAD ") : v.Contains(i == 1 ? "-CUST " : "-PRELOAD ")) ?? "";
            _route.SelectedIndex = row.RequestType == 2 ? 0 : 1;
            _selectors.ItemsSource = row.Selectors.Select((v, i) => $"{i + 1}: {v.Base} / {v.Cust} / {v.Preload}").ToArray();
            _selectors.SelectedIndex = 0;
        };
        _selectors.SelectionChanged += (_, _) =>
        {
            if (_rows.SelectedItem is CustomFirmwareCatalogRow row && _selectors.SelectedIndex >= 0)
                SetVersions(row.Selectors[_selectors.SelectedIndex], _query);
        };
        SetVersions(context.Installed.Versions, _expected); SetVersions(context.Installed.Versions, _query);
        var form = new StackPanel { Margin = new Thickness(26, 16), Spacing = 8 };
        form.Children.Add(new TextBlock { Text = "Custom firmware · HiSuite Proxy", FontSize = 19, Foreground = Brushes.Black });
        form.Children.Add(new TextBlock { Text = $"{context.Model} · {context.Installed.CustC} · {context.Installed.VendorCountry}", FontSize = 12 });
        form.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { _source, _load } });
        form.Children.Add(_rows);
        form.Children.Add(new TextBlock { Text = "Target package versions (base can be supplied by Huawei for catalogue pairs)", FontSize = 12 });
        foreach (var field in _expected) form.Children.Add(field);
        form.Children.Add(new TextBlock { Text = "Catalogue query selectors", FontSize = 12 });
        form.Children.Add(_selectors);
        foreach (var field in _query) form.Children.Add(field);
        form.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { _route, _rollback } });
        form.Children.Add(new TextBlock { Text = "Huawei must approve the selected set and the phone must accept its unchanged signed authorization. This check does not download firmware or reboot.", TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        form.Children.Add(_status);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(20, 8), Spacing = 10, Children = { back, check } };
        var grid = new Grid { RowDefinitions = new RowDefinitions("38,*,Auto") };
        grid.Children.Add(top);
        var scroll = new ScrollViewer { Content = form }; Grid.SetRow(scroll, 1); grid.Children.Add(scroll);
        Grid.SetRow(footer, 2); grid.Children.Add(footer);
        Content = new Border { Width = 700, Height = 555, Background = Brushes.White,
            BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(1), Child = grid };
        HorizontalAlignment = HorizontalAlignment.Center; VerticalAlignment = VerticalAlignment.Center;
    }
    private static string Value(TextBox box) => box.Text?.Trim() ?? "";
    private static void SetVersions(OtaInstalledVersions v, TextBox[] boxes)
    { boxes[0].Text = v.Base; boxes[1].Text = v.Cust; boxes[2].Text = v.Preload; }
    private async Task Load()
    {
        if (_loading) return;
        _loading = true; _load.IsEnabled = false; _source.IsEnabled = false;
        _status.Text = "Loading public firmware catalogue…";
        try
        {
            var rows = await CustomFirmwareCatalog.Load(_source.SelectedIndex == 1);
            var matching = rows.Where(r => r.Model == _context.Model && r.Region == _context.Installed.CustC &&
                r.VendorCountry == _context.Installed.VendorCountry).ToArray();
            _rows.ItemsSource = matching;
            _status.Text = matching.Length == 0 ? "No matching entries. Try User firmwares or Manual package versions. Catalogue entries do not guarantee authorization." : $"{matching.Length} matching entries. Choose a target, then check authorization.";
            if (matching.Length > 0) _rows.SelectedIndex = 0;
        }
        catch (Exception e) { _status.Text = "Catalogue unavailable: " + e.Message + " Manual package versions remain available."; }
        finally { _loading = false; _source.IsEnabled = true; _load.IsEnabled = _source.SelectedIndex != 2; }
    }
}
