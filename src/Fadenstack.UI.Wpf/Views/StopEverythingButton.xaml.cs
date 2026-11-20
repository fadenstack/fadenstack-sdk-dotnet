using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Fadenstack.UI.Settings;

namespace Fadenstack.UI.Wpf.Views;

/// <summary>
/// "Stop everything" for a <see cref="StopEverythingViewModel"/> (set it as the DataContext): an icon button named "Stop everything" with a
/// tooltip, and the line that says what the stop did. The code here is only what a view does: it picks the colours and gives the control the
/// texts' language and direction; the stop and its result are the view model's.
/// </summary>
public partial class StopEverythingButton : UserControl
{
    public static readonly System.Windows.DependencyProperty ThemeProperty = System.Windows.DependencyProperty.Register(
        nameof(Theme), typeof(ChatTheme), typeof(StopEverythingButton),
        new System.Windows.PropertyMetadata(ChatTheme.System, (d, _) => SkillViewSupport.ApplyTheme((StopEverythingButton)d, ((StopEverythingButton)d).Theme)));

    public StopEverythingButton()
    {
        InitializeComponent();
        SkillViewSupport.ApplyTheme(this, Theme);
        var texts = new SkillTextsFollower(strings => SkillViewSupport.ApplyStrings(this, strings));
        DataContextChanged += (_, e) => texts.Follow(e.NewValue);
        ResultLine.IsVisibleChanged += (_, _) => KeepLineInside();
        SizeChanged += (_, _) => KeepLineInside();
    }

    public ChatTheme Theme
    {
        get => (ChatTheme)GetValue(ThemeProperty);
        set => SetValue(ThemeProperty, value);
    }

    /// <summary>
    /// Narrows the result line so it stays 8 in from the panel's start edge: the nearest <see cref="ChatView"/>, or else what the window
    /// shows. The line hangs from the button's end edge, so the room it has is the distance from there to the panel's start edge, the same
    /// in both directions (the button and the panel share theirs). Layout only, as the chat places its menus; TypeScript: keepMenuInside.
    /// </summary>
    private void KeepLineInside()
    {
        const double widest = 342; // the label's 320, the padding and the border
        if (!ResultLine.IsVisible || PresentationSource.FromVisual(this) is not { RootVisual: FrameworkElement root })
        {
            return;
        }
        FrameworkElement panel = root;
        for (DependencyObject? at = this; at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (at is ChatView chat)
            {
                panel = chat;
                break;
            }
        }
        var end = StopButton.TransformToAncestor(panel).TransformBounds(new Rect(StopButton.RenderSize)).Right;
        ResultLine.MaxWidth = Math.Max(0, Math.Min(widest, end - 8));
    }
}
