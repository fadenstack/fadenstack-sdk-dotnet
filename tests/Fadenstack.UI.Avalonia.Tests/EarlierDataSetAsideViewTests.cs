using System.Globalization;
using System.Net;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fadenstack.Agents;
using Fadenstack.Agents.Sessions;
using Fadenstack.Auth;
using Fadenstack.Storage;
using Fadenstack.UI.Avalonia.Services;
using Fadenstack.UI.Avalonia.Views;
using Fadenstack.UI.Services;
using Fadenstack.UI.Settings;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Avalonia.Tests;

/// <summary>The strip at the top of the chat that says earlier data was set aside, in the Avalonia skin: its text and button in every language, and the button hides it.</summary>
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

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 400 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(5);
            await Task.Delay(5);
        }
        Assert.True(done(), "the condition did not hold in time");
    }

    private static T Find<T>(Control root, string name) where T : Control => root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    [AvaloniaTheory]
    [MemberData(nameof(Each))]
    public async Task The_chat_shows_the_strip_with_its_text_and_button_and_the_button_hides_it_for_this_app(string language)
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
        var chat = new AgentChatViewModel(agent, broker, new AvaloniaUiDispatcher(), new AgentChatOptions
        {
            AutomaticLanguage = CultureInfo.GetCultureInfo(language), Preferences = new MemoryPreferenceStore(), RenderInterval = TimeSpan.Zero,
        });
        await chat.InitializeAsync();
        var view = new ChatView { DataContext = chat };
        var window = new Window { Width = 420, Height = 640, Content = view };
        window.Show();
        await UntilAsync(() => view.GetVisualDescendants().OfType<Border>().Any(b => b.Name == "EarlierDataSetAsideNotice"));
        var notice = Find<Border>(view, "EarlierDataSetAsideNotice");
        var text = Find<TextBlock>(view, "EarlierDataSetAsideText");
        var button = Find<Button>(view, "EarlierDataSetAsideDismiss");
        var strings = chat.Strings;

        Assert.True(notice.IsEffectivelyVisible);
        Assert.Equal(strings.EarlierDataSetAside, text.Text);
        Assert.Equal(strings.EarlierDataSetAsideDismiss, button.Content);
        Assert.Equal(strings.EarlierDataSetAsideDismiss, AutomationProperties.GetName(button));
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(text));
        var kept = FadenstackPaths.UserFolder(FadenstackPaths.ServerUserId(new Uri("https://demo.invalid"), user)); // the folder keyed by the server
        Assert.True(File.Exists(Path.Combine(kept, "notices", "earlier-data-set-aside")));

        button.Command!.Execute(null);
        await UntilAsync(() => !notice.IsEffectivelyVisible);

        Assert.True(File.Exists(Path.Combine(kept, "notices", "earlier-data-set-aside"))); // it stays for the person's other apps
        window.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Each))]
    public async Task Earlier_data_for_another_address_shows_its_own_strip_and_the_button_hides_it_for_this_app(string language)
    {
        var user = "other-address-" + Guid.NewGuid().ToString("N");
        FadenstackPaths.User(FadenstackPaths.ServerUserId(new Uri("https://other.invalid"), user)); // the same id, under another address
        var broker = new ApprovalBroker();
        using var agent = FadenstackAgent.CreateBuilder()
            .UseServer(new Uri("https://demo.invalid"), new StaticTokenProvider("demo"), o => o.HttpClient = new HttpClient(new Server { User = user }))
            .UseAgent("word").UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore()).UseApprovals(broker).Build();
        var chat = new AgentChatViewModel(agent, broker, new AvaloniaUiDispatcher(), new AgentChatOptions
        {
            AutomaticLanguage = CultureInfo.GetCultureInfo(language), Preferences = new MemoryPreferenceStore(), RenderInterval = TimeSpan.Zero,
        });
        await chat.InitializeAsync();
        var view = new ChatView { DataContext = chat };
        var window = new Window { Width = 420, Height = 640, Content = view };
        window.Show();
        await UntilAsync(() => view.GetVisualDescendants().OfType<Border>().Any(b => b.Name == "EarlierDataOtherAddressNotice"));
        var notice = Find<Border>(view, "EarlierDataOtherAddressNotice");
        var text = Find<TextBlock>(view, "EarlierDataOtherAddressText");
        var button = Find<Button>(view, "EarlierDataOtherAddressDismiss");
        var strings = chat.Strings;

        Assert.True(notice.IsEffectivelyVisible);
        Assert.False(Find<Border>(view, "EarlierDataSetAsideNotice").IsEffectivelyVisible); // nothing was set aside
        Assert.Equal(strings.EarlierDataOtherAddress, text.Text);
        Assert.Equal(strings.EarlierDataSetAsideDismiss, button.Content);
        Assert.Equal(strings.EarlierDataSetAsideDismiss, AutomationProperties.GetName(button));
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(text));
        var kept = FadenstackPaths.UserFolder(FadenstackPaths.ServerUserId(new Uri("https://demo.invalid"), user));
        Assert.True(File.Exists(Path.Combine(kept, "notices", "earlier-data-other-address")));

        button.Command!.Execute(null);
        await UntilAsync(() => !notice.IsEffectivelyVisible);

        Assert.True(File.Exists(Path.Combine(kept, "notices", "earlier-data-other-address"))); // it stays for the person's other apps
        window.Close();
    }
}
