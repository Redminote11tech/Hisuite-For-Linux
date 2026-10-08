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
    private readonly ComboBox _source = new() { ItemsSource = new[] { "Firm Finder v2", "User firmwares", "Manual package versions" }, SelectedIndex = 0, Width = 240 };
    private readonly ComboBox _rows = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _selectors = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox[] _expected = Enumerable.Range(0, 3).Select(_ => new TextBox { FontSize = 12 }).ToArray();
    private readonly TextBox[] _query = Enumerable.Range(0, 3).Select(_ => new TextBox { FontSize = 12 }).ToArray();
    private readonly ComboBox _route = new() { ItemsSource = new[] { "BL recovery query", "Normal update query" }, SelectedIndex = 0, Width = 180 };
    private readonly CheckBox _rollback = new() { Content = "Downgrade (erases data when installed)" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button _load;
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
        _load = SkinPages.Button(renderer, "Load catalogue", width: 140);
        var check = SkinPages.Button(renderer, "Check authorization", true, 180);
        check.IsEnabled = false;
        var back = SkinPages.Button(renderer, "Back", width: 100);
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
        var advanced = new StackPanel { Spacing = 8 };
        _rows.PlaceholderText = "Load a catalogue to choose firmware";
        _selectors.PlaceholderText = "Compatibility profile";
        _rows.IsEnabled = false;
        _load.Click += async (_, _) => await Load();
        _source.SelectionChanged += (_, _) =>
        {
            _rows.ItemsSource = null; _selectors.ItemsSource = null; _rows.IsEnabled = false;
            foreach (var field in _expected) field.IsReadOnly = _source.SelectedIndex != 2;
            check.IsEnabled = _source.SelectedIndex == 2;
            _load.IsEnabled = _source.SelectedIndex != 2;
            SetVersions(context.Installed.Versions, _query);
            if (_source.SelectedIndex == 2) SetVersions(context.Installed.Versions, _expected);
            else foreach (var field in _expected) field.Text = "";
            _status.Text = _source.SelectedIndex == 2 ? "Enter exact package versions; model and region come from the connected phone." : "Load the public catalogue, then choose a target and query selector.";
        };
        _rows.SelectionChanged += (_, _) =>
        {
            if (_rows.SelectedItem is not CustomFirmwareCatalogRow row) return;
            check.IsEnabled = true;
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
        SetVersions(context.Installed.Versions, _query);
        var form = new StackPanel { Margin = new Thickness(26, 12), Spacing = 4 };
        form.Children.Add(new TextBlock { Text = "Custom firmware", FontSize = 19, Foreground = Brushes.Black });
        form.Children.Add(new TextBlock { Text = $"{context.Model} · {context.Installed.CustC} · {context.Installed.VendorCountry}", FontSize = 12 });
        form.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { _source, _load } });
        form.Children.Add(_rows);
        form.Children.Add(new TextBlock { Text = "Package versions", FontSize = 12 });
        for (int i = 0; i < 3; i++)
        {
            _expected[i].IsReadOnly = true;
            _expected[i].MinHeight = 28; _expected[i].Padding = new Thickness(8, 4);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("64,*") };
            row.Children.Add(new TextBlock { Text = new[] { "Base", "CUST", "Preload" }[i], FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(_expected[i], 1); row.Children.Add(_expected[i]); form.Children.Add(row);
        }
        advanced.Children.Add(new TextBlock { Text = "Huawei query versions · compatibility profile", FontSize = 12 });
        advanced.Children.Add(_selectors);
        foreach (var field in _query) advanced.Children.Add(field);
        advanced.Children.Add(_route);
        form.Children.Add(new Expander { Header = "Advanced options", Content = advanced, HorizontalAlignment = HorizontalAlignment.Stretch });
        form.Children.Add(_rollback);
        form.Children.Add(new TextBlock { Text = "Check authorization does not download, install firmware or reboot.", TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        form.Children.Add(_status);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(26, 12), Spacing = 10, Children = { back, check } };
        var grid = new Grid { RowDefinitions = new RowDefinitions("38,*,Auto") };
        grid.Children.Add(top);
        var scroll = new ScrollViewer { Content = form, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto }; Grid.SetRow(scroll, 1); grid.Children.Add(scroll);
        Grid.SetRow(footer, 2); grid.Children.Add(footer);
        Content = new Border { Width = 662, Height = 507, Background = Brushes.White,
            BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(1), Child = grid };
        HorizontalAlignment = HorizontalAlignment.Center; VerticalAlignment = VerticalAlignment.Center;
    }
    internal void ReportError(string message) => _status.Text = message;

    internal void PreviewAdvanced()
    {
        _source.SelectedIndex = 2;
        var border = (Border)Content!;
        var grid = (Grid)border.Child!;
        var form = (StackPanel)((ScrollViewer)grid.Children[1]).Content!;
        form.Children.OfType<Expander>().Single().IsExpanded = true;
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
            _rows.ItemsSource = matching; _rows.IsEnabled = matching.Length > 0;
            _status.Text = matching.Length == 0 ? "No matching entries. Try User firmwares or Manual package versions. Catalogue entries do not guarantee authorization." : $"{matching.Length} matching entries. Choose a target, then check authorization.";
            if (matching.Length > 0) _rows.SelectedIndex = 0;
        }
        catch (Exception e) { _status.Text = "Catalogue unavailable: " + e.Message + " Manual package versions remain available."; }
        finally { _loading = false; _source.IsEnabled = true; _load.IsEnabled = _source.SelectedIndex != 2; }
    }
}
