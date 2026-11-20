using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using Fadenstack.UI.Wpf.Behaviors;

namespace Fadenstack.UI.Wpf.Views;

/// <summary>What the three skill views share: the palette of the theme, the texts' language and direction, and the first focus.</summary>
internal static class SkillViewSupport
{
    /// <summary>The palette a view set for itself, so the next theme replaces that one and no other.</summary>
    private static readonly DependencyProperty OwnPaletteProperty = DependencyProperty.RegisterAttached(
        "OwnPalette", typeof(ResourceDictionary), typeof(SkillViewSupport));

    /// <summary>
    /// Puts the theme's colours in place of the view's own palette (at first the one its XAML merges first). By reference, not by place:
    /// a <see cref="ChatView"/> that hosts the view in a slot puts its own colours first (ShareTheme), and replacing the first dictionary
    /// then dropped the chat's colours and left the old palette in force, since a later dictionary wins.
    /// </summary>
    public static void ApplyTheme(UserControl view, ChatTheme theme)
    {
        var colors = new ResourceDictionary { Source = ChatView.PaletteUri(theme) };
        var merged = view.Resources.MergedDictionaries;
        var at = view.GetValue(OwnPaletteProperty) is ResourceDictionary own ? merged.IndexOf(own) : merged.Count > 0 ? 0 : -1;
        if (at >= 0)
        {
            merged[at] = colors;
        }
        else
        {
            merged.Insert(0, colors);
        }
        view.SetValue(OwnPaletteProperty, colors);
    }

    /// <summary>The texts for everything in the view (<see cref="ChatText"/>), with their language and direction.</summary>
    public static void ApplyStrings(UserControl view, UiStrings? strings)
    {
        ChatText.SetStrings(view, strings);
        if (strings is null)
        {
            view.ClearValue(FrameworkElement.LanguageProperty);
            view.ClearValue(FrameworkElement.FlowDirectionProperty);
        }
        else
        {
            view.Language = XmlLanguage.GetLanguage(strings.Language);
            view.FlowDirection = strings.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        }
    }

    /// <summary>When the view is first shown, the focus goes to its first field (or button).</summary>
    public static void FocusFirstWhenLoaded(UserControl view)
    {
        view.Loaded += (_, _) => view.Dispatcher.BeginInvoke(new Action(() => WizardFocus.FocusFirst(view)), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Calls <paramref name="shown"/> when the view is loaded while visible, and each time it becomes visible again: a control that
    /// reads something that changes meanwhile (the "Your data" control's record of tool calls) asks its view model to read it again.
    /// View-only glue, so the code-behind gets no member of its own. TS: <c>whenShown</c> (ui-web).
    /// </summary>
    public static void WhenShown(FrameworkElement view, Action shown)
    {
        view.Loaded += (_, _) =>
        {
            if (view.IsVisible)
            {
                shown();
            }
        };
        view.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true && view.IsLoaded)
            {
                shown();
            }
        };
    }
}
