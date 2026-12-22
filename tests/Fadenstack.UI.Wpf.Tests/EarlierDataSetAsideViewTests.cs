using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Fadenstack.Agents;
using Fadenstack.Agents.Sessions;
using Fadenstack.Auth;
using Fadenstack.Storage;
using Fadenstack.UI.Services;
using Fadenstack.UI.Settings;
using Fadenstack.UI.ViewModels;
using Fadenstack.UI.Wpf.Services;
using Fadenstack.UI.Wpf.Views;
using Xunit;

namespace Fadenstack.UI.Wpf.Tests;

/// <summary>The strip at the top of the chat that says earlier data was set aside, in the Office-looking skin: its text and button in every language, and the button hides it.</summary>
public class EarlierDataSetAsideViewTests
{
    public static TheoryData<string> Each() => new("en", "de", "fr", "es", "zh-Hans");

    private sealed class Server : HttpMessageHandler
    {
        public string User { get; init; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsolutePath.EndsWith("/profile", StringComparison.Ordinal)
                ? """{"id":"a","slug":"word","name":"Word assistant","version":1,"enabled":true,"host_tool_contract":[],"local_mcp":{"mode":"disable","developer_mode":false},"tool_modes":{"default":"ask","ceiling":null},"required_client_modules":[],"edition":"community","features":[],"principal":{"tenant_id":"t-1","user_id":""" + "\"" + User + "\"" + ""","agent_id":"a-1","device_id":null}}"""
                : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [MemberData(nameof(Each))]
    public void The_chat_shows_the_strip_with_its_text_and_button_and_the_button_hides_it_for_this_app(string language) => Sta.Run(() =>
    {
        var user = "set-aside-" + Guid.NewGuid().ToString("N");
        var folder = FadenstackPaths.UserFolder(user);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "older.txt"), "older");
        File.WriteAllText(Path.Combine(folder, "shared-folder.marker"), "marker");
        var broker = new ApprovalBroker();
        using var agent = FadenstackAgent.CreateBuilder()
            .UseServer(new Uri("https://demo.invalid"), new StaticTokenProvider("demo"), o => o.HttpClient = new HttpClient(new Server { User = user }))
            .UseAgent("word").UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore()).UseApprovals(broker).Build();
        var chat = new AgentChatViewModel(agent, broker, new WpfDispatcher(), new AgentChatOptions
        {
            AutomaticLanguage = new System.Globalization.CultureInfo(language), Preferences = new MemoryPreferenceStore(), RenderInterval = TimeSpan.Zero,
        });
        chat.InitializeAsync().GetAwaiter().GetResult();
        var view = new ChatView { DataContext = chat, Width = 420, Height = 560 };
        view.Measure(new Size(420, 560));
        view.Arrange(new Rect(0, 0, 420, 560));
        view.UpdateLayout();
        var strings = chat.Strings;
        var notice = (Border)view.FindName("EarlierDataSetAsideNotice");
        var text = (TextBlock)view.FindName("EarlierDataSetAsideText");
        var button = (Button)view.FindName("EarlierDataSetAsideDismiss");

        Assert.Equal(Visibility.Visible, notice.Visibility);
        Assert.Equal(strings.EarlierDataSetAside, text.Text);
        Assert.Equal(strings.EarlierDataSetAsideDismiss, button.Content);
        Assert.Equal(strings.EarlierDataSetAsideDismiss, AutomationProperties.GetName(button));
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(text));
        var kept = FadenstackPaths.UserFolder(FadenstackPaths.ServerUserId(new Uri("https://demo.invalid"), user)); // the folder keyed by the server
        Assert.True(File.Exists(Path.Combine(kept, "notices", "earlier-data-set-aside")));

        button.Command.Execute(null);
        view.UpdateLayout();

        Assert.Equal(Visibility.Collapsed, notice.Visibility);
        Assert.True(File.Exists(Path.Combine(kept, "notices", "earlier-data-set-aside"))); // it stays for the person's other apps
    });

    [Theory]
    [MemberData(nameof(Each))]
    public void Earlier_data_for_another_address_shows_its_own_strip_and_the_button_hides_it_for_this_app(string language) => Sta.Run(() =>
    {
        var user = "other-address-" + Guid.NewGuid().ToString("N");
        FadenstackPaths.User(FadenstackPaths.ServerUserId(new Uri("https://other.invalid"), user)); // the same id, under another address
        var broker = new ApprovalBroker();
        using var agent = FadenstackAgent.CreateBuilder()
            .UseServer(new Uri("https://demo.invalid"), new StaticTokenProvider("demo"), o => o.HttpClient = new HttpClient(new Server { User = user }))
            .UseAgent("word").UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore()).UseApprovals(broker).Build();
        var chat = new AgentChatViewModel(agent, broker, new WpfDispatcher(), new AgentChatOptions
        {
            AutomaticLanguage = new System.Globalization.CultureInfo(language), Preferences = new MemoryPreferenceStore(), RenderInterval = TimeSpan.Zero,
        });
        chat.InitializeAsync().GetAwaiter().GetResult();
        var view = new ChatView { DataContext = chat, Width = 420, Height = 560 };
        view.Measure(new Size(420, 560));
        view.Arrange(new Rect(0, 0, 420, 560));
        view.UpdateLayout();
        var strings = chat.Strings;
        var notice = (Border)view.FindName("EarlierDataOtherAddressNotice");
        var text = (TextBlock)view.FindName("EarlierDataOtherAddressText");
        var button = (Button)view.FindName("EarlierDataOtherAddressDismiss");

        Assert.Equal(Visibility.Visible, notice.Visibility);
        Assert.Equal(Visibility.Collapsed, ((Border)view.FindName("EarlierDataSetAsideNotice")).Visibility); // nothing was set aside
        Assert.Equal(strings.EarlierDataOtherAddress, text.Text);
        Assert.Equal(strings.EarlierDataSetAsideDismiss, button.Content);
        Assert.Equal(strings.EarlierDataSetAsideDismiss, AutomationProperties.GetName(button));
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(text));
        var kept = FadenstackPaths.UserFolder(FadenstackPaths.ServerUserId(new Uri("https://demo.invalid"), user));
        Assert.True(File.Exists(Path.Combine(kept, "notices", "earlier-data-other-address")));

        button.Command.Execute(null);
        view.UpdateLayout();

        Assert.Equal(Visibility.Collapsed, notice.Visibility);
        Assert.True(File.Exists(Path.Combine(kept, "notices", "earlier-data-other-address"))); // it stays for the person's other apps
    });
}
