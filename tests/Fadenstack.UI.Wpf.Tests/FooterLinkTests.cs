using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Fadenstack.Agents;
using Fadenstack.Agents.Sessions;
using Fadenstack.Auth;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;
using Fadenstack.UI.Wpf.Services;
using Fadenstack.UI.Wpf.Views;
using Xunit;

namespace Fadenstack.UI.Wpf.Tests;

/// <summary>
/// The "Fadenstack" link under the AI notice (apps session, 20 Nov: "not clickable" in Outlook's pane on 0.3.1-rc.3.of2): it is enabled,
/// nothing lies over it in the empty chat or in a short pane, and a click asks for its address. Laid out without a window.
/// </summary>
public class FooterLinkTests
{
    private sealed class Profile : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsolutePath.EndsWith("/profile", StringComparison.Ordinal)
                ? """{"id":"a","slug":"outlook","name":"Outlook assistant","version":1,"host_tool_contract":[],"local_mcp":{"mode":"disable","developer_mode":false},"tool_modes":{"default":"ask","ceiling":null},"ui":{"greeting":"Hello.","suggestions":["One","Two","Three","Four","Five","Six"]},"required_client_modules":[],"edition":"community","features":[]}"""
                : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData(420, 700)]
    [InlineData(300, 420)]
    public void The_footer_link_is_enabled_on_top_and_asks_for_its_address(int width, int height) => Sta.Run(() =>
    {
        var broker = new ApprovalBroker();
        using var agent = FadenstackAgent.CreateBuilder()
            .UseServer(new Uri("https://demo.invalid"), new StaticTokenProvider("demo"), o => o.HttpClient = new HttpClient(new Profile()))
            .UseAgent("outlook").UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore()).UseApprovals(broker).Build();
        var chat = new AgentChatViewModel(agent, broker, new WpfDispatcher(),
            new AgentChatOptions { Preferences = new MemoryPreferenceStore(), RenderInterval = TimeSpan.Zero });
        chat.InitializeAsync().GetAwaiter().GetResult();
        var view = new ChatView { DataContext = chat };
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        var line = (TextBlock)view.FindName("BrandingLine");
        var link = Assert.IsType<Hyperlink>(Assert.Single(line.Inlines));

        Assert.Equal(Visibility.Visible, line.Visibility);
        Assert.True(link.IsEnabled, "the link is enabled (its command can run)");
        // Reached with Tab like the other links (the App Session's Office pane, 22 Nov; WCAG 2.1.1).
        Assert.True(link.Focusable, "the link takes the keyboard focus");
        Assert.True(KeyboardNavigation.GetIsTabStop(link), "Tab stops on the link");
        // What a click there hits: the line itself (its text), nothing laid over it.
        var middle = line.TranslatePoint(new Point(line.ActualWidth / 2, line.ActualHeight / 2), view);
        var hit = VisualTreeHelper.HitTest(view, middle)?.VisualHit;
        Assert.NotNull(hit);
        Assert.True(ReferenceEquals(hit, line) || line.IsAncestorOf(hit!), $"a click on the link lands on {hit!.GetType().Name}, not the link's line");

        Uri? asked = null;
        chat.LinkRequested += (_, url) => asked = url;
        link.Command.Execute(link.CommandParameter);
        Assert.Equal(chat.BrandingLink!.Url, asked);
    });
}
