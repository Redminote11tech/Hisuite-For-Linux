using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;
using System.Xml.Linq;

namespace HiSuitePort.App;

/// <summary>Download-only extension. Deliberately has no ConnectionManager or device APIs.</summary>
public sealed class LocalFirmwareView : UserControl
{
    private readonly TextBox _model = new() { Watermark = "Model, e.g. NOH-AN00", Width = 180 };
    private readonly TextBox _version = new() { Watermark = "Version, e.g. 4.2.0.196", Width = 180 };
    private readonly TextBox _region = new() { Watermark = "CUST, e.g. C00", Width = 100 };
    private readonly ComboBox _packages = new() { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Search for a full base package", IsEnabled = false };
    private readonly TextBox _url = new() { Watermark = "Huawei CDN package directory / filelist.xml URL", FontSize = 12 };
    private readonly TextBox _exact = new() { Watermark = "Exact base version, e.g. NOH-LGRP1-CHN …", FontSize = 12 };
    private readonly CheckBox _keepZip = new() { Content = "Keep the downloaded ZIP too", IsChecked = false };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 100, Height = 6, IsVisible = false };
    private readonly Button _search, _save, _back;
    private CancellationTokenSource? _cancel;
    private bool _busy;
    private long _tick;
    public event Action? Back;

    public LocalFirmwareView(string model = "", string version = "", string region = "")
    {
        _model.Text = model; _version.Text = version; _region.Text = region;
        var renderer = new DuiRenderer(SkinPages.Root); renderer.LoadDocument("systemupdate.xml");
        var top = renderer.BuildElement(new XElement(renderer.NamedXml["systemupdate_install_top"]));
        renderer.Clicked += (name, _) => { if (name == "closebtn" && !_busy) Back?.Invoke(); };
        _search = SkinPages.Button(renderer, "Search", width: 90);
        _save = SkinPages.Button(renderer, "Save base.UPDATE.APP…", true, 210);
        _save.IsEnabled = false;
        _url.TextChanged += (_, _) => UpdateSave();
        _exact.TextChanged += (_, _) => UpdateSave();
        _back = SkinPages.Button(renderer, "Back", width: 100);
        _search.Click += async (_, _) => await Search();
        _save.Click += async (_, _) => await Save();
        _back.Click += (_, _) => { if (_busy) _cancel?.Cancel(); else Back?.Invoke(); };
        _packages.SelectionChanged += (_, _) =>
        {
            if (_packages.SelectedItem is LocalFirmwarePackage p) { _url.Text = p.Url; _exact.Text = p.Version; }
        };
        var form = new StackPanel { Margin = new Thickness(26, 12), Spacing = 8 };
        form.Children.Add(new TextBlock { Text = "Local firmware archive", FontSize = 19, Foreground = Brushes.Black });
        form.Children.Add(new TextBlock { Text = "Save a full base container to this computer. No phone connection or update offer needed.", TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        form.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { _model, _version, _region, _search } });
        form.Children.Add(_packages);
        form.Children.Add(new TextBlock { Text = "Exact base package version and Huawei CDN URL", FontSize = 12 });
        form.Children.Add(_exact); form.Children.Add(_url);
        form.Children.Add(_keepZip);
        form.Children.Add(new TextBlock { Text = "Already-installed versions can be saved if their full package is available. ZIP and extracted APP need space together during extraction. This screen never sends firmware to the phone.", TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        form.Children.Add(_progress); form.Children.Add(_status);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(26, 12), Spacing = 10, Children = { _back, _save } };
        var grid = new Grid { RowDefinitions = new RowDefinitions("38,*,Auto") }; grid.Children.Add(top);
        var scroll = new ScrollViewer { Content = form, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 1); grid.Children.Add(scroll); Grid.SetRow(footer, 2); grid.Children.Add(footer);
        Content = new Border { Width = 662, Height = 507, Background = Brushes.White, BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(1), Child = grid };
        HorizontalAlignment = HorizontalAlignment.Center; VerticalAlignment = VerticalAlignment.Center;
    }

    private void UpdateSave() => _save.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(_exact.Text) && !string.IsNullOrWhiteSpace(_url.Text);

    private void Busy(bool value)
    {
        _busy = value; _search.IsEnabled = !value; UpdateSave();
        _model.IsEnabled = _version.IsEnabled = _region.IsEnabled = _url.IsEnabled = _exact.IsEnabled = _keepZip.IsEnabled = !value;
        _packages.IsEnabled = !value && _packages.ItemCount > 0;
        ((Grid)_back.Content!).Children.OfType<TextBlock>().Single().Text = value ? "Cancel" : "Back";
        ToolTip.SetTip(_back, value ? "Cancel the current local operation" : "Return to System Update");
    }
    private async Task Search()
    {
        if (_busy) return;
        _cancel = new(); Busy(true); _status.Text = "Loading fresh public catalogues…";
        try
        {
            _packages.ItemsSource = null; _url.Text = _exact.Text = "";
            var result = await LocalFirmwareArchive.SearchDetailed(_model.Text ?? "", _version.Text ?? "", _region.Text ?? "", _cancel.Token);
            var rows = result.Packages;
            _packages.ItemsSource = rows;
            _status.Text = SearchStatus(result);
            if (rows.Length > 0) _packages.SelectedIndex = 0;
        }
        catch (OperationCanceledException) { _status.Text = "Search cancelled."; }
        catch (Exception e) { _status.Text = e.Message; }
        finally { Busy(false); _cancel.Dispose(); _cancel = null; }
    }
    private static string SearchStatus(LocalFirmwareSearchResult result) => result.Packages.Length != 0
        ? $"{result.Packages.Length} base packages. Select the exact version to save locally."
        : result.ModelListed
            ? "The model is listed, but no base package matches these version/region filters. Check the filters or supply an exact Huawei CDN URL."
            : "This model is not listed in the current public catalogues. No phone connection is needed. You can enter an exact Huawei CDN URL if available.";

    internal void PreviewMissingModel()
    {
        if (App.RenderSkinPath == null) throw new InvalidOperationException("Render mode required.");
        _model.Text = "P7-L10";
        _version.Text = _region.Text = "";
        _status.Text = SearchStatus(new([], false, 0));
    }
    private async Task Save()
    {
        if (_busy) return;
        try
        {
            var top = TopLevel.GetTopLevel(this); if (top == null) return;
            var folders = await top.StorageProvider.OpenFolderPickerAsync(new() { Title = "Save base.UPDATE.APP on computer", AllowMultiple = false });
            if (folders.Count == 0) return;
            string? destination = folders[0].TryGetLocalPath(); if (destination == null) return;
            var request = new LocalFirmwarePackage(_exact.Text?.Trim() ?? "", _url.Text?.Trim() ?? "", _model.Text?.Trim() ?? "", _region.Text?.Trim() ?? "");
            _cancel = new(); Busy(true); _progress.IsVisible = true; _progress.IsIndeterminate = true;
            _status.Text = "Checking base package on Huawei CDN…";
            var result = await LocalFirmwareArchive.DownloadBase(request, destination, _keepZip.IsChecked == true, Report, _cancel.Token);
            _status.Text = "Saved " + result.UpdateApps.Single() + ". Nothing sent to the phone.";
        }
        catch (OperationCanceledException) { _status.Text = "Download cancelled. Incomplete APP output was not published."; }
        catch (Exception e) { _status.Text = e.Message; }
        finally { Busy(false); _progress.IsVisible = false; _cancel?.Dispose(); _cancel = null; }
    }
    private void Report(OtaProgress p)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (p.Done != p.Total && now - _tick < System.Diagnostics.Stopwatch.Frequency / 10) return;
        _tick = now;
        Dispatcher.UIThread.Post(() => { _status.Text = p.Step; _progress.IsIndeterminate = p.Total is not > 0;
            if (p.Done is { } done && p.Total is > 0) _progress.Value = 100d * done / p.Total.Value; });
    }
}
