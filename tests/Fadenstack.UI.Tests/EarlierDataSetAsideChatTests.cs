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
    public async Task The_strip_shows_while_the_flag_is_there_and_the_button_hides_it_for_this_app()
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
        Assert.True(File.Exists(FlagFile(user))); // it stays: the person's other apps still show it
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

    [Fact]
    public async Task Earlier_data_for_another_address_shows_its_own_strip_and_its_button_hides_it_for_this_app()
    {
        var user = NewUser();
        FadenstackPaths.User(FadenstackPaths.ServerUserId(new Uri("https://other.example.test"), user)); // the same id, under another address
        var (chat, agent) = NewChat(user);
        using var _ = agent;
        var flag = Path.Combine(Gateway.PersonFolder(user), "notices", "earlier-data-other-address");

        await chat.InitializeAsync();

        Assert.True(chat.IsEarlierDataOtherAddress);
        Assert.False(chat.IsEarlierDataSetAside);
        Assert.True(File.Exists(flag));
        Assert.Equal(chat.Strings.EarlierDataOtherAddress, chat.EarlierDataOtherAddressText);
        Assert.Equal("OK", chat.EarlierDataOtherAddressDismissText);

        chat.DismissEarlierDataOtherAddressCommand.Execute(null);

        Assert.False(chat.IsEarlierDataOtherAddress);
        Assert.True(File.Exists(flag)); // it stays: the person's other apps still show it
        Assert.False(agent.EarlierDataOtherAddress);
    }

    // Compliance, 22 Dec 2026: a notice counts as told when it was shown, never when the data was found. The SDK records nothing at start
    // but the flag, and only the person's OK in an app marks it told for that app: an app that closes, or a chat that starts again, before the person said OK shows
    // the notice again, so none is lost. (The TypeScript panels also count a drawn notice as told; here only OK does.)
    [Theory]
    [InlineData(false)] // earlier data set aside
    [InlineData(true)] // earlier data for another address
    public async Task A_notice_counts_as_told_only_once_the_person_says_OK_so_no_start_before_that_loses_it(bool otherAddress)
    {
        var user = NewUser();
        if (otherAddress)
        {
            FadenstackPaths.User(FadenstackPaths.ServerUserId(new Uri("https://other.example.test"), user));
        }
        else
        {
            LeaveEarlierFolder(user);
        }
        bool Shows(AgentChatViewModel chat) => otherAddress ? chat.IsEarlierDataOtherAddress : chat.IsEarlierDataSetAside;

        var (_, found) = NewChat(user);
        using (found)
        {
            await found.StartAsync(); // found at start; the app closes before any chat shows it
        }

        var (shown, shownAgent) = NewChat(user);
        using (shownAgent)
        {
            await shown.InitializeAsync();
            Assert.True(Shows(shown)); // not lost
        } // closed while it shows, without OK

        var (again, againAgent) = NewChat(user);
        using (againAgent)
        {
            await again.InitializeAsync();
            Assert.True(Shows(again)); // shown again: the person did not say OK
            (otherAddress ? again.DismissEarlierDataOtherAddressCommand : again.DismissEarlierDataSetAsideCommand).Execute(null);
        }

        var (after, afterAgent) = NewChat(user);
        using (afterAgent)
        {
            await after.InitializeAsync();
            Assert.False(Shows(after)); // told
            Assert.False(after.IsEarlierDataSetAside || after.IsEarlierDataOtherAddress);
        }
    }

    [Theory]
    [InlineData("en", "This device has earlier data for another server address. It was not opened or deleted. To open or delete it, see the Help.")]
    [InlineData("de", "Auf diesem Gerät liegen frühere Daten zu einer anderen Serveradresse. Sie wurden nicht geöffnet und nicht gelöscht. Wie Sie die Daten öffnen oder löschen, steht in der Hilfe.")]
    [InlineData("fr", "Cet appareil contient des données antérieures liées à une autre adresse de serveur. Elles n'ont été ni ouvertes ni supprimées. Pour les ouvrir ou les supprimer, consultez l'Aide.")]
    [InlineData("es", "Este dispositivo tiene datos anteriores de otra dirección de servidor. No se abrieron ni se eliminaron. Para abrirlos o eliminarlos, consulte la Ayuda.")]
    [InlineData("zh-Hans", "此设备上有另一个服务器地址的早期数据。这些数据未被打开或删除。如需打开或删除，请参见帮助。")]
    public async Task The_other_address_text_is_the_approved_one_in_the_panels_language(string language, string expected)
    {
        var user = NewUser();
        FadenstackPaths.User(FadenstackPaths.ServerUserId(new Uri("https://other.example.test"), user));
        var (chat, agent) = NewChat(user, language);
        using var _ = agent;

        await chat.InitializeAsync();

        Assert.Equal(expected, chat.EarlierDataOtherAddressText);
    }

    [Theory]
    [InlineData("en", "Earlier data on this device may belong to more than one sign-in. It was set aside, not opened or deleted. To find or delete it, see the Help.")]
    [InlineData("de", "Frühere Daten auf diesem Gerät gehören möglicherweise zu mehr als einer Anmeldung. Diese Daten wurden beiseitegelegt, nicht geöffnet und nicht gelöscht. Wo die Daten liegen und wie Sie sie löschen, steht in der Hilfe.")]
    [InlineData("fr", "Des données antérieures sur cet appareil appartiennent peut-être à plus d'une connexion. Elles ont été mises de côté, sans être ouvertes ni supprimées. Pour les retrouver ou les supprimer, consultez l'Aide.")]
    [InlineData("es", "Los datos anteriores de este dispositivo pueden pertenecer a más de un inicio de sesión. Se apartaron sin abrirlos ni eliminarlos. Para encontrarlos o eliminarlos, consulte la Ayuda.")]
    [InlineData("zh-Hans", "此设备上的早期数据可能属于多个登录账户。这些数据已被搁置，未被打开或删除。如需查找或删除，请参见帮助。")]
    public async Task The_text_is_the_approved_one_in_the_panels_language(string language, string expected)
    {
        var user = NewUser();
        LeaveEarlierFolder(user);
        var (chat, agent) = NewChat(user, language);
        using var _ = agent;

        await chat.InitializeAsync();

        Assert.Equal(expected, chat.EarlierDataSetAsideText);
    }
}
