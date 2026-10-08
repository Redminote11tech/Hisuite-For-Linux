using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using System.Buffers.Binary;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace HiSuitePort.App.DuiLib;

/// <summary>Nine-slice (9-patch) rendered image, matching DuiLib's
/// corner='l,t,r,b' + optional source='l,t,r,b' image attributes.</summary>
public sealed class DuiNinePatch : Grid
{
    private readonly Image[] _parts = new Image[9];
    private static readonly GridLength[] RowsMap = { GridLength.Auto, new(1, GridUnitType.Star), GridLength.Auto };
    private static readonly GridLength[] ColsMap = { GridLength.Auto, new(1, GridUnitType.Star), GridLength.Auto };

    public DuiNinePatch(string? file, string? source, string? corner, string skinRoot)
    {
        var bmp = LoadBitmap(file, skinRoot);
        if (bmp == null) return;

        Avalonia.Rect srcRect = ParseRect(source) ?? new Avalonia.Rect(0, 0, bmp.PixelSize.Width, bmp.PixelSize.Height);
        (int cl, int ct, int cr, int cb) = ParseCorner(corner);

        for (int i = 0; i < 9; i++)
        {
            int col = i % 3, row = i / 3;
            int sx = (int)srcRect.X, sy = (int)srcRect.Y;
            int sw = (int)srcRect.Width, sh = (int)srcRect.Height;
            int x = col == 0 ? sx : col == 1 ? sx + cl : sx + sw - cr;
            int y = row == 0 ? sy : row == 1 ? sy + ct : sy + sh - cb;
            int w = col == 1 ? sw - cl - cr : col == 0 ? cl : cr;
            int h = row == 1 ? sh - ct - cb : row == 0 ? ct : cb;
            if (w <= 0 || h <= 0) continue;
            var crop = new CroppedBitmap(bmp, new Avalonia.PixelRect(x, y, w, h));
            _parts[i] = new Image { Source = crop, Stretch = Stretch.Fill };
        }

        // Fixed pixel corners are essential: auto sizing can expand cropped
        // bitmap corners and distort the original rounded HiSuite buttons.
        this.RowDefinitions.Add(new RowDefinition(new GridLength(ct)));
        this.RowDefinitions.Add(new RowDefinition(new GridLength(1, GridUnitType.Star)));
        this.RowDefinitions.Add(new RowDefinition(new GridLength(cb)));
        this.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(cl)));
        this.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
        this.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(cr)));
        for (int i = 0; i < 9; i++)
        {
            int col = i % 3, row = i / 3;
            if (_parts[i] != null)
            {
                Grid.SetRow(_parts[i], row);
                Grid.SetColumn(_parts[i], col);
                Children.Add(_parts[i]);
            }
        }
        ClipToBounds = true;
    }

    private static Avalonia.Rect? ParseRect(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var p = s.Split(',').Select(int.Parse).ToArray();
        if (p.Length < 4) return null;
        if (p[2] < p[0] || p[3] < p[1]) return new Avalonia.Rect(p[0], p[1], p[2], p[3]); // w,h form
        return new Avalonia.Rect(p[0], p[1], p[2] - p[0], p[3] - p[1]);
    }

    private static (int, int, int, int) ParseCorner(string? s)
    {
        if (string.IsNullOrEmpty(s)) return (0, 0, 0, 0);
        var p = s.Split(',').Select(int.Parse).ToArray();
        return (p[0], p.Length > 1 ? p[1] : 0, p.Length > 2 ? p[2] : 0, p.Length > 3 ? p[3] : 0);
    }

    internal static IImage? LoadImage(string? file, string skinRoot, string? source)
    {
        var bitmap = LoadBitmap(file, skinRoot);
        if (bitmap == null) return null;
        var rect = ParseRect(source);
        if (rect is { } r && r.Width > 0 && r.Height > 0 && r.X >= 0 && r.Y >= 0 &&
            r.Right <= bitmap.PixelSize.Width && r.Bottom <= bitmap.PixelSize.Height)
            return new CroppedBitmap(bitmap, new Avalonia.PixelRect((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height));
        return bitmap;
    }

    internal static Bitmap? LoadBitmap(string? file, string skinRoot)
    {
        if (string.IsNullOrEmpty(file)) return null;
        try
        {
            // skin XMLs sometimes use Windows separators (file='Picture\x.png')
            string path = Path.Combine(skinRoot, file.Replace('\\', '/'));
            return File.Exists(path) ? new Bitmap(path) : null;
        }
        catch { return null; }
    }
}

/// <summary>DuiLib Progress: bkimage + foreimage 9-patch, Value 0-100.</summary>
public sealed class DuiProgress : Panel
{
    private readonly DuiNinePatch _fore;
    private double _value;

    public double Value
    {
        get => _value;
        set { _value = Math.Clamp(value, 0, 100); InvalidateArrange(); InvalidateVisual(); }
    }

    public DuiProgress(string skinRoot, string? bkimage, string? bksource, string? bkcorner,
        string? foreimage, string? foresource, string? forecorner)
    {
        var bk = new DuiNinePatch(bkimage, bksource, bkcorner, skinRoot);
        _fore = new DuiNinePatch(foreimage, foresource, forecorner, skinRoot);
        Children.Add(bk);
        Children.Add(_fore);
        ClipToBounds = true;
    }

    protected override Size MeasureOverride(Size available)
    {
        foreach (var c in Children) c.Measure(available);
        return new Size(double.IsFinite(available.Width) ? available.Width : 0,
            Children.Count > 0 && double.IsFinite(Children[0].DesiredSize.Height) ? Children[0].DesiredSize.Height : 8);
    }

    protected override Size ArrangeOverride(Size final)
    {
        foreach (var c in Children)
            c.Arrange(new Avalonia.Rect(0, 0, final.Width, final.Height));
        _fore.Clip = new RectangleGeometry(new Avalonia.Rect(0, 0, final.Width * _value / 100.0, final.Height));
        return final;
    }
}
