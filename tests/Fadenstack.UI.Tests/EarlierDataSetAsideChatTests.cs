using System.Globalization;
using Fadenstack.Agents;
using Fadenstack.Agents.Tests;
using Fadenstack.Storage;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Tests;

/// <summary>The strip at the top of the chat that says earlier data was set aside: it shows while the SDK's flag is there, and the button removes the flag and hides it.</summary>
public class EarlierDataSetAsideChatTests : IDisposable
{
    private readonly List<string> _users = new();

    /// <summary>A person of its own per test (a fresh id), so no test sees another's folders; <see cref="Dispose"/> removes what the test left, the set-aside folder too.</summary>
    private string NewUser()
    {
        var user = "set-aside-" + Guid.NewGuid().ToString("N");
        _users.Add(user);
        return user;
    }

    public void Dispose()
    {
        var users = Path.Combine(FadenstackPaths.DataRoot, "users");
        if (!Directory.Exists(users))
        {
            return;
        }
        foreach (var user in _users)
        {
            foreach (var folder in Directory.GetDirectories(users, "*" + user + "*"))
            {
                Directory.Delete(folder, true);
            }
        }
    }

    private static string Principal(string user) => $$"""{"tenant_id":"t-1","user_id":"{{user}}","agent_id":"a-1","device_id":null}""";

    /// <summary>The flag in the person's folder, the one keyed by the test gateway's server (<see cref="Gateway.Kept"/>).</summary>
    private static string FlagFile(string user) => Path.Combine(Gateway.PersonFolder(user), "notices", "earlier-data-set-aside");

    /// <summary>A folder an older version kept for this person, marked as one two ids may share: the SDK sets it aside when the agent starts.</summary>
    private static void LeaveEarlierFolder(string user)
    {
        var folder = FadenstackPaths.UserFolder(user);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "older.txt"), "older");
        File.WriteAllText(Path.Combine(folder, "shared-folder.marker"), "marker");
    }

    private static (AgentChatViewModel Chat, FadenstackAgent Agent) NewChat(string user, string language = "en")
    {
        var gateway = new Gateway { Principal = Principal(user) };
        var broker = new ApprovalBroker();
        var agent = gateway.Builder().UseApprovals(broker).Build();
        var chat = new AgentChatViewModel(agent, broker, InlineDispatcher.Instance, new AgentChatOptions
        {
            RenderInterval = TimeSpan.Zero, Preferences = new MemoryPreferenceStore(), AutomaticLanguage = CultureInfo.GetCultureInfo(language),
        });
        return (chat, agent);
    }

    [Fact]
    public async Task The_strip_shows_while_the_flag_is_there_and_the_button_hides_it_and_removes_the_flag()
    {
        var user = NewUser();
        LeaveEarlierFolder(user);
        var (chat, agent) = NewChat(user);
        using var _ = agent;
        var changed = new List<string?>();
        chat.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.False(chat.IsEarlierDataSetAside); // the flag is set during the agent's start, so nothing shows before it

        await chat.InitializeAsync();

        Assert.True(chat.IsEarlierDataSetAside);
        Assert.True(File.Exists(FlagFile(user)));
        Assert.Equal(chat.Strings.EarlierDataSetAside, chat.EarlierDataSetAsideText);
        Assert.Equal("OK", chat.EarlierDataSetAsideDismissText);
        Assert.True(chat.DismissEarlierDataSetAsideCommand.CanExecute(null));
        changed.Clear();

        chat.DismissEarlierDataSetAsideCommand.Execute(null);

        Assert.False(chat.IsEarlierDataSetAside);
        Assert.Contains(nameof(AgentChatViewModel.IsEarlierDataSetAside), changed);
        Assert.False(File.Exists(FlagFile(user)));
        Assert.False(agent.EarlierDataSetAside);
    }

    [Fact]
    public async Task The_strip_does_not_show_when_there_is_no_flag()
    {
        var (chat, agent) = NewChat(NewUser());
        using var _ = agent;

        await chat.InitializeAsync();

        Assert.False(chat.IsEarlierDataSetAside);
    }

    [Fact]
    public async Task When_the_flag_cannot_be_removed_the_strip_is_hidden_for_this_run_and_the_flag_stays()
    {
        var user = NewUser();
        LeaveEarlierFolder(user);
        var (chat, agent) = NewChat(user);
        using var _ = agent;
        await chat.InitializeAsync();
        Assert.True(chat.IsEarlierDataSetAside);

        using (new FileStream(FlagFile(user), FileMode.Open, FileAccess.Read, FileShare.Read)) // an open handle: the delete fails on Windows
        {
            chat.DismissEarlierDataSetAsideCommand.Execute(null);

            Assert.False(chat.IsEarlierDataSetAside);
            if (OperatingSystem.IsWindows())
            {
                Assert.True(File.Exists(FlagFile(user))); // it shows again at the next start
            }
        }
        await chat.InitializeAsync(); // the chat starts again in this run (after a sign-in): the person has seen it
        Assert.False(chat.IsEarlierDataSetAside);
    }

    [Theory]
    [InlineData("en", "Earlier data on this device may belong to more than one sign-in.")]
    [InlineData("de", "Frühere Daten auf diesem Gerät gehören möglicherweise zu mehr als einer Anmeldung.")]
    [InlineData("fr", "Des données antérieures sur cet appareil appartiennent peut-être à plus d'une connexion.")]
    [InlineData("es", "Los datos anteriores de este dispositivo pueden pertenecer a más de un inicio de sesión.")]
    [InlineData("zh-Hans", "此设备上的早期数据可能属于多个登录账户。")]
    public async Task The_text_is_the_approved_one_in_the_panels_language(string language, string start)
    {
        var user = NewUser();
        LeaveEarlierFolder(user);
        var (chat, agent) = NewChat(user, language);
        using var _ = agent;

        await chat.InitializeAsync();

        Assert.StartsWith(start, chat.EarlierDataSetAsideText);
    }
}
