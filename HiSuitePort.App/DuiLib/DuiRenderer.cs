using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using System.Xml.Linq;

namespace HiSuitePort.App.DuiLib;

/// <summary>
/// Renders the ORIGINAL Huawei HiSuite DuiLib skin XML (skin/hisuite/*.xml)
/// directly into an Avalonia control tree. The layout, sizes, colours, text
/// and images are the ones Huawei shipped — this is a renderer, not a
/// re-creation. Supports the subset used by skin.xml/toptitle.xml/home.xml/
/// statusbar.xml/myphone.xml: VerticalLayout/HorizontalLayout (fixed + star
/// sizing, inset, childpadding, float pos), Control/Text/Label/Button/Option/
/// Progress/Container/TabLayout, bkcolor/bkimage/normalimage/hotimage/
/// pushedimage (file/dest/corner/source), font.xml includes, and custom tags
/// resolved as same-named skin includes (&lt;home /&gt; → home.xml).
/// </summary>
public sealed class DuiRenderer
{
    private readonly string _skinRoot;
    public HashSet<string> MaterializeHidden { get; } = new();
    public Dictionary<string, List<Control>> Groups { get; } = new();
    private Dictionary<string, string>? _language;

    private static readonly HashSet<string> _knownElements = new()
    {
        "Window", "VerticalLayout", "HorizontalLayout", "Control", "Text",
        "Label", "Button", "Option", "GroupButton", "Progress", "Container",
        "TabLayout", "Include", "Default",
        "Edit", "RichEdit", "CheckBox", "ButtonGif", "GifAnim", "Slider",
        "Combo", "List", "ListEx", "ShortCutList", "TileLayout", "PictureList",
        "PictureOtherList", "VideoList", "VideoOtherList", "FunctionList",
        "ExpandableList", "ListHeader", "ListHeaderItem",
    };
    /// <summary>Elements that render as a plain host border the views fill
    /// with functional content (the skin's list controls).</summary>
    private static readonly HashSet<string> _listHosts = new()
    {
        "List", "ListEx", "ShortCutList", "TileLayout", "PictureList",
        "PictureOtherList", "VideoList", "VideoOtherList", "FunctionList",
        "ExpandableList", "ListHeader",
    };
    private readonly Dictionary<string, (string Name, double Size, bool Bold)> _fonts = new();
    public Dictionary<string, Control> Named { get; } = new();
    public Dictionary<string, XElement> NamedXml { get; } = new();

    private static readonly string FontFamily =
        "Microsoft YaHei, Noto Sans CJK SC, WenQuanYi Zen Hei, Noto Sans, DejaVu Sans";

    public DuiRenderer(string skinRoot) => _skinRoot = skinRoot;

    public Control LoadDocument(string xmlFile, Action<XElement>? configure = null)
    {
        if (_language == null)
        {
            try
            {
                var lang = new Dictionary<string, string>();
                var langDoc = XDocument.Load(Path.Combine(_skinRoot, "Language_en-rUS.xml"));
                foreach (var item in langDoc.Descendants("item"))
                {
                    var id = item.Attribute("textid")?.Value;
                    if (id != null) lang[id] = item.Value;
                }
                _language = lang;
            }
            catch { _language = new Dictionary<string, string>(); }
        }
        var doc = XDocument.Load(Path.Combine(_skinRoot, xmlFile));
        var root = doc.Root ?? throw new InvalidDataException(xmlFile);
        configure?.Invoke(root);
        var children = root.Elements().ToList();
        if (children.Count == 1) return Build(children[0]);
        // multiple roots → vertical layout
        return Build(new XElement("VerticalLayout", children));
    }

    private void LoadFonts(string file)
    {
        try
        {
            var doc = XDocument.Load(Path.Combine(_skinRoot, file));
            int id = 0;
            foreach (var f in doc.Descendants("Font"))
            {
                _fonts[id.ToString()] = (
                    f.Attribute("name")?.Value ?? "Microsoft YaHei",
                    (double?)f.Attribute("size") ?? 12,
                    (bool?)f.Attribute("bold") == true);
                id++;
            }
        }
        catch { /* font file optional */ }
    }

    // -- attribute helpers ----------------------------------------------------

    private static string? A(XElement e, string name) => e.Attribute(name)?.Value;

    /// <summary>Original app resolves textid through its language tables
    /// (Language_en-rUS.xml); the XML text attr is only the zh-CN fallback.
    /// Runtime {…} format placeholders ({0}, {f 1}{c #7f7f7f} html-ish tags)
    /// have no binding here — strip them.</summary>
    private string TextOf(XElement e)
    {
        var id = A(e, "textid");
        string s = id != null && _language != null && _language.TryGetValue(id, out var v)
            ? v : A(e, "text") ?? "";
        if (s.Contains('{'))
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\{[^}]*\}", "");
        return s;
    }

    private static Color? ColorAttr(XElement e, string name)
    {
        var v = A(e, name);
        if (string.IsNullOrEmpty(v)) return null;
        v = v.Trim();
        try
        {
            if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                uint argb = Convert.ToUInt32(v[2..], 16);
                // DuiLib legacy rule: TEXT colours with alpha 00 are opaque.
                if ((argb & 0xFF000000) == 0 && name.StartsWith("text"))
                    argb |= 0xFF000000;
                return Color.FromUInt32(argb);
            }
            if (v.StartsWith('#')) return Color.Parse(v);
        }
        catch { }
        return null;
    }

    private static (Thickness? inset, Thickness? padding) Insets(XElement e)
    {
        Thickness? Parse(string? v)
        {
            if (string.IsNullOrEmpty(v)) return null;
            var p = v.Split(',').Select(int.Parse).ToArray();
            return p.Length == 4 ? new Thickness(p[0], p[1], p[2], p[3]) : null;
        }
        return (Parse(A(e, "inset")), Parse(A(e, "textpadding")));
    }

    private static (int l, int t, int r, int b)? PosAttr(string? v)
    {
        if (string.IsNullOrEmpty(v)) return null;
        var p = v.Split(',').Select(int.Parse).ToArray();
        return p.Length == 4 ? (p[0], p[1], p[2], p[3]) : null;
    }

    private record ImageSpec(string? File, Avalonia.Rect? Dest, string? Corner, string? Source);

    private static ImageSpec? ParseImage(string? v)
    {
        if (string.IsNullOrEmpty(v)) return null;
        string? file = null, corner = null, source = null;
        Avalonia.Rect? dest = null;
        foreach (var part in v.Split('\''))
        {
            var t = part.Trim();
            if (t.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                t.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                t.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase) ||
                t.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ||
                t.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
                file = t;
        }
        foreach (var attr in v.Split(new[] { "' " }, StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = attr.Trim().Replace("'", "").Split('=');
            if (kv.Length != 2) continue;
            if (kv[0] == "dest")
            {
                var p = kv[1].Split(',').Select(int.Parse).ToArray();
                if (p.Length == 4)
                {
                    if (p[2] < p[0]) dest = new Avalonia.Rect(p[0], p[1], p[2], p[3]);
                    else dest = new Avalonia.Rect(p[0], p[1], p[2] - p[0], p[3] - p[1]);
                }
            }
            else if (kv[0] == "corner") corner = kv[1];
            else if (kv[0] is "source" or "src") source = kv[1];
        }
        if (file == null && dest == null) return null;
        return new ImageSpec(file, dest, corner, source);
    }

    private Control ImageControl(ImageSpec spec)
    {
        if (spec.Corner != null)
            return new DuiNinePatch(spec.File, spec.Source, spec.Corner, _skinRoot);
        var img = new Image { Stretch = Stretch.Fill };
        if (spec.Dest != null)
        {
            img.Width = spec.Dest.Value.Width;
            img.Height = spec.Dest.Value.Height;
            if (spec.File != null) img.Source = DuiNinePatch.LoadImage(spec.File, _skinRoot, spec.Source);
            return CanvasWrap(img, spec.Dest.Value);
        }
        if (spec.File != null) img.Source = DuiNinePatch.LoadImage(spec.File, _skinRoot, spec.Source);
        return img;
    }

    private static Control CanvasWrap(Control c, Avalonia.Rect dest)
    {
        var canvas = new Canvas();
        Canvas.SetLeft(c, dest.X);
        Canvas.SetTop(c, dest.Y);
        canvas.Children.Add(c);
        return canvas;
    }

    // -- element builder --------------------------------------------------------

    private Control Build(XElement e)
    {
        // custom tags = skin includes (<home/>, <toptitle/>, <statusbar/> …)
        if (e.Name.LocalName is not ("Window" or "VerticalLayout" or "HorizontalLayout" or
            "Control" or "Text" or "Label" or "Button" or "Option" or "Progress" or
            "Container" or "TabLayout" or "Include" or "Default" or "GroupButton" or
            "Edit" or "RichEdit" or "CheckBox" or "ButtonGif" or "GifAnim" or "Slider" or
            "Combo") && !_listHosts.Contains(e.Name.LocalName) &&
            e.Name.LocalName is not ("ListHeaderItem" or "ListContainerElement"))
            return BuildInclude(e.Name.LocalName, e);

        var result = e.Name.LocalName switch
        {
            "Include" => Include(e),
            "Default" => new Decorator(),           // scrollbar defaults: ignored
            "VerticalLayout" or "HorizontalLayout" or "ListHeader" or "ListContainerElement" => Layout(e),
            "Text" or "Label" or "ListHeaderItem" => TextBlockEl(e),
            "Button" or "Option" or "GroupButton" => ButtonEl(e),
            "Progress" => ProgressEl(e),
            "Container" => ContainerEl(e),
            "TabLayout" => TabEl(e),
            "Control" => ControlEl(e),
            "Edit" or "RichEdit" => EditEl(e),
            "CheckBox" => CheckBoxEl(e),
            "ButtonGif" or "GifAnim" => GifEl(e),
            "Slider" => SliderEl(e),
            "Combo" => ComboEl(e),
            _ when _listHosts.Contains(e.Name.LocalName) => ListHostEl(e),
            "Window" => Build(e.Elements().First()),
            _ => new Decorator(),
        };
        if (A(e, "enabled") == "false") result.IsEnabled = false;
        if (A(e, "group") is { } group)
        {
            if (!Groups.TryGetValue(group, out var controls)) Groups[group] = controls = new();
            controls.Add(result);
        }
        // DuiLib padding is the outer control margin; textpadding and inset
        // are separate. Ignoring it shifts nearly every original dialog.
        if (A(e, "padding") is { } paddingText)
        {
            var values = paddingText.Split(',').Select(double.Parse).ToArray();
            if (values.Length == 4)
                result.Margin = new Thickness(result.Margin.Left + values[0], result.Margin.Top + values[1],
                    result.Margin.Right + values[2], result.Margin.Bottom + values[3]);
        }
        return result;
    }

    private Control BuildInclude(string tag, XElement e)
    {
        string file = tag + ".xml";
        if (!File.Exists(Path.Combine(_skinRoot, file))) return new Decorator();
        var saved = Named; // names are global across includes
        var doc = XDocument.Load(Path.Combine(_skinRoot, file));
        var root = doc.Root!;
        var children = root.Elements().ToList();
        Control built = children.Count == 1 ? Build(children[0])
            : Build(new XElement("VerticalLayout", children));
        if (A(e, "bkcolor") != null && built is Border b)
            b.Background = new SolidColorBrush(ColorAttr(e, "bkcolor") ?? Colors.White);
        return built;
    }

    private Control Include(XElement e)
    {
        var source = A(e, "source");
        if (source != null && source.Contains("font")) { LoadFonts(source); return new Decorator(); }
        if (source != null && File.Exists(Path.Combine(_skinRoot, source)))
        {
            var doc = XDocument.Load(Path.Combine(_skinRoot, source));
            return Build(doc.Root!.Elements().First());
        }
        return new Decorator();
    }

    private Control Layout(XElement e)
    {
        bool vertical = e.Name.LocalName == "VerticalLayout";
        var heightAttr = A(e, "height");
        if (A(e, "name") == "link_layout" && heightAttr != null)
        {
            // compat: link tile row renders 112 high in the installed build
            e.SetAttributeValue("height", "112");
        }
        Color? bkcolorOverride = ColorAttr(e, "bkcolor");
        var (inset, _) = Insets(e);
        int? childPad = (int?)e.Attribute("childpadding");

        // float children render on an absolute canvas above the flow layout
        var flowChildren = new List<(XElement El, Control C, double? Size)>();
        var floatChildren = new List<Control>();
        double floatOffset = 0;

        foreach (var child in e.Elements())
        {
            if (child.Name.LocalName == "Default") continue;
            bool hidden = A(child, "visible") == "false";
            if (hidden && !MaterializeHidden.Contains(A(child, "name") ?? "")) continue;
            if (child.Name.LocalName == "Include")
            {
                var inc = Include(child);
                double? incSize = vertical ? (double?)child.Attribute("height") : (double?)child.Attribute("width");
                flowChildren.Add((child, inc, incSize));
                continue;
            }
            Control built;
            try { built = Build(child); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"dui build failed for <{child.Name.LocalName} name={child.Attribute("name")?.Value}>: {ex}");
                built = new Decorator();
            }
            if (hidden) built.IsVisible = false;
            Register(child, built);
            // compat: the installed 14.0.0.370_OVE home screen renders the four
            // link tiles ~146x111 (not the 144x180 the installer skin implies)
            if ((A(child, "name") ?? "").EndsWith("_link_Btn"))
                built.Height = 111;
            if ((A(child, "float") ?? "") == "true" ||
                PosAttr(A(child, "pos")) != null)
            {
                // Two float dialects in the shipped skin: sequential buttons
                // share pos "0,0…" and rely on DuiLib's accumulation between
                // neighbours (header min/max/close); genuinely placed controls
                // carry a nonzero pos.l and are absolute (dialog banner).
                var fpos = PosAttr(A(child, "pos"));
                bool sequential = fpos == null || fpos.Value.l == 0;
                built = LayoutFloat(child, built, sequential ? floatOffset : 0,
                    childPad ?? 0, vertical);
                // unset Width is NaN — adding it would poison every later float pos
                if (sequential)
                    floatOffset += (childPad ?? 0) +
                        (double.IsNaN(built.Width) || double.IsInfinity(built.Width) ? 0 : built.Width);
                floatChildren.Add(built);
                continue;
            }
            double? size = vertical ? (double?)child.Attribute("height") : (double?)child.Attribute("width");
            flowChildren.Add((child, built, size));
        }

        bool Star(XElement el, Control c)
        {
            if (el.Name.LocalName is "VerticalLayout" or "HorizontalLayout"
                or "TabLayout" || _listHosts.Contains(el.Name.LocalName)) return true;
            if (!vertical && el.Name.LocalName is "Progress" or "RichEdit") return true;
            if (!vertical && el.Name.LocalName is "Label" or "Text" && A(el, "autoadaptwidth") != "true") return true;
            // unsized <Control/> = DuiLib spacer sharing the leftover space
            if (el.Name.LocalName == "Control" &&
                A(el, "width") == null && A(el, "height") == null &&
                A(el, "bkimage") == null) return true;
            // skin includes are custom tags (<toptitle/>, <home/>, …) — stretch
            // them when what they resolve to is itself a layout panel
            bool isInclude = el.Name.LocalName == "Include" || !_knownElements.Contains(el.Name.LocalName);
            if (!isInclude) return false;
            while (c is Border b) c = b.Child ?? c;          // unwrap bg wrappers
            return c is Panel pc && pc.Children.Count > 0;
        }

        Control flow;
        {
            // fixed + star mix: Grid rows/columns (DuiLib distributes leftover
            // space among children without explicit sizes)
            var grid = new Grid();
            if (vertical)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition
                    { Width = new GridLength(1, GridUnitType.Star) });
                foreach (var defs in flowChildren)
                {
                    var s = defs.Size;
                    bool st = !s.HasValue && Star(defs.El, defs.C);
                    grid.RowDefinitions.Add(new RowDefinition(
                        s.HasValue ? new GridLength(s.Value + (vertical ? defs.C.Margin.Top + defs.C.Margin.Bottom : defs.C.Margin.Left + defs.C.Margin.Right))
                        : st ? new GridLength(1, GridUnitType.Star)
                        : GridLength.Auto));
                }
            }
            else
            {
                grid.RowDefinitions.Add(new RowDefinition
                    { Height = new GridLength(1, GridUnitType.Star) });
                foreach (var defs in flowChildren)
                {
                    var s = defs.Size;
                    bool st = !s.HasValue && Star(defs.El, defs.C);
                    grid.ColumnDefinitions.Add(new ColumnDefinition(
                        s.HasValue ? new GridLength(s.Value + (vertical ? defs.C.Margin.Top + defs.C.Margin.Bottom : defs.C.Margin.Left + defs.C.Margin.Right))
                        : st ? new GridLength(1, GridUnitType.Star)
                        : GridLength.Auto));
                }
            }
            for (int i = 0; i < flowChildren.Count; i++)
            {
                var (child, c, _) = flowChildren[i];
                c.HorizontalAlignment = HorizontalAlignment.Stretch;
                c.VerticalAlignment = VerticalAlignment.Stretch;
                // Explicit cross-axis dimensions are not the entire parent cell.
                // Stock 32px buttons in a 61px footer must stay 32px tall.
                if (vertical && double.TryParse(A(child, "width"), out double width) && width > 0)
                { c.Width = width; c.HorizontalAlignment = HorizontalAlignment.Center; }
                if (!vertical && double.TryParse(A(child, "height"), out double height) && height > 0)
                { c.Height = height; c.VerticalAlignment = VerticalAlignment.Center; }
                if (vertical) Grid.SetRow(c, i);
                else Grid.SetColumn(c, i);
                // DuiLib hidden controls do not reserve their fixed/star cell.
                // Native dialog pages are materialized once and switched later.
                // Keeping a hidden 420px selection row pushed progress below the window.
                int cell = i;
                var original = vertical ? grid.RowDefinitions[cell].Height : grid.ColumnDefinitions[cell].Width;
                void UpdateVisibility()
                {
                    var length = c.IsVisible ? original : new GridLength(0);
                    if (vertical) grid.RowDefinitions[cell].Height = length;
                    else grid.ColumnDefinitions[cell].Width = length;
                }
                c.PropertyChanged += (_, change) => { if (change.Property == Control.IsVisibleProperty) UpdateVisibility(); };
                UpdateVisibility();
                if (childPad > 0 && i > 0)
                    c.Margin = vertical
                        ? new Thickness(0, childPad.Value, 0, 0)
                        : new Thickness(childPad.Value, 0, 0, 0);
                grid.Children.Add(c);
            }
            flow = grid;
        }

        Control result = inset.HasValue || floatChildren.Count > 0
            ? StackWithCanvas(flow, floatChildren)
            : flow;
        var color = bkcolorOverride;
        bool wantsBg = color != null || ParseImage(A(e, "bkimage")) != null;
        if (inset.HasValue || wantsBg)
        {
            var border = new Border { Child = result };
            // compat: the installed 14.0.0.370_OVE paints the body #F0F0F0
            // (the shipped skin.xml says white)
            if (Named.TryGetValue("switch", out var sw) && color != null
                && flowChildren.Any(f => f.C == sw)
                && sc_colorIsWhite(color.Value))
                color = Color.FromRgb(0xF0, 0xF0, 0xF0);
            if (color != null) border.Background = new SolidColorBrush(color.Value);
            if (ParseImage(A(e, "bkimage")) is { } bk && bk.File != null)
            {
                var bmp = DuiNinePatch.LoadBitmap(bk.File, _skinRoot);
                if (bmp != null) border.Background = new ImageBrush(bmp) { Stretch = Stretch.Fill };
            }
            if (inset.HasValue) border.Padding = inset.Value;
            return border;
        }
        return result;

        static bool sc_colorIsWhite(Color c) =>
            c.R == 255 && c.G == 255 && c.B == 255 && c.A == 255;
    }

    private void ApplyBackground(XElement e, Control c)
    {
        var color = ColorAttr(e, "bkcolor");
        var bkImage = ParseImage(A(e, "bkimage"));
        if (c is Border border)
        {
            if (color != null && (bkImage?.File == null || color.Value.A > 0))
                border.Background = new SolidColorBrush(color.Value);
            if (bkImage?.File != null)
            {
                var bmp = DuiNinePatch.LoadBitmap(bkImage.File, _skinRoot);
                if (bmp != null)
                {
                    var brush = new ImageBrush(bmp) { Stretch = Stretch.Fill };
                    if (bkImage.Source is string source)
                    {
                        var values = source.Split(',').Select(double.Parse).ToArray();
                        if (values.Length == 4 && values[2] > values[0] && values[3] > values[1])
                            brush.SourceRect = new RelativeRect(values[0], values[1], values[2] - values[0], values[3] - values[1], RelativeUnit.Absolute);
                    }
                    border.Background = brush;
                }
            }
            var bs = (int?)e.Attribute("bordersize");
            var bc = ColorAttr(e, "bordercolor");
            if (bs > 0 && bc != null)
            {
                border.BorderBrush = new SolidColorBrush(bc.Value);
                border.BorderThickness = new Thickness(bs.Value);
            }
        }
    }

    private Control StackWithCanvas(Control flow, List<Control> floatChildren)
    {
        var canvas = new Canvas();
        foreach (var f in floatChildren) canvas.Children.Add(f);
        var panel = new Grid();
        panel.Children.Add(flow);
        panel.Children.Add(canvas);
        return panel;
    }

    private Control LayoutFloat(XElement e, Control c, double offset = 0,
        int childPad = 0, bool vertical = false)
    {
        var pos = PosAttr(A(e, "pos"));
        double w = 22, h = 21;
        if (pos != null)
        {
            w = pos.Value.r - pos.Value.l;
            h = pos.Value.b - pos.Value.t;
            if (w > 0) c.Width = w;
            if (h > 0) c.Height = h;
            if (vertical)
            {
                Canvas.SetLeft(c, pos.Value.l);
                Canvas.SetTop(c, pos.Value.t + offset);
            }
            else
            {
                Canvas.SetLeft(c, pos.Value.l + offset);
                Canvas.SetTop(c, pos.Value.t);
            }
        }
        else
        {
            if (vertical) Canvas.SetLeft(c, offset);
            else Canvas.SetTop(c, offset);
        }
        return c;
    }

    private Control TextBlockEl(XElement e)
    {
        // Label/Text with bkimage and no text = pure icon (sysup_shengji.png,
        // sysup_emui.png, rom_send_finish.png …)
        var bk = ParseImage(A(e, "bkimage"));
        if (bk?.File != null && TextOf(e).Length == 0)
        {
            var icon = new Image { Stretch = Stretch.Fill };
            icon.Source = DuiNinePatch.LoadBitmap(bk.File, _skinRoot);
            if (A(e, "width") is { } w) icon.Width = int.Parse(w);
            if (A(e, "height") is { } h) icon.Height = int.Parse(h);
            var (i2, _) = Insets(e);
            return WrapInInset(icon, i2);
        }

        var tb = new TextBlock
        {
            Text = TextOf(e),
            TextWrapping = A(e, "endellipsis") == "true" ? TextWrapping.NoWrap : TextWrapping.Wrap,
        };
        var fontId = A(e, "font");
        if (fontId != null && _fonts.TryGetValue(fontId, out var f))
        {
            tb.FontFamily = new FontFamily(FontFamily);
            tb.FontSize = f.Size;
            tb.FontWeight = f.Bold ? FontWeight.Bold : FontWeight.Normal;
        }
        var color = ColorAttr(e, "textcolor");
        if (color != null) tb.Foreground = new SolidColorBrush(color.Value);
        var (inset, padding) = Insets(e);
        if (padding != null) tb.Margin = padding.Value;
        switch (A(e, "align"))
        {
            case "center": tb.HorizontalAlignment = HorizontalAlignment.Center; break;
            case "right": tb.HorizontalAlignment = HorizontalAlignment.Right; break;
            default: tb.HorizontalAlignment = HorizontalAlignment.Left; break;
        }
        switch (A(e, "valign"))
        {
            case "center": tb.VerticalAlignment = VerticalAlignment.Center; break;
            case "bottom": tb.VerticalAlignment = VerticalAlignment.Bottom; break;
            default: tb.VerticalAlignment = VerticalAlignment.Top; break;
        }
        tb.TextAlignment = A(e, "align") switch { "center" => TextAlignment.Center, "right" => TextAlignment.Right, _ => TextAlignment.Left };
        if (A(e, "endellipsis") == "true") tb.TextTrimming = TextTrimming.CharacterEllipsis;
        return WrapInInset(tb, inset);
    }

    private Control ButtonEl(XElement e)
    {
        var normal = ParseImage(A(e, "normalimage"))
            ?? ParseImage(A(e, "foreimage"))
            ?? ParseImage(A(e, "bkimage"));
        var hot = ParseImage(A(e, "hotimage"));

        // DuiLib arranges all content in one overlapping rect — a 1-cell Grid
        // reproduces that (Canvas would measure 0x0 and collapse the button).
        var grid = new Grid();

        var color = ColorAttr(e, "bkcolor");
        if (color != null && color.Value.A > 0)
            grid.Children.Add(new Border { Background = new SolidColorBrush(color.Value) });
        if (normal != null)
        {
            if (normal.Corner != null)
            {
                // 9-patch button skin (common_btn_*, rom_tab_*) — corner-respecting
                var np = new DuiNinePatch(normal.File, normal.Source, normal.Corner, _skinRoot);
                grid.Children.Add(np);
            }
            else
            {
                var img = new Image { Stretch = Stretch.Fill, Tag = "img" };
                if (normal.File != null) img.Source = DuiNinePatch.LoadImage(normal.File, _skinRoot, normal.Source);
                if (normal.Dest is { } dest)
                {
                    img.Width = dest.Width; img.Height = dest.Height;
                    img.HorizontalAlignment = HorizontalAlignment.Left;
                    img.VerticalAlignment = VerticalAlignment.Top;
                    img.Margin = new Thickness(dest.X, dest.Y, 0, 0);
                }
                grid.Children.Add(img);
            }
        }
        // hot-state 9-patch overlays the normal one (toggled on hover)
        Control? hotNinePatch = null;
        if (hot?.File != null && hot.Corner != null)
        {
            hotNinePatch = new DuiNinePatch(hot.File, hot.Source, hot.Corner, _skinRoot)
            {
                IsVisible = false,
                Tag = "hot9",
            };
            grid.Children.Add(hotNinePatch);
        }

        var disabled = ParseImage(A(e, "disabledimage"));
        Control? disabledNinePatch = null;
        if (disabled?.File != null && disabled.Corner != null)
        {
            disabledNinePatch = new DuiNinePatch(disabled.File, disabled.Source, disabled.Corner, _skinRoot)
                { IsVisible = false, Tag = "disabled9" };
            grid.Children.Add(disabledNinePatch);
        }
        var tb = new TextBlock
        {
            Text = TextOf(e),
            TextWrapping = TextWrapping.Wrap,
        };
        var fontId = A(e, "font");
        if (fontId != null && _fonts.TryGetValue(fontId, out var f))
        {
            tb.FontFamily = new FontFamily(FontFamily);
            tb.FontSize = f.Size;
            tb.FontWeight = f.Bold ? FontWeight.Bold : FontWeight.Normal;
        }
        var textColor = ColorAttr(e, "textcolor");
        if (textColor != null) tb.Foreground = new SolidColorBrush(textColor.Value);
        var (_, padding) = Insets(e);
        if (padding != null)
        {
            tb.Margin = padding.Value;
            // DuiLib lets text overflow its padded rect (short tab buttons
            // with textpadding bottom for the selection dot) — never clip
            tb.MinHeight = Math.Max(tb.FontSize * 1.45, 20);
        }
        tb.HorizontalAlignment = A(e, "align") switch
        {
            "left" => HorizontalAlignment.Left,
            "right" => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center,
        };
        tb.VerticalAlignment = A(e, "valign") switch
        {
            "top" => VerticalAlignment.Top,
            "bottom" => VerticalAlignment.Bottom,
            _ => VerticalAlignment.Center,
        };
        if (A(e, "endellipsis") == "true") tb.TextTrimming = TextTrimming.CharacterEllipsis;
        grid.Children.Add(tb);

        // Option selected dot (selectedimage dest, e.g. 8x8 under Home)
        var sel = ParseImage(A(e, "selectedimage"));
        if (sel?.File != null && (sel.Dest != null || A(e, "group") == "closebtn"))
        {
            var dot = new Image
            {
                Source = DuiNinePatch.LoadImage(sel.File, _skinRoot, sel.Source),
                Stretch = Stretch.Fill,
                Width = sel.Dest?.Width ?? 16,
                Height = sel.Dest?.Height ?? 16,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new(sel.Dest?.X ?? 0, sel.Dest?.Y ?? 0, 0, 0),
                IsVisible = A(e, "selected") == "true",
                Tag = "dot",
            };
            grid.Children.Add(dot);
        }

        var hotText = ColorAttr(e, "hottextcolor");
        var btn = new Button
        {
            Content = grid,
            Background = Brushes.Transparent,
            BorderThickness = new(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Padding = new(0),
        };
        btn.Classes.Add("duiSkin");
        btn.PropertyChanged += (_, change) =>
        {
            if (change.Property != Control.IsEnabledProperty) return;
            if (disabledNinePatch != null) disabledNinePatch.IsVisible = !btn.IsEnabled;
            if (hotNinePatch != null) hotNinePatch.IsVisible = btn.IsEnabled && btn.IsPointerOver;
            var image = grid.Children.OfType<Image>().FirstOrDefault(i => i.Tag as string == "img");
            var spec = btn.IsEnabled ? normal : disabled ?? normal;
            if (image != null && spec != null) image.Source = DuiNinePatch.LoadImage(spec.File, _skinRoot, spec.Source);
            tb.Foreground = new SolidColorBrush((!btn.IsEnabled ? ColorAttr(e, "disabledtextcolor") : textColor) ?? Color.Parse("#808080"));
        };
        btn.Click += (_, _) => Clicked?.Invoke(A(e, "name") ?? "", btn);
        btn.PropertyChanged += (_, args) =>
        {
            if (args.Property.Name != "IsPointerOver" || !btn.IsEnabled) return;
            var over = args.NewValue is true;
            if (hotNinePatch != null)
            {
                hotNinePatch.IsVisible = over;
            }
            var img = grid.Children.OfType<Image>().FirstOrDefault(i => i.Tag is not "dot");
            if (img != null)
            {
                var spec = over ? (hot ?? normal) : normal;
                if (spec?.File != null && spec.Corner == null)
                    img.Source = DuiNinePatch.LoadImage(spec.File, _skinRoot, spec.Source);
            }
            if (tb != null)
            {
                if (over && hotText != null)
                    tb.Foreground = new SolidColorBrush(hotText.Value);
                else if (textColor != null)
                {
                    bool selected = grid.Children.OfType<Image>().Any(i => i.Tag as string == "dot" && i.IsVisible);
                    tb.Foreground = new SolidColorBrush(selected ? ColorAttr(e, "selectedtextcolor") ?? textColor.Value : textColor.Value);
                }
            }
        };
        return btn;
    }

    private Control ProgressEl(XElement e)
    {
        var p = new DuiProgress(_skinRoot,
            fileOf(A(e, "bkimage")), srcOf(A(e, "bkimage")), cornerOf(A(e, "bkimage")),
            fileOf(A(e, "foreimage")), srcOf(A(e, "foreimage")), cornerOf(A(e, "foreimage")));
        if (A(e, "height") != null) p.Height = int.Parse(A(e, "height")!);
        return p;
    }

    private static string? fileOf(string? imgAttr)
    {
        var spec = ParseImage(imgAttr);
        return spec?.File;
    }
    private static string? srcOf(string? imgAttr) => ParseImage(imgAttr)?.Source;
    private static string? cornerOf(string? imgAttr) => ParseImage(imgAttr)?.Corner;

    private Control ContainerEl(XElement e)
    {
        var inner = e.Elements().Any() ? Build(new XElement("VerticalLayout", e.Elements()))
            : new Decorator();
        var border = new Border { Child = inner };
        ApplyBackground(e, border);
        return border;
    }

    private Control TabEl(XElement e)
    {
        // TabLayout ("switch"): render the first page (home); MainWindow swaps
        // the panel content for My Device / other pages.
        var panel = new Panel();
        var first = e.Elements().FirstOrDefault();
        if (first != null) panel.Children.Add(Build(first));
        var name = A(e, "name");
        if (name != null) { Named[name] = panel; NamedXml[name] = e; }
        RegisterChildrenNames(e);
        return panel;
    }

    private void RegisterChildrenNames(XElement e)
    {
        foreach (var d in e.DescendantsAndSelf())
        {
            var name = A(d, "name");
            if (name != null) NamedXml[name] = d;
        }
    }

    private Control ControlEl(XElement e)
    {
        var border = new Border();
        var color = ColorAttr(e, "bkcolor");
        if (color != null && color.Value.A > 0)
            border.Background = new SolidColorBrush(color.Value);
        var bkImage = ParseImage(A(e, "bkimage"));
        if (bkImage?.File != null)
        {
            var img = ImageControl(bkImage);
            border.Child = img;
        }
        var bs = (int?)e.Attribute("bordersize");
        var bc = ColorAttr(e, "bordercolor");
        if (bs > 0 && bc != null)
        {
            border.BorderBrush = new SolidColorBrush(bc.Value);
            border.BorderThickness = new Thickness(bs.Value);
        }
        return border;
    }

    private Control WrapInInset(Control c, Thickness? inset)
    {
        if (!inset.HasValue) return c;
        return new Border { Padding = inset.Value, Child = c };
    }

    private void Register(XElement e, Control c)
    {
        var name = A(e, "name");
        if (name != null && name.Length > 0)
        {
            Named[name] = c;
            NamedXml[name] = e;
        }
        foreach (var d in e.Descendants())
        {
            var n2 = A(d, "name");
            if (n2 != null && n2.Length > 0 && !Named.ContainsKey(n2))
            {
                // Build() registers descendants for composite elements; here
                // we only catch the ones created outside Build.
                NamedXml[n2] = d;
            }
        }
    }

    /// <summary>Raised for every button/option click with its skin name.</summary>
    public event Action<string, Control>? Clicked;

    public string SkinRoot => _skinRoot;

    /// <summary>Build an arbitrary named element on demand (used by views to
    /// materialise TabLayout children lazily).</summary>
    public Control BuildElement(XElement e) => Build(e);

    public XElement? NamedElement(string name) =>
        NamedXml.TryGetValue(name, out var e) ? e : null;

    /// <summary>Replace a named host's content (list slots etc.). A Grid
    /// host's leftover row/column definitions go too — the new content must
    /// not land in a stale fixed-size row.</summary>
    public static void Fill(Control host, Control content)
    {
        switch (host)
        {
            case Grid g:
                g.Children.Clear();
                g.RowDefinitions.Clear();
                g.ColumnDefinitions.Clear();
                g.Children.Add(content);
                break;
            case Panel p: p.Children.Clear(); p.Children.Add(content); break;
            case Border b: b.Child = content; break;
            case Decorator d: d.Child = content; break;
            case ContentControl cc: cc.Content = content; break;
        }
    }

    // -- extended elements (audit 0.6.9: Edit/RichEdit/CheckBox/ gifs/lists) --

    /// <summary>DuiLib Edit / RichEdit → TextBox. The TextBox itself is the
    /// named control (views read/filter through it); styling goes directly on
    /// it — a wrapper border would hide the functional control.</summary>
    private Control EditEl(XElement e)
    {
        bool readOnly = A(e, "readonly") == "true";
        bool multiline = A(e, "multiline") == "true" ||
                         (e.Name.LocalName == "RichEdit" && readOnly);
        var tb = new TextBox
        {
            Text = TextOf(e),
            IsReadOnly = readOnly,
            AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalContentAlignment = multiline
                ? VerticalAlignment.Top : VerticalAlignment.Center,
        };
        if (A(e, "password") == "true") tb.PasswordChar = '●';
        StyleText(tb, e);
        if (A(e, "height") is { } h) tb.MinHeight = int.Parse(h);
        var (inset, padding) = Insets(e);
        if ((inset ?? padding) is { } pad) tb.Padding = pad;
        if (ParseImage(A(e, "bkimage"))?.Corner is { } corner)
        {
            var c = corner.Split(',').Select(int.Parse).ToArray();
            if (c.Length == 4) tb.CornerRadius = new CornerRadius(c[0], c[1], c[2], c[3]);
        }
        tb.Background = new SolidColorBrush(
            ColorAttr(e, "bkcolor") ?? Colors.White);
        if (readOnly) { tb.BorderThickness = new Thickness(0); tb.HorizontalAlignment = HorizontalAlignment.Stretch; }
        Register(e, tb);
        return tb;
    }

    private void StyleText(Control c, XElement e, string? foreground = null)
    {
        var fontId = A(e, "font");
        if (fontId != null && _fonts.TryGetValue(fontId, out var f))
        {
            var family = new FontFamily(FontFamily);
            var size = f.Size;
            var weight = f.Bold ? FontWeight.Bold : FontWeight.Normal;
            switch (c)
            {
                case TextBox tbx:
                    tbx.FontFamily = family; tbx.FontSize = size; tbx.FontWeight = weight;
                    break;
                case TextBlock tbl:
                    tbl.FontFamily = family; tbl.FontSize = size; tbl.FontWeight = weight;
                    break;
            }
        }
        var color = foreground != null ? ColorAttrString(foreground) : ColorAttr(e, "textcolor");
        if (color != null)
        {
            var brush = new SolidColorBrush(color.Value);
            switch (c)
            {
                case TextBox tbx: tbx.Foreground = brush; break;
                case TextBlock tbl: tbl.Foreground = brush; break;
            }
        }
    }

    private static Color? ColorAttrString(string v) => ColorAttr(
        new XElement("x", new XAttribute("textcolor", v)), "textcolor");

    private Control CheckBoxEl(XElement e)
    {
        var label = new TextBlock { Text = TextOf(e), TextWrapping = TextWrapping.Wrap };
        StyleText(label, e);
        var cb = new CheckBox
        {
            Content = label,
            IsChecked = A(e, "selected") == "true",
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        var normal = ParseImage(A(e, "normalimage"));
        var selected = ParseImage(A(e, "selectedimage"));
        var disabled = ParseImage(A(e, "disabledimage"));
        if (normal?.File != null && selected?.File != null)
        {
            cb.Template = new FuncControlTemplate<CheckBox>((control, _) =>
            {
                var bitmap = DuiNinePatch.LoadBitmap(normal.File, _skinRoot);
                var image = new Image { Width = normal.Dest?.Width ?? bitmap?.PixelSize.Width ?? 16,
                    Height = normal.Dest?.Height ?? bitmap?.PixelSize.Height ?? 16,
                    Stretch = Stretch.Fill, VerticalAlignment = normal.Dest != null ? VerticalAlignment.Top : VerticalAlignment.Center,
                    Margin = new(normal.Dest?.X ?? 0, normal.Dest?.Y ?? 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
                var caption = new TextBlock { Text = TextOf(e), TextWrapping = TextWrapping.NoWrap };
                StyleText(caption, e);
                caption.IsVisible = !string.IsNullOrWhiteSpace(caption.Text);
                caption.HorizontalAlignment = HorizontalAlignment.Left; caption.VerticalAlignment = VerticalAlignment.Center;
                if (A(e, "textpadding") is string textPadding)
                {
                    var values = textPadding.Split(',').Select(double.Parse).ToArray();
                    if (values.Length == 4) { caption.Margin = new(values[0], values[1], values[2], values[3]); caption.VerticalAlignment = VerticalAlignment.Top; }
                }
                else caption.Margin = new(image.Width + 6, 0, 0, 0);
                void Update()
                {
                    string file = !control.IsEnabled && disabled?.File != null ? disabled.File : control.IsChecked == true ? selected.File : normal.File;
                    image.Source = DuiNinePatch.LoadBitmap(file, _skinRoot);
                }
                control.IsCheckedChanged += (_, _) => Update();
                control.PropertyChanged += (_, change) => { if (change.Property == Control.IsEnabledProperty) Update(); };
                Update(); return new Grid { Children = { image, caption } };
            });
            cb.MinHeight = 0; cb.MinWidth = 0; cb.Padding = new(0);
        }
        Register(e, cb);
        return cb;
    }

    /// <summary>Original animated GIFs decoded into frames and driven by a UI timer.</summary>
    private Control GifEl(XElement e)
    {
        string? gif = A(e, "gifImage");
        Image img = gif != null && File.Exists(Path.Combine(_skinRoot, gif))
            ? new DuiAnimatedImage(Path.Combine(_skinRoot, gif)) : new Image();
        if (A(e, "width") is { } w) img.Width = int.Parse(w);
        if (A(e, "height") is { } h) img.Height = int.Parse(h);
        var (inset, _) = Insets(e);
        Control result = inset.HasValue ? WrapInInset(img, inset) : img;
        if ((A(e, "mouse") ?? "true") != "false")
        {
            var btn = new Button
            {
                Content = result,
                Background = Brushes.Transparent,
                Padding = new(0),
            };
            btn.Click += (_, _) => Clicked?.Invoke(A(e, "name") ?? "", btn);
            Register(e, btn);
            return btn;
        }
        Register(e, result);
        return result;
    }

    private Control SliderEl(XElement e)
    {
        var s = new Slider();
        if (A(e, "min") is { } mn) s.Minimum = int.Parse(mn);
        if (A(e, "max") is { } mx) s.Maximum = int.Parse(mx);
        if (A(e, "value") is { } v) s.Value = int.Parse(v);
        if (A(e, "height") is { } h) s.Height = int.Parse(h);
        Register(e, s);
        return s;
    }

    private Control ComboEl(XElement e)
    {
        var cb = new ComboBox();
        if (A(e, "height") is { } h) cb.MinHeight = int.Parse(h);
        if (A(e, "width") is { } w) cb.MinWidth = int.Parse(w);
        Register(e, cb);
        return cb;
    }

    /// <summary>The skin's list controls render as host borders; the views
    /// fill them with functional content via Fill(). Item colour attributes
    /// are kept on the border's Tag for view styling.</summary>
    private Control ListHostEl(XElement e)
    {
        var border = new Border();
        ApplyBackground(e, border);
        border.Tag = (Hot: ColorAttr(e, "itemhotbkcolor"),
            Selected: ColorAttr(e, "itemselectedbkcolor"));
        Register(e, border);
        return border;
    }
}
