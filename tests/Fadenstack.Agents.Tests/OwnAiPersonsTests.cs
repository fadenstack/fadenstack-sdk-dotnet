using Fadenstack.Auth;
using Fadenstack.Client.Tests;
using Fadenstack.Endpoints;
using Fadenstack.Storage;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// Several own-AI persons of one OS account (<see cref="LocalProfileOptions.Person"/>), side by side in one process: what one keeps, changes
/// or removes never reaches another. ASVS 5.0 V8.2.2 (data-specific access) and V14.2 (what is removed is the right person's).
/// </summary>
[Collection(PathsCollection.Name)]
public class OwnAiPersonsTests : IDisposable
{
    private const string Definition = """
        {"slug":"desktop-assistant","name":"Desk","version":{"instructions":"You help.","host_tool_contract":[],"ui":{}}}
        """;

    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-persons-" + Guid.NewGuid());

    public OwnAiPersonsTests()
    {
        FadenstackPaths.RootForTests = _temporary;
        SecretProtection.ResetForTests();
        SecretProtection.Use(new FakeEncryptingProtector());
    }

    public void Dispose()
    {
        SecretProtection.ResetForTests();
        FadenstackPaths.RootForTests = null;
        if (Directory.Exists(_temporary))
        {
            Directory.Delete(_temporary, true);
        }
    }

    private static string Users => Path.Combine(FadenstackPaths.DataRoot, "users");

    private static AgentBuilder OwnAi(string? person, OpenAiFake? fake = null) => FadenstackAgent.CreateBuilder()
        .UseEndpoint(new ModelEndpoint
        {
            BaseUrl = new Uri("http://localhost:11434/v1"), Model = "qwen3:14b", Dialect = EndpointDialect.Ollama, Handler = fake ?? new OpenAiFake(),
        })
        .UsePersonFolders(new[] { "desktop-lanes" })
        .UseLocalProfile(AgentDefinition.FromJson(Definition), options: new LocalProfileOptions { Person = person });

    [Fact]
    public async Task Each_has_a_folder_of_its_own_and_the_first_stays_where_it_was()
    {
        using var first = OwnAi(null).Build();
        using var second = OwnAi("p-2").Build();
        await (await first.StartSessionAsync()).SendAsync("one");
        await second.StartAsync();
        Assert.Empty(await second.ListSessionsAsync());
        await (await second.StartSessionAsync()).SendAsync("two");

        Assert.Single(await first.ListSessionsAsync());
        Assert.Single(await second.ListSessionsAsync());
        Assert.Equal("standalone", first.Profile.Principal!.UserId);
        Assert.Equal("standalone:p-2", second.Profile.Principal!.UserId);
        Assert.Equal(new[] { "standalone", "standalone.p-2" },
            Directory.GetDirectories(Users).Select(d => Path.GetFileName(d)!).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal(Path.Combine(Users, "standalone.p-2", "desktop-lanes"), second.PersonFolder("desktop-lanes"));
        Assert.Equal(Path.Combine(Users, "standalone.p-2"), FadenstackPaths.UserFolder(second.Profile.Principal!.UserId));
    }

    [Fact]
    public async Task A_choice_of_one_is_not_the_others()
    {
        using var first = OwnAi(null).Build();
        using var second = OwnAi("p-2").Build();
        await first.StartAsync();
        await second.StartAsync();

        await second.SetChatRetentionAsync(new ChatRetentionChoice(true, 7, 5));
        await second.SetUserLanguageAsync("de");

        Assert.Equal(7, second.ChatRetention.MaxAgeDays);
        Assert.NotEqual(7, first.ChatRetention.MaxAgeDays);
        Assert.True(File.Exists(Path.Combine(Users, "standalone.p-2", "language")));
        Assert.False(File.Exists(Path.Combine(Users, "standalone", "language")));
    }

    [Theory]
    [InlineData(DataScope.ThisApp, null, "p-2")]
    [InlineData(DataScope.AllApps, null, "p-2")]
    [InlineData(DataScope.ThisApp, "p-2", null)]
    [InlineData(DataScope.AllApps, "p-2", null)]
    [InlineData(DataScope.AllApps, "p-2", "p-3")]
    public async Task A_removal_takes_only_the_one_in_use(DataScope scope, string? goes, string? stays)
    {
        using var going = OwnAi(goes).Build();
        using var staying = OwnAi(stays).Build();
        await (await going.StartSessionAsync()).SendAsync("one");
        await (await staying.StartSessionAsync()).SendAsync("two");

        await going.DeleteMyDataAsync(scope);

        Assert.Empty(await going.ListSessionsAsync());
        Assert.Single(await staying.ListSessionsAsync());
    }

    [Fact]
    public async Task Each_sees_the_others_as_own_ai_with_their_person_and_removes_one_only_when_it_is_named()
    {
        using var first = OwnAi(null).Build();
        using var second = OwnAi("p-2").Build();
        using var third = OwnAi("p-3").Build();
        foreach (var agent in new[] { first, second, third })
        {
            await (await agent.StartSessionAsync()).SendAsync("hello");
        }

        var others = await second.MyDataIdentitiesAsync(DataScope.AllApps);
        Assert.All(others, o => Assert.True(o.IsOwnAi && o.Server is null));
        Assert.Equal(new[] { null, "p-3" }, others.Select(o => o.Person).OrderBy(p => p, StringComparer.Ordinal));

        await second.DeleteMyDataAsync(DataScope.AllApps, new[] { others.Single(o => o.Person == "p-3") });

        Assert.Single(await first.ListSessionsAsync());
        Assert.False(Directory.Exists(Path.Combine(Users, "standalone.p-3")));
    }

    [Fact]
    public async Task One_answers_while_the_other_is_used_and_the_answer_is_kept_in_its_own_folder()
    {
        using var hold = new ManualResetEventSlim();
        using var reached = new ManualResetEventSlim();
        var slow = new OpenAiFake
        {
            Intercept = r =>
            {
                if (r.Url.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    reached.Set();
                    hold.Wait(TimeSpan.FromSeconds(20));
                }
                return null;
            },
        };
        using var first = OwnAi(null, slow).Build();
        using var second = OwnAi("p-2").Build();
        var chat = await first.StartSessionAsync();
        var running = Task.Run(() => chat.SendAsync("long work"));
        try
        {
            Assert.True(reached.Wait(TimeSpan.FromSeconds(20)));
            await (await second.StartSessionAsync()).SendAsync("quick question");
            Assert.False(running.IsCompleted);
        }
        finally
        {
            hold.Set();
        }
        await running;

        Assert.Single(await first.ListSessionsAsync());
        Assert.Single(await second.ListSessionsAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("../x")]
    [InlineData("a.b")]
    [InlineData("a:b")]
    [InlineData("P-2")]
    [InlineData("a b")]
    [InlineData("a_b")]
    [InlineData("ä")]
    [InlineData("a\n")]
    [InlineData("con")]
    [InlineData("lpt1")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123x")]
    public void A_name_that_could_reach_or_equal_another_folder_is_refused(string person)
    {
        Assert.Throws<ArgumentException>(() => OwnAi(person).Build());
        Assert.False(Directory.Exists(Users)); // refused before anything is made
    }
}
