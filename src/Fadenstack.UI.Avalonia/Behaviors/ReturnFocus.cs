using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Fadenstack.UI.Avalonia.Behaviors;

/// <summary>
/// Puts the keyboard focus on another control after a button's click, for a button that hides itself with it: a refusal's Close
/// button gives the focus back to the Copy button that made the refusal, so the focus is not lost. View mechanics only.
/// The WPF skin has the same (<c>Fadenstack.UI.Wpf.Behaviors.ReturnFocus</c>).
/// </summary>
internal static class ReturnFocus
{
    public static readonly AttachedProperty<IInputElement?> ToProperty =
        AvaloniaProperty.RegisterAttached<Button, IInputElement?>("To", typeof(ReturnFocus));

    static ReturnFocus() => ToProperty.Changed.AddClassHandler<Button>(OnChanged);

    public static IInputElement? GetTo(Button element) => element.GetValue(ToProperty);

    public static void SetTo(Button element, IInputElement? value) => element.SetValue(ToProperty, value);

    private static void OnChanged(Button button, AvaloniaPropertyChangedEventArgs e)
    {
        button.Click -= Clicked;
        if (e.NewValue is IInputElement)
        {
            button.Click += Clicked;
        }
    }

    private static void Clicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || GetTo(button) is not { } target)
        {
            return;
        }
        // After the command has run and the button has gone.
        Dispatcher.UIThread.Post(() => target.Focus(NavigationMethod.Tab), DispatcherPriority.Input);
    }
}
