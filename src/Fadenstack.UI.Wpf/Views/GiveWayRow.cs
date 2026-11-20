using System.Windows;
using System.Windows.Controls;

namespace Fadenstack.UI.Wpf.Views;

/// <summary>
/// A row of controls that keep their size, except for the ones marked with an <see cref="OrderProperty"/>, which give way when the row
/// is too narrow: the lowest order first (its label trims, with an ellipsis, down to what the control needs for its icons), then the
/// next. Nothing is pushed out of the row or cut. Children with <see cref="AtEndProperty"/> sit at the row's end, the others at its
/// start, each group in order; collapsed children take no place. The chat's header (the title gives way) and the composer's bottom
/// row (the tool mode's label, then the thinking pill's) use it; a DockPanel hands its last children what is left, which is none.
/// </summary>
public class GiveWayRow : Panel
{
    /// <summary>0 (default): keeps its size. Above 0: gives way when the row is too narrow, the lowest number first.</summary>
    public static readonly DependencyProperty OrderProperty = DependencyProperty.RegisterAttached(
        "Order", typeof(int), typeof(GiveWayRow), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    /// <summary>Whether the child sits at the row's end (the right, or the left right to left) rather than at its start.</summary>
    public static readonly DependencyProperty AtEndProperty = DependencyProperty.RegisterAttached(
        "AtEnd", typeof(bool), typeof(GiveWayRow), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    private double[] _widths = Array.Empty<double>();

    public static int GetOrder(DependencyObject element) => (int)element.GetValue(OrderProperty);

    public static void SetOrder(DependencyObject element, int value) => element.SetValue(OrderProperty, value);

    public static bool GetAtEnd(DependencyObject element) => (bool)element.GetValue(AtEndProperty);

    public static void SetAtEnd(DependencyObject element, bool value) => element.SetValue(AtEndProperty, value);

    private List<UIElement> Shown() => InternalChildren.Cast<UIElement>().Where(c => c.Visibility != Visibility.Collapsed).ToList();

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        }
        var shown = Shown();
        _widths = shown.Select(c => c.DesiredSize.Width).ToArray();
        var deficit = double.IsInfinity(availableSize.Width) ? 0 : _widths.Sum() - availableSize.Width;
        foreach (var i in Enumerable.Range(0, shown.Count).Where(i => GetOrder(shown[i]) > 0).OrderBy(i => GetOrder(shown[i])))
        {
            if (deficit <= 0.01)
            {
                break;
            }
            // What the child needs at the least (its icons and padding), then as much of the deficit as it can give. A trimmed label may come out
            // narrower than the width it was given, so the width to give is searched for: the widest whose result still fits.
            var natural = _widths[i];
            shown[i].Measure(new Size(0, availableSize.Height));
            var least = shown[i].DesiredSize.Width;
            var allowed = Math.Max(least, natural - deficit);
            double low = 0, high = natural;
            while (high - low > 0.5)
            {
                var middle = (low + high) / 2;
                shown[i].Measure(new Size(middle, availableSize.Height));
                if (shown[i].DesiredSize.Width <= allowed + 0.01)
                {
                    low = middle;
                }
                else
                {
                    high = middle;
                }
            }
            shown[i].Measure(new Size(low, availableSize.Height));
            deficit -= natural - shown[i].DesiredSize.Width;
            _widths[i] = shown[i].DesiredSize.Width;
        }
        var height = shown.Count == 0 ? 0 : shown.Max(c => c.DesiredSize.Height);
        return new Size(_widths.Sum(), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var shown = Shown();
        if (_widths.Length != shown.Count)
        {
            return finalSize;
        }
        var atEnd = Enumerable.Range(0, shown.Count).Where(i => GetAtEnd(shown[i])).ToList();
        var start = 0.0;
        var end = Math.Max(0, finalSize.Width - atEnd.Sum(i => _widths[i]));
        for (var i = 0; i < shown.Count; i++)
        {
            var x = GetAtEnd(shown[i]) ? end : start;
            shown[i].Arrange(new Rect(x, 0, _widths[i], finalSize.Height));
            if (GetAtEnd(shown[i]))
            {
                end += _widths[i];
            }
            else
            {
                start += _widths[i];
            }
        }
        return finalSize;
    }
}
