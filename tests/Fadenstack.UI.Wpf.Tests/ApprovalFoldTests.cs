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

    private sealed class Closing(Window window) : IDisposable
    {
        public void Dispose() => window.Close();
    }

    /// <summary>A turn with the call's line and its card above it, as the chat builds it (the members are the view model's own).</summary>
    private static (TurnViewModel Turn, ApprovalPart Card, ToolCallPart Tool) Turn()
    {
        var strings = UiStrings.For(CultureInfo.GetCultureInfo("en"));
        var turn = (TurnViewModel)typeof(TurnViewModel).GetConstructors(Inside).Single()
            .Invoke(new object?[] { null, "Comment page 2.", DateTimeOffset.UtcNow, 200, TurnState.Running, false });
        typeof(TurnViewModel).GetMethod("Retext", Inside)!.Invoke(turn, new object[] { strings });
        typeof(TurnViewModel).GetMethod("ToolStarted", Inside)!.Invoke(turn,
            new object[] { new ToolCallStarted("call-1", "add_comment", ToolClass.Write, "host", new Dictionary<string, object?> { ["page"] = 2 }) });
        var broker = new ApprovalBroker();
        PendingApproval? pending = null;
        broker.Requested += p => pending = p;
        _ = broker.RequestAsync(new ApprovalRequest { CallId = "call-1", ToolName = "add_comment", ToolClass = ToolClass.Write }, CancellationToken.None);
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
        var window = new Window
        {
            Content = list, SizeToContent = SizeToContent.Manual, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, ShowActivated = false, Left = -20000, Top = -20000, Width = 500, Height = 900,
        };
        window.Show();
        using var close = new Closing(window);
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
}
