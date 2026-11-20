using Avalonia;
using Avalonia.Controls;

namespace Fadenstack.UI.Avalonia.Views;

/// <summary>
/// The header's title and the host's badge after it: the first child (the title) gives way when the row is too narrow (it trims, with an
/// ellipsis), the others keep their size and sit right after it. A horizontal StackPanel would push the badge out of the header.
/// </summary>
public sealed class TitleRow : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var shown = Children.Where(c => c.IsVisible).ToList();
        if (shown.Count == 0)
        {
            return default;
        }
        var width = 0.0;
        var height = 0.0;
        foreach (var child in shown.Skip(1))
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            width += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }
        var room = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : Math.Max(0, availableSize.Width - width);
        shown[0].Measure(new Size(room, availableSize.Height));
        return new Size(width + shown[0].DesiredSize.Width, Math.Max(height, shown[0].DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0.0;
        foreach (var child in Children.Where(c => c.IsVisible))
        {
            child.Arrange(new Rect(x, 0, child.DesiredSize.Width, finalSize.Height));
            x += child.DesiredSize.Width;
        }
        return finalSize;
    }
}
