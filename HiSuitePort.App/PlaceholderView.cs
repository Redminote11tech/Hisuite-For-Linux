using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HiSuitePort.App;

/// <summary>Generic "not implemented yet" page.</summary>
public sealed class PlaceholderView : UserControl
{
    public PlaceholderView(string title, string message)
    {
        Content = new StackPanel
        {
            Spacing = 12,
            Margin = new(24, 16),
            Children =
            {
                new TextBlock { Text = title, Classes = { "h1" } },
                new Border
                {
                    Classes = { "card" },
                    Child = new TextBlock
                    {
                        Text = message,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = Brushes.DimGray,
                    }
                },
            }
        };
    }
}
