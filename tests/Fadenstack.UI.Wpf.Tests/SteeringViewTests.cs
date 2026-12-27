using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Fadenstack.Agents;
using Fadenstack.Agents.Sessions;
using Fadenstack.Auth;
using Fadenstack.UI.Services;
using Fadenstack.UI.Settings;
using Fadenstack.UI.ViewModels;
using Fadenstack.UI.Wpf.Services;
using Fadenstack.UI.Wpf.Views;
using Xunit;

namespace Fadenstack.UI.Wpf.Tests;

/// <summary>
/// The composer while a turn runs (steering, sdk 0.3.7): "Send after this step" beside Stop, a menu for the other two ways, Enter
/// sending after the step, and the waiting messages above the field with when they go and a remove button. Opens windows: run it
/// in a screen slot.
/// </summary>
public class SteeringViewTests
{
    public static TheoryData<string> Each() => new("en", "de", "fr", "es", "zh-Hans");

    public static TheoryData<string, double> EachAndWidth()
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

    /// <summary>The profile, and a model request that stays open until the turn is stopped: the chat stays busy.</summary>
    private sealed class HeldServer : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/chat/completions", StringComparison.Ordinal))
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            var body = path.EndsWith("/profile", StringComparison.Ordinal)
                ? """{"id":"a","slug":"outlook","name":"Outlook assistant","version":1,"host_tool_contract":[],"local_mcp":{"mode":"disable","developer_mode":false},"tool_modes":{"default":"ask","ceiling":null},"ui":null,"required_client_modules":[],"edition":"community","features":[]}"""
                : "{}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    internal sealed record Pane(ChatView View, AgentChatViewModel Chat, FadenstackAgent Agent, Window Window, SynchronizationContext? Previous) : IDisposable
    {
        public void Dispose()
        {
            Chat.StopCommand.Execute(null);
            Settle(() => !Chat.IsBusy); // the send ends on this thread, as in an app, before the window goes
            Window.Close();
            Agent.Dispose();
            SynchronizationContext.SetSynchronizationContext(Previous);
        }
    }

    internal static Pane OpenBusy(string language, double width = 420)
    {
        var broker = new ApprovalBroker();
        var agent = FadenstackAgent.CreateBuilder()
            .UseServer(new Uri("https://demo.invalid"), new StaticTokenProvider("demo"), o => o.HttpClient = new HttpClient(new HeldServer()))
            .UseAgent("outlook").UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore()).UseApprovals(broker).Build();
        var chat = new AgentChatViewModel(agent, broker, new WpfDispatcher(),
            new AgentChatOptions { AutomaticLanguage = new System.Globalization.CultureInfo(language), Preferences = new MemoryPreferenceStore(), RenderInterval = TimeSpan.Zero });
        chat.InitializeAsync().GetAwaiter().GetResult();
        // As in a WPF app, the send command runs with the dispatcher's context, so its turn ends on this thread (without it the end of the
        // send ran on the thread pool and WPF refused the command change there: the test host crashed, 27 Dec).
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
        var view = new ChatView { DataContext = chat };
        var window = new Window
        {
            Content = view, SizeToContent = SizeToContent.Manual, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, ShowActivated = false, Left = -20000, Top = -20000, Width = width, Height = 640,
        };
        window.Show();
        chat.Input = "Sum up this mail.";
        chat.SendCommand.Execute(null);
        Settle(() => chat.IsBusy);
        return new Pane(view, chat, agent, window, previous);
    }

    internal static void Settle(Func<bool> done)
    {
        for (var i = 0; i < 300; i++)
        {
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (done())
            {
                return;
            }
            Thread.Sleep(10);
        }
        Assert.True(done(), "the condition did not hold in time");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var below in Descendants(child))
            {
                yield return below;
            }
        }
    }

    private static T ByName<T>(DependencyObject root, string name) where T : FrameworkElement =>
        Descendants(root).OfType<T>().First(e => AutomationProperties.GetName(e) == name);

    [Theory]
    [MemberData(nameof(Each))]
    public void While_a_turn_runs_send_after_this_step_and_its_menu_sit_beside_stop_with_their_names(string language) => Sta.Run(() =>
    {
        using var pane = OpenBusy(language);
        var s = pane.Chat.Strings;

        var steer = ByName<Button>(pane.View, s.SendAfterStep);
        var choices = ByName<ToggleButton>(pane.View, s.SendChoices);
        var stop = ByName<Button>(pane.View, s.Stop);
        Assert.True(steer.IsVisible && choices.IsVisible && stop.IsVisible);
        Assert.DoesNotContain(Descendants(pane.View).OfType<Button>(), b => AutomationProperties.GetName(b) == s.Send && b.IsVisible);
        Assert.Equal((s.SendAfterStepTip, s.SendChoices), (steer.ToolTip, choices.ToolTip));
        Assert.False(steer.IsEnabled || choices.IsEnabled); // nothing written yet

        pane.Chat.Input = "Shorter, please.";
        Settle(() => steer.IsEnabled && choices.IsEnabled);
        // Opened as a click opens it (b:DropDown.Opens): the menu is a popup of its own, and must still speak the chat's language.
        choices.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, choices));
        Settle(() => choices.ContextMenu!.IsOpen);
        var menu = choices.ContextMenu!.Items.OfType<MenuItem>().ToList();
        Assert.Equal(new object?[] { s.SendWhenFinished, s.StopAndSend }, menu.Select(i => i.Header));
        Assert.Same(pane.Chat.QueueCommand, menu[0].Command);
        Assert.Same(pane.Chat.StopAndSendCommand, menu[1].Command);
        choices.ContextMenu.IsOpen = false;
    });

    [Theory]
    [MemberData(nameof(Each))]
    public void Enter_while_a_turn_runs_shows_the_message_waiting_above_the_field_and_stop_puts_it_back(string language) => Sta.Run(() =>
    {
        using var pane = OpenBusy(language);
        var s = pane.Chat.Strings;
        var composer = (TextBox)pane.View.FindName("Composer");
        var enter = composer.InputBindings.OfType<KeyBinding>().Single(k => k.Key == Key.Enter && k.Modifiers == ModifierKeys.None);
        Assert.Same(pane.Chat.SubmitCommand, enter.Command);

        pane.Chat.Input = "Shorter, please.";
        Settle(() => enter.Command.CanExecute(null));
        enter.Command.Execute(null);
        var list = Descendants(pane.View).OfType<ItemsControl>().First(c => AutomationProperties.GetName(c) == s.PendingMessages);
        Settle(() => list.IsVisible && Descendants(list).OfType<TextBlock>().Any(t => t.Text == "Shorter, please."));

        Assert.Equal("", composer.Text);
        Assert.Contains(Descendants(list).OfType<TextBlock>(), t => t.Text == s.PendingAfterStep && t.IsVisible);
        var remove = Descendants(list).OfType<Button>().Single();
        Assert.Equal((s.RemovePending, s.RemovePending), (AutomationProperties.GetName(remove), remove.ToolTip));
        Assert.Same(pane.Chat.RemovePendingCommand, remove.Command);

        ByName<Button>(pane.View, s.Stop).Command.Execute(null);
        Settle(() => !pane.Chat.IsBusy && !list.IsVisible);
        Assert.Equal("Shorter, please.", composer.Text);
    });

    [Theory]
    [MemberData(nameof(EachAndWidth))]
    public void Waiting_messages_fit_the_pane_whole_with_the_container_radius(string language, double width) => Sta.Run(() =>
    {
        using var pane = OpenBusy(language, width);
        var s = pane.Chat.Strings;
        pane.Chat.Input = "Please make the answer shorter, and put the three most important points first, each with its page number.";
        Settle(() => pane.Chat.QueueCommand.CanExecute(null));
        pane.Chat.QueueCommand.Execute(null);
        pane.Chat.Input = "Then a summary.";
        Settle(() => pane.Chat.SteerCommand.CanExecute(null));
        pane.Chat.SteerCommand.Execute(null);
        var list = Descendants(pane.View).OfType<ItemsControl>().First(c => AutomationProperties.GetName(c) == s.PendingMessages);
        Settle(() => Descendants(list).OfType<Border>().Count(b => b.Name == "PendingMessage") == 2);
        pane.View.UpdateLayout();

        var radius = (CornerRadius)pane.View.FindResource("Fadenstack.Radius.Container");
        Assert.Equal(12, radius.TopLeft);
        var blocks = Descendants(list).OfType<Border>().Where(b => b.Name == "PendingMessage").ToList();
        foreach (var block in blocks)
        {
            var what = $"{language} {width}: waiting message '{((PendingMessageViewModel)block.DataContext).Text}'";
            Assert.Equal(radius, block.CornerRadius);
            Assert.True(block.TranslatePoint(new Point(block.ActualWidth, 0), pane.View).X <= pane.View.ActualWidth + 0.5, $"{what} runs out of the pane");
            var remove = Descendants(block).OfType<Button>().Single();
            foreach (var text in Descendants(block).OfType<TextBlock>().Where(t => t.IsVisible && !string.IsNullOrEmpty(t.Text)).Except(Descendants(remove).OfType<TextBlock>()))
            {
                Assert.True(text.RenderSize.Width + 0.5 >= text.DesiredSize.Width && text.RenderSize.Height + 0.5 >= text.DesiredSize.Height,
                    $"{what}: '{text.Text}' is cut ({text.RenderSize} < {text.DesiredSize})");
                var corner = text.TranslatePoint(new Point(text.ActualWidth, text.ActualHeight), block);
                Assert.True(corner.Y <= block.ActualHeight + 0.5, $"{what}: '{text.Text}' is cut at the bottom ({corner.Y:0.#} > {block.ActualHeight:0.#})");
                Assert.True(corner.X <= block.ActualWidth + 0.5, $"{what}: '{text.Text}' runs out at the side");
            }
            var removeCorner = remove.TranslatePoint(new Point(remove.ActualWidth, remove.ActualHeight), block);
            Assert.True(removeCorner.X <= block.ActualWidth + 0.5 && removeCorner.Y <= block.ActualHeight + 0.5, $"{what}: its remove button is outside");
        }
        var hints = blocks.SelectMany(b => Descendants(b).OfType<TextBlock>()).Select(t => t.Text).ToList();
        Assert.Contains(s.PendingWhenFinished, hints);
        Assert.Contains(s.PendingAfterStep, hints);
        ByName<Button>(pane.View, s.Stop).Command.Execute(null);
        Settle(() => !pane.Chat.IsBusy);
    });
}
