using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using Fadenstack.Agents;
using Fadenstack.Agents.Sessions;
using Fadenstack.Auth;
using Fadenstack.UI.Parts;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;
using Fadenstack.UI.Wpf.Services;
using Fadenstack.UI.Wpf.Views;
using Xunit;

namespace Fadenstack.UI.Wpf.Tests;

/// <summary>
/// The line under an answer after a copy: a refusal or a note stays until the person closes it (WCAG 2.2.1). Its Close button is named,
/// shows only for such a sentence, and gives the keyboard focus back to the answer's Copy button. The Avalonia skin has the same test.
/// </summary>
public class CopyNoteViewTests
{
    private sealed class Profile : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsolutePath.EndsWith("/profile", StringComparison.Ordinal)
                ? """{"id":"a","slug":"outlook","name":"Outlook assistant","version":1,"host_tool_contract":[],"local_mcp":{"mode":"disable","developer_mode":false},"tool_modes":{"default":"ask","ceiling":null},"required_client_modules":[],"edition":"community","features":[]}"""
                : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static void Settle(Func<bool> done)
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

    private static Button Named(DependencyObject root, string name) =>
        Descendants(root).OfType<Button>().Single(b => b.Name == name);

    /// <summary>The copy's line as <see cref="TurnViewModel"/> sets it after a refused copy.</summary>
    private static void SaySentence(TurnViewModel turn, string text)
    {
        typeof(TurnViewModel).GetField("_copyStays", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(turn, true);
        typeof(TurnViewModel).GetProperty(nameof(TurnViewModel.CopyStatus))!.SetValue(turn, text);
    }

    [Fact]
    public void A_refusal_has_a_named_close_button_that_removes_it_and_gives_the_focus_back_to_copy() => Sta.Run(() =>
    {
        if (Application.Current is null)
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }
        var broker = new ApprovalBroker();
        using var agent = FadenstackAgent.CreateBuilder()
            .UseServer(new Uri("https://demo.invalid"), new StaticTokenProvider("demo"), o => o.HttpClient = new HttpClient(new Profile()))
            .UseAgent("outlook").UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore()).UseApprovals(broker).Build();
        var chat = new AgentChatViewModel(agent, broker, new WpfDispatcher(),
            new AgentChatOptions { AutomaticLanguage = new System.Globalization.CultureInfo("en"), Preferences = new MemoryPreferenceStore(), RenderInterval = TimeSpan.Zero });
        chat.InitializeAsync().GetAwaiter().GetResult();
        var view = new ChatView { DataContext = chat };
        var window = new Window
        {
            Content = view, Width = 480, Height = 640, ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
        };
        window.Show();
        try
        {
            var make = typeof(TurnViewModel).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            var turn = (TurnViewModel)make.Invoke(new object?[] { chat, "Hello", DateTimeOffset.Now, 4000, TurnState.Completed, false });
            turn.Parts.Add(new MarkdownPart("Hello **Jane**"));
            turn.CopyCommand.NotifyCanExecuteChanged();
            chat.Turns.Add(turn);
            typeof(CommunityToolkit.Mvvm.ComponentModel.ObservableObject).GetMethod("OnPropertyChanged", BindingFlags.Instance | BindingFlags.NonPublic, new[] { typeof(string) })!
                .Invoke(chat, new object?[] { nameof(AgentChatViewModel.IsEmpty) }); // as a send says it
            Settle(() => Descendants(view).OfType<Button>().Any(b => b.Name == "TurnCopyButton" && b.IsVisible));
            var close = Named(view, "CloseCopyStatusButton");
            Assert.False(close.IsVisible); // nothing said yet

            SaySentence(turn, chat.Strings.CopyRefused);
            Settle(() => close.IsVisible);

            Assert.Equal("Close", AutomationProperties.GetName(close));
            Assert.Equal("Close", close.ToolTip);
            close.Focus();
            ((IInvokeProvider)new ButtonAutomationPeer(close).GetPattern(PatternInterface.Invoke)!).Invoke(); // as a click: its event and command
            var copy = Named(view, "TurnCopyButton");
            Settle(() => copy.IsKeyboardFocused);

            Assert.Equal("", turn.CopyStatus);
            Assert.False(close.IsVisible);
            Assert.True(copy.IsKeyboardFocused);
        }
        finally
        {
            window.Close();
        }
    });
}
