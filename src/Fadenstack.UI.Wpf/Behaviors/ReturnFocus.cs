using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace Fadenstack.UI.Wpf.Behaviors;

/// <summary>
/// Puts the keyboard focus on another element after a button's click, for a button that hides itself with it: a refusal's Close
/// button gives the focus back to the Copy button that made the refusal, so the focus is not lost. View mechanics only.
/// The Avalonia skin has the same (<c>Fadenstack.UI.Avalonia.Behaviors.ReturnFocus</c>).
/// </summary>
internal static class ReturnFocus
{
    public static readonly DependencyProperty ToProperty = DependencyProperty.RegisterAttached(
        "To", typeof(UIElement), typeof(ReturnFocus), new PropertyMetadata(null, OnChanged));

    public static UIElement? GetTo(DependencyObject element) => (UIElement?)element.GetValue(ToProperty);

    public static void SetTo(DependencyObject element, UIElement? value) => element.SetValue(ToProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ButtonBase button)
        {
            return;
        }
        button.Click -= Clicked;
        if (e.NewValue is UIElement)
        {
            button.Click += Clicked;
        }
    }

    private static void Clicked(object sender, RoutedEventArgs e)
    {
        if (sender is not ButtonBase button || GetTo(button) is not { } target)
        {
            return;
        }
        // After the command has run and the button has gone.
        button.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => target.Focus());
    }
}
