using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Fadenstack.Agents;
using Fadenstack.Tools;
using Fadenstack.UI.Parts;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Wpf.Tests;

/// <summary>
/// One item per tool call (sdk 0.3.7, the owner's pick of 27 Dec 2026): in the WPF skin an answered card collapses, and its tool line says
/// the answer and, opened, the reason given for declining.
/// </summary>
public class ApprovalFoldTests
{
    private const BindingFlags Inside = BindingFlags.NonPublic | BindingFlags.Instance;

    private static ResourceDictionary Load()
    {
        if (Application.Current is null)
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }
        var all = new ResourceDictionary();
        all.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Fadenstack.UI.Wpf;component/Themes/Colors.Light.xaml") });
        all.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Fadenstack.UI.Wpf;component/Themes/Chat.xaml") });
        return all;
    }

    private static IEnumerable<DependencyObject> Visual(DependencyObject root) =>
        new[] { root }.Concat(Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root)).Select(i => VisualTreeHelper.GetChild(root, i)).SelectMany(Visual));

    private static bool Shown(DependencyObject element)
    {
        for (var e = element; e is not null; e = VisualTreeHelper.GetParent(e))
        {
            if (e is UIElement { Visibility: not Visibility.Visible })
            {
                return false;
            }
        }
        return true;
    }

    private static void Layout(FrameworkElement root) => root.UpdateLayout();

    public static TheoryData<string, double> EachLanguageAndWidth()
    {
        var data = new TheoryData<string, double>();
        foreach (var language in new[] { "en", "de", "fr", "es", "zh-Hans" })
        {
            foreach (var width in new[] { 320d, 380d, 480d })
            {
                data.Add(language, width);
            }
        }
        return data;
    }

    /// <summary>The text is drawn whole: it got the room it asked for (WPF's desired size includes the margin, its render size does not).</summary>
    private static void Whole(FrameworkElement text, string what) =>
        Assert.True(text.RenderSize.Width + 0.5 >= text.DesiredSize.Width - text.Margin.Left - text.Margin.Right
                    && text.RenderSize.Height + 0.5 >= text.DesiredSize.Height - text.Margin.Top - text.Margin.Bottom,
            $"{what} is cut: {text.RenderSize} < {text.DesiredSize} less its margin {text.Margin}");

    private static Window Show(FrameworkElement content, double width)
    {
        var window = new Window
        {
            Content = content, SizeToContent = SizeToContent.Manual, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, ShowActivated = false, Left = -20000, Top = -20000, Width = width + 20, Height = 900,
        };
        window.Show();
        return window;
    }

    internal sealed class Closing(Window window) : IDisposable
    {
        public void Dispose() => window.Close();
    }

    /// <summary>A turn with the call's line and its card above it, as the chat builds it (the members are the view model's own).</summary>
    internal static (TurnViewModel Turn, ApprovalPart Card, ToolCallPart Tool) Turn(string language = "en", string source = "host",
        string? server = null, ToolClass toolClass = ToolClass.Write)
    {
        var strings = UiStrings.For(CultureInfo.GetCultureInfo(language));
        var turn = (TurnViewModel)typeof(TurnViewModel).GetConstructors(Inside).Single()
            .Invoke(new object?[] { null, "Comment page 2.", DateTimeOffset.UtcNow, 200, TurnState.Running, false });
        typeof(TurnViewModel).GetMethod("Retext", Inside)!.Invoke(turn, new object[] { strings });
        typeof(TurnViewModel).GetMethod("ToolStarted", Inside)!.Invoke(turn,
            new object[] { new ToolCallStarted("call-1", "add_comment", toolClass, source, new Dictionary<string, object?> { ["page"] = 2 }) });
        var broker = new ApprovalBroker();
        PendingApproval? pending = null;
        broker.Requested += p => pending = p;
        _ = broker.RequestAsync(new ApprovalRequest { CallId = "call-1", ToolName = "add_comment", ToolClass = toolClass, Source = source, Server = server },
            CancellationToken.None);
        var card = (ApprovalPart)typeof(ApprovalPart).GetConstructor(Inside, null, new[] { typeof(PendingApproval), typeof(int), typeof(UiStrings) }, null)!
            .Invoke(new object[] { pending!, 200, strings });
        typeof(TurnViewModel).GetMethod("AddApprovalPart", Inside)!.Invoke(turn, new object[] { card });
        return (turn, card, turn.Parts.OfType<ToolCallPart>().Single());
    }

    [Fact]
    public void A_denied_card_collapses_and_its_line_says_denied_and_opened_shows_the_reason() => Sta.Run(() =>
    {
        var (turn, card, tool) = Turn();
        var resources = Load();
        var list = new ItemsControl { ItemsSource = (IEnumerable)turn.Parts, Width = 480 };
        list.Resources.MergedDictionaries.Add(resources);
        using var close = new Closing(Show(list, 480));
        Layout(list);

        var frame = Visual(list).OfType<Border>().Single(b => b.Name == "Card" && ReferenceEquals(b.DataContext, card));
        Assert.True(Shown(frame)); // still a question: the full card
        var decision = Visual(list).OfType<TextBlock>().Single(t => t.Name == "Decision" && ReferenceEquals(t.DataContext, tool));
        Assert.False(Shown(decision));

        card.DenyReason = "Wrong page.";
        card.DenyCommand.Execute(null);
        Layout(list);

        Assert.True(card.IsFolded);
        Assert.False(Shown(frame));
        Assert.Equal(0, ((UIElement)VisualTreeHelper.GetParent(frame)).DesiredSize.Height); // its margins go with it: no gap
        Assert.True(Shown(decision));
        Assert.Equal("Denied", decision.Text);
        Assert.Equal(((SolidColorBrush)resources["Fadenstack.Danger"]).Color, ((SolidColorBrush)decision.Foreground).Color);
        var line = Visual(list).OfType<Button>().Single(b => ReferenceEquals(b.DataContext, tool) && b.Command == tool.ToggleCommand);
        Assert.Equal(tool.AccessibleName, System.Windows.Automation.AutomationProperties.GetName(line));
        Assert.DoesNotContain(Visual(list).OfType<TextBlock>().Where(Shown), t => t.Text == "Your reason: Wrong page.");

        tool.ToggleCommand.Execute(null);
        Layout(list);
        Assert.Contains(Visual(list).OfType<TextBlock>().Where(Shown), t => t.Text == "Your reason: Wrong page." && ReferenceEquals(t.DataContext, tool));
    });

    [Fact]
    public void An_opened_line_keeps_the_warning_and_where_the_tool_comes_from() => Sta.Run(() =>
    {
        var (turn, card, tool) = Turn(source: "mcp", server: "Files", toolClass: ToolClass.Destructive);
        var list = new ItemsControl { ItemsSource = (IEnumerable)turn.Parts, Width = 480 };
        list.Resources.MergedDictionaries.Add(Load());
        using var close = new Closing(Show(list, 480));
        card.AllowCommand.Execute(null);
        tool.ToggleCommand.Execute(null);
        Layout(list);

        Assert.NotEqual("", tool.DangerLabel);
        var shown = Visual(list).OfType<TextBlock>().Where(Shown).Where(t => ReferenceEquals(t.DataContext, tool)).Select(t => t.Text).ToList();
        Assert.Contains(tool.DangerLabel, shown);
        Assert.Contains(card.SourceLine, shown);
    });

    [Theory]
    [MemberData(nameof(EachLanguageAndWidth))]
    public void An_answered_line_says_the_answer_under_its_title_and_fits_the_pane(string language, double width) => Sta.Run(() =>
    {
        var (turn, card, tool) = Turn(language);
        var strings = UiStrings.For(CultureInfo.GetCultureInfo(language));
        var list = new ItemsControl { ItemsSource = (IEnumerable)turn.Parts, Width = width };
        list.Resources.MergedDictionaries.Add(Load());
        using var close = new Closing(Show(list, width));
        card.DenyReason = "The page is wrong: use page 3 instead, and keep the comment that is there.";
        card.DenyCommand.Execute(null);
        Layout(list);

        var what = $"{language} {width}";
        var decision = Visual(list).OfType<TextBlock>().Single(t => t.Name == "Decision" && ReferenceEquals(t.DataContext, tool));
        var title = (TextBlock)((Panel)VisualTreeHelper.GetParent(decision)).Children[0];
        Assert.True(Shown(decision) && Shown(title));
        Assert.Equal(strings.Denied, decision.Text);
        Assert.Equal(tool.Title, title.Text);
        Whole(title, what + " title");
        Whole(decision, what + " answer");
        Assert.True(title.ActualWidth >= 24, $"{what}: the title is squeezed to {title.ActualWidth:0.#}");
        // Under the title, as option A: the same left edge, below it.
        var titleAt = title.TranslatePoint(default, list);
        var decisionAt = decision.TranslatePoint(default, list);
        Assert.Equal(titleAt.X, decisionAt.X, 1);
        Assert.True(decisionAt.Y >= titleAt.Y + title.ActualHeight + 1.5, $"{what}: the answer is not under the title");
        var line = Visual(list).OfType<Button>().Single(b => ReferenceEquals(b.DataContext, tool) && b.Command == tool.ToggleCommand);
        Assert.True(line.TranslatePoint(new Point(line.ActualWidth, 0), list).X <= list.ActualWidth + 0.5, $"{what}: the line runs out of the pane");
        Assert.Equal(tool.AccessibleName, System.Windows.Automation.AutomationProperties.GetName(line));

        tool.ToggleCommand.Execute(null);
        Layout(list);
        var details = Visual(list).OfType<TextBlock>().Where(Shown).Where(t => ReferenceEquals(t.DataContext, tool) && t.Text == tool.DeclinedReasonText).Single();
        Whole(details, what + " reason");
        var box = Visual(list).OfType<Border>().First(b => ReferenceEquals(b.DataContext, tool) && Visual(b).Contains(details));
        Assert.Equal(12, box.CornerRadius.TopLeft);
        Assert.True(details.TranslatePoint(new Point(details.ActualWidth, 0), box).X <= box.ActualWidth + 0.5, $"{what}: the reason runs out of its box");
    });
}
