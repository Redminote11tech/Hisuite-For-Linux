using Avalonia.Controls;
using Avalonia.Input;
using System.Xml.Linq;
using HiSuitePort.App.DuiLib;

namespace HiSuitePort.App;

/// <summary>A stock XML dialog, with its original header, close button and dimensions.</summary>
public class StockDialog : Window
{
    protected readonly DuiRenderer Renderer = new(SkinPages.Root);
    protected StockDialog(string xml, double width, double height, Action<XElement>? configure = null)
    {
        Width = width; Height = height; CanResize = false;
        SystemDecorations = SystemDecorations.None;
        Background = Avalonia.Media.Brushes.White;
        Content = Renderer.LoadDocument(xml, configure);
        Renderer.Clicked += (name, _) => { if (name is "closebtn" or "cancel") Close(); };
        PointerPressed += (_, e) =>
        {
            if (e.GetPosition(this).Y < 38 && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
                && e.Source is not Button) BeginMoveDrag(e);
        };
    }
    protected static void SetText(XElement root, string name, string text)
    {
        foreach (var e in root.Descendants().Where(e => (string?)e.Attribute("name") == name))
        { e.Attribute("textid")?.Remove(); e.SetAttributeValue("text", text); }
    }
}
