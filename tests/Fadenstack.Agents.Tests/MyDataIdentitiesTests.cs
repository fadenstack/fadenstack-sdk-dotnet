using Fadenstack.Auth;
using Fadenstack.Client.Tests;
using Fadenstack.Storage;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// "Remove my data" also offers this OS account's other identities (owner, 20 Nov 2026; the apps session found the own AI's 85 chats
/// left after a removal while signed in to a server): the own AI and earlier server accounts are listed, named by the own AI or the
/// server's address, never the one in use; only the ticked ones lose data, in the scope chosen; an identity a fresh listing does not
/// hold is refused before anything goes; the host learns which ones went. u-1 is the identity in use; the others are written to disk
/// as an app writes them.
/// </summary>
[Collection(PathsCollection.Name)]
public sealed class MyDataIdentitiesTests : IDisposable
{
    private const string Principal = """{"tenant_id":"t-1","user_id":"u-1","agent_id":"a-1","device_id":null}""";
    private const string AppA = "Word add-in";
    private const string AppB = "Desktop agent";
    private const string AgentB = "desktop-assistant";
    private static readonly Uri Earlier = new("https://ai.example.test/");
    private static readonly DateTimeOffset LongAgo = new(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-identities-" + Guid.NewGuid().ToString("N"));

    public MyDataIdentitiesTests()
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

    private static FadenstackAgent AgentA(Func<HostDataRemoval, CancellationToken, Task<int>>? host = null)
    {
        var builder = FadenstackAgent.CreateBuilder()
            .UseServer(new Uri("https://faden.test"), new StaticTokenProvider("agent-token"),
                o => o.HttpClient = new HttpClient(new Gateway { Principal = Principal }.Server))
            .UseAgent(Gateway.Slug)
            .DescribeApp(new AppDescription { Name = AppA, Version = "1.0" });
        return (host is null ? builder : builder.UseHostDataRemoval(host)).Build();
    }

    /// <summary>Chats of <paramref name="agent"/> in a user's folder, as the file session store writes them.</summary>
    private static void Chats(string user, string agent, int count)
    {
        var folder = Path.Combine(FadenstackPaths.UserFolder(user), "sessions", FadenstackPaths.SafeName(agent));
        Directory.CreateDirectory(folder);
        for (var i = 0; i < count; i++)
        {
            File.WriteAllText(Path.Combine(folder, $"s{i}.jsonl"), "{}\n");
        }
    }

    /// <summary>The own AI (3 chats of app A), u-2 on a server app A recorded (2 chats), u-3 from before 0.3.1 (1 chat, no record), u-4 with app B only.</summary>
    private static void Seed()
    {
        Chats("standalone", Gateway.Slug, 3);
        MyDataApps.TryRecord(FadenstackPaths.UserFolder("standalone"), AppA, Gateway.Slug, DateTimeOffset.UtcNow);
        Chats("u-2", Gateway.Slug, 2);
        MyDataApps.TryRecord(FadenstackPaths.UserFolder("u-2"), AppA, Gateway.Slug, DateTimeOffset.UtcNow, server: Earlier);
        Chats("u-3", Gateway.Slug, 1);
        Directory.SetLastWriteTimeUtc(Path.Combine(FadenstackPaths.UserFolder("u-3"), "sessions"), LongAgo.UtcDateTime);
        Chats("u-4", AgentB, 4);
        MyDataApps.TryRecord(FadenstackPaths.UserFolder("u-4"), AppB, AgentB, LongAgo);
    }

    private static bool Has(string user) => Directory.Exists(FadenstackPaths.UserFolder(user));

    [Fact]
    public async Task This_apps_removal_lists_the_own_AI_first_then_the_server_accounts_and_never_the_identity_in_use()
    {
        using var agent = AgentA();
        await agent.StartAsync();
        Seed();

        var listed = await agent.MyDataIdentitiesAsync(DataScope.ThisApp);

        Assert.Equal(new[] { "standalone", "u-2", "u-3" }, listed.Select(i => i.Folder));
        Assert.Equal((true, (Uri?)null, 3), (listed[0].IsOwnAi, listed[0].Server, listed[0].Chats));
        Assert.Equal((false, Earlier, 2), (listed[1].IsOwnAi, listed[1].Server, listed[1].Chats));
        Assert.Equal((false, (Uri?)null, 1), (listed[2].IsOwnAi, listed[2].Server, listed[2].Chats)); // an earlier connection: no address
        Assert.Equal(LongAgo, listed[2].LastSeen);
        Assert.All(listed, i => Assert.Equal(new[] { Gateway.Slug }, i.Agents));
    }

    [Fact]
    public async Task Removing_everything_lists_every_identity_with_data_and_counts_all_their_chats()
    {
        using var agent = AgentA();
        await agent.StartAsync();
        Seed();

        var listed = await agent.MyDataIdentitiesAsync(DataScope.AllApps);

        Assert.Equal(new[] { "standalone", "u-2", "u-3", "u-4" }, listed.Select(i => i.Folder));
        Assert.Equal(4, listed.Single(i => i.Folder == "u-4").Chats);
    }

    [Fact]
    public async Task Only_the_ticked_identity_loses_this_apps_data_and_the_others_keep_theirs()
    {
        using var agent = AgentA();
        await agent.StartAsync();
        Seed();
        var ticked = (await agent.MyDataIdentitiesAsync(DataScope.ThisApp)).Single(i => i.Server == Earlier);

        var deletion = await agent.DeleteMyDataAsync(DataScope.ThisApp, new[] { ticked });

        Assert.Equal(1, deletion.OtherIdentitiesRemoved);
        Assert.False(Has("u-2")); // no other app used its data: all of it went
        Assert.Equal(3, MyDataApps.Chats(FadenstackPaths.UserFolder("standalone"), null)); // not ticked: kept
        Assert.Equal(1, MyDataApps.Chats(FadenstackPaths.UserFolder("u-3"), null));
        Assert.Equal(4, MyDataApps.Chats(FadenstackPaths.UserFolder("u-4"), null));
    }

    [Fact]
    public async Task A_ticked_identity_keeps_another_apps_data_when_only_this_apps_goes()
    {
        using var agent = AgentA();
        await agent.StartAsync();
        Chats("u-5", Gateway.Slug, 2);
        MyDataApps.TryRecord(FadenstackPaths.UserFolder("u-5"), AppA, Gateway.Slug, DateTimeOffset.UtcNow, server: Earlier);
        Chats("u-5", AgentB, 3);
        MyDataApps.TryRecord(FadenstackPaths.UserFolder("u-5"), AppB, AgentB, DateTimeOffset.UtcNow, server: Earlier);
        var ticked = Assert.Single(await agent.MyDataIdentitiesAsync(DataScope.ThisApp));

        await agent.DeleteMyDataAsync(DataScope.ThisApp, new[] { ticked });

        Assert.Equal(0, MyDataApps.Chats(FadenstackPaths.UserFolder("u-5"), new[] { Gateway.Slug }));
        Assert.Equal(3, MyDataApps.Chats(FadenstackPaths.UserFolder("u-5"), new[] { AgentB })); // app B's stays
    }

    [Fact]
    public async Task Removing_everything_takes_the_ticked_identities_whole_folder_and_only_theirs()
    {
        using var agent = AgentA();
        await agent.StartAsync();
        Seed();
        var listed = await agent.MyDataIdentitiesAsync(DataScope.AllApps);

        var deletion = await agent.DeleteMyDataAsync(DataScope.AllApps, listed.Where(i => i.Folder is "standalone" or "u-4").ToList());

        Assert.Equal(2, deletion.OtherIdentitiesRemoved);
        Assert.False(Has("standalone"));
        Assert.False(Has("u-4"));
        Assert.True(Has("u-2"));
        Assert.True(Has("u-3"));
    }

    [Theory]
    [InlineData("<in use>")] // the identity in use: its own removal is the plain one
    [InlineData(@"..\u-2")]
    [InlineData("../u-2")]
    [InlineData("nobody")]
    public async Task An_identity_a_fresh_listing_does_not_hold_is_refused_and_nothing_is_removed(string folder)
    {
        using var agent = AgentA();
        await agent.StartAsync();
        Seed();
        Chats(Gateway.Kept("u-1"), Gateway.Slug, 2);
        var name = folder == "<in use>" ? Gateway.PersonSegment("u-1") : folder;

        await Assert.ThrowsAsync<ArgumentException>(() => agent.DeleteMyDataAsync(DataScope.AllApps, new[] { new MyDataIdentity(name) }));

        Assert.True(Has(Gateway.Kept("u-1")));
        Assert.True(Has("u-2"));
        Assert.True(Has("standalone"));
    }

    [Fact]
    public async Task The_host_learns_which_identities_went_with_their_server_and_agents()
    {
        HostDataRemoval? told = null;
        using var agent = AgentA((removal, _) =>
        {
            told = removal;
            return Task.FromResult(0);
        });
        await agent.StartAsync();
        Seed();
        var ticked = (await agent.MyDataIdentitiesAsync(DataScope.ThisApp)).Where(i => i.Server == Earlier).ToList();

        await agent.DeleteMyDataAsync(DataScope.ThisApp, ticked);

        Assert.NotNull(told);
        Assert.Equal(DataScope.ThisApp, told!.Scope);
        var gone = Assert.Single(told.OtherIdentities);
        Assert.Equal(Earlier, gone.Server);
        Assert.Equal(new[] { Gateway.Slug }, gone.Agents);

        told = null;
        await agent.DeleteMyDataAsync(DataScope.ThisApp); // the plain removal tells the host of no other identity
        Assert.Empty(told!.OtherIdentities);
    }

    [Fact]
    public async Task An_identity_this_app_ran_for_without_a_chat_still_names_its_agent_so_a_host_can_forget_the_sign_in()
    {
        using var agent = AgentA();
        await agent.StartAsync();
        MyDataApps.TryRecord(FadenstackPaths.UserFolder("u-6"), AppA, Gateway.Slug, DateTimeOffset.UtcNow, server: Earlier); // signed in, no chat

        var listed = Assert.Single(await agent.MyDataIdentitiesAsync(DataScope.ThisApp));

        Assert.Equal("u-6", listed.Folder);
        Assert.Equal(0, listed.Chats);
        Assert.Equal(new[] { Gateway.Slug }, listed.Agents);
    }

    [Fact]
    public async Task An_identity_on_the_server_in_use_is_marked_because_its_kept_sign_in_is_the_one_in_use()
    {
        using var agent = AgentA(); // connected to https://faden.test
        await agent.StartAsync();
        Seed();
        Chats("u-7", Gateway.Slug, 1);
        MyDataApps.TryRecord(FadenstackPaths.UserFolder("u-7"), AppA, Gateway.Slug, DateTimeOffset.UtcNow, server: new Uri("https://FADEN.test"));

        var listed = await agent.MyDataIdentitiesAsync(DataScope.AllApps);

        Assert.True(listed.Single(i => i.Folder == "u-7").SharesSignInWithCurrent);
        Assert.All(listed.Where(i => i.Folder != "u-7"), i => Assert.False(i.SharesSignInWithCurrent)); // another server, the own AI, no address
    }

    [Fact]
    public async Task The_host_learns_that_a_removed_identity_shares_the_sign_in_in_use()
    {
        HostDataRemoval? told = null;
        using var agent = AgentA((removal, _) =>
        {
            told = removal;
            return Task.FromResult(0);
        });
        await agent.StartAsync();
        Chats("u-7", Gateway.Slug, 1);
        MyDataApps.TryRecord(FadenstackPaths.UserFolder("u-7"), AppA, Gateway.Slug, DateTimeOffset.UtcNow, server: new Uri("https://faden.test/"));
        var ticked = await agent.MyDataIdentitiesAsync(DataScope.ThisApp);

        await agent.DeleteMyDataAsync(DataScope.ThisApp, ticked);

        Assert.True(Assert.Single(told!.OtherIdentities).SharesSignInWithCurrent);
    }

    [Fact]
    public async Task An_app_records_the_server_its_identity_uses_so_another_can_name_it()
    {
        using var agent = AgentA();

        await agent.StartAsync();

        Assert.Equal(new Uri("https://faden.test/"), MyDataApps.Recorded(Gateway.PersonFolder("u-1"), AppA).Server);
    }

    private sealed class Store : ITokenStore
    {
        public List<string> Deleted { get; } = new();

        public Task<TokenSet?> LoadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<TokenSet?>(null);

        public Task SaveAsync(string key, TokenSet tokens, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            Deleted.Add(key);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_host_forgets_a_ticked_identitys_sign_in_under_the_key_the_provider_keeps_it()
    {
        var store = new Store();

        await AgentTokenProvider.ForgetAsync(store, Earlier, Gateway.Slug);

        Assert.Equal(new[] { AgentTokenProvider.KeyOf(Earlier, Gateway.Slug) }, store.Deleted);
        await Assert.ThrowsAsync<ArgumentException>(() => AgentTokenProvider.ForgetAsync(store, new Uri("/relative", UriKind.Relative), Gateway.Slug));
    }

    [Theory]
    [InlineData(DataScope.ThisApp)]
    [InlineData(DataScope.AllApps)]
    public async Task Set_aside_and_marked_folders_are_offered_on_their_own_last_and_go_whole(DataScope scope)
    {
        // Earlier data the SDK left unopened stays in reach of "Remove my data", in either scope (GDPR Art. 17; OWASP ASVS 5.0 V14).
        using var agent = AgentA();
        await agent.StartAsync();
        Chats("u-2", Gateway.Slug, 2);
        MyDataApps.TryRecord(FadenstackPaths.UserFolder("u-2"), AppA, Gateway.Slug, DateTimeOffset.UtcNow, server: Earlier);
        var users = Path.Combine(FadenstackPaths.DataRoot, "users");
        foreach (var name in new[] { "aside.20261201T000000Z.u-9", "aside.20261202T000000Z.shared", "u-8" })
        {
            var sessions = Path.Combine(users, name, "sessions", AgentB); // another app's chats: still offered, the data is not opened
            Directory.CreateDirectory(sessions);
            File.WriteAllText(Path.Combine(sessions, "s0.jsonl"), "{}\n");
        }
        File.WriteAllText(Path.Combine(users, "u-8", "shared-folder.marker"), "marker");

        var listed = await agent.MyDataIdentitiesAsync(scope);

        Assert.Equal("u-2", listed[0].Folder);
        Assert.False(listed[0].IsSetAside);
        var aside = listed.Skip(1).ToList();
        Assert.Equal(new[] { "aside.20261201T000000Z.u-9", "aside.20261202T000000Z.shared", "u-8" }, aside.Select(i => i.Folder).OrderBy(f => f, StringComparer.Ordinal));
        Assert.All(aside, i => Assert.True(i.IsSetAside));
        Assert.All(aside, i => Assert.Null(i.Server));
        Assert.All(aside, i => Assert.Equal(1, i.Chats));
        Assert.All(aside, i => Assert.False(i.SharesSignInWithCurrent));

        var removed = await agent.DeleteMyDataAsync(scope, new[] { new MyDataIdentity("u-8"), new MyDataIdentity("aside.20261202T000000Z.shared") });

        Assert.Equal(2, removed.OtherIdentitiesRemoved);
        Assert.False(Directory.Exists(Path.Combine(users, "u-8")));
        Assert.False(Directory.Exists(Path.Combine(users, "aside.20261202T000000Z.shared")));
        Assert.True(File.Exists(Path.Combine(users, "aside.20261201T000000Z.u-9", "sessions", AgentB, "s0.jsonl"))); // not ticked: stays
        Assert.True(Has("u-2"));
    }
}
