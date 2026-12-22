using Fadenstack.Agents.Sessions;
using Fadenstack.Auth;
using Fadenstack.Client.Tests;
using Fadenstack.Mcp;
using Fadenstack.Storage;
using Fadenstack.Tools;
using Fadenstack.WebSearch;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// Two servers that give the same user id are two people on this device: each one's chats, "Allow always", MCP list with its header
/// values and web search key stay in its own folder, keyed by the server (OWASP ASVS 5.0 V8.2.2). The SDK keeps the server's id beside
/// the kept one, and the dispatch check answers for the same person the profile names.
/// </summary>
[Collection(PathsCollection.Name)]
public sealed class ServerPersonTests : IDisposable
{
    private const string Principal = """{"tenant_id":"t-1","user_id":"u-1","agent_id":"a-1","device_id":null}""";
    private static readonly Uri A = new("https://a.example");
    private static readonly Uri B = new("https://b.example");
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-server-persons-" + Guid.NewGuid().ToString("N"));

    public ServerPersonTests()
    {
        FadenstackPaths.RootForTests = _temporary;
        PersonFolderPreparer.ResetForTests();
        SecretProtection.ResetForTests();
        SecretProtection.Use(new FakeEncryptingProtector());
    }

    public void Dispose()
    {
        SecretProtection.ResetForTests();
        PersonFolderPreparer.ResetForTests();
        FadenstackPaths.RootForTests = null;
        if (Directory.Exists(_temporary))
        {
            Directory.Delete(_temporary, true);
        }
    }

    private static readonly Uri ApiOfA = new("https://api.a.example/backend");

    private static FadenstackAgent On(Uri server, Uri? api = null) => FadenstackAgent.CreateBuilder()
        .UseServer(server, new StaticTokenProvider("agent-token"), o =>
        {
            o.HttpClient = new HttpClient(new Gateway { Principal = Principal }.Server);
            o.ApiUrl = api;
        })
        .UseAgent(Gateway.Slug)
        .Build();

    private static string Users => Path.Combine(FadenstackPaths.DataRoot, "users");

    private static string[] RecordFiles(string folder) =>
        Directory.GetFiles(Path.Combine(folder, "apps"), "*.json").Select(f => Path.GetFileName(f)!).OrderBy(f => f, StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task The_kept_id_names_the_server_and_the_servers_own_id_stays_beside_it()
    {
        using var agent = On(A);
        await agent.StartAsync();

        var principal = agent.Profile.Principal!;
        Assert.Equal("s." + FadenstackPaths.ServerKey(A) + ".u-1", principal.UserId);
        Assert.Equal("u-1", principal.ServerUserId);
        Assert.Equal(("t-1", "a-1"), (principal.TenantId, principal.AgentId));
    }

    [Fact]
    public async Task The_key_comes_from_the_gateway_address_that_names_the_person_never_from_the_api_address()
    {
        // One person on one server, from an app that sets an API address and one that does not, has one folder.
        using var withApi = On(A, ApiOfA);
        await withApi.StartAsync();
        PersonFolderPreparer.ResetForTests();
        using var without = On(A);
        await without.StartAsync();

        Assert.Equal("s." + FadenstackPaths.ServerKey(A) + ".u-1", withApi.Profile.Principal!.UserId);
        Assert.Equal(withApi.Profile.Principal.UserId, without.Profile.Principal!.UserId);
    }

    [Fact]
    public async Task An_earlier_folder_with_records_of_the_api_and_the_gateway_address_is_kept_in_place()
    {
        var earlier = Path.Combine(Users, "u-1");
        EarlierFolder(earlier, ApiOfA.AbsoluteUri); // an app of an earlier version that set the API address recorded that one
        File.WriteAllText(Path.Combine(earlier, "apps", "desktop.json"), "{\"app\":\"Desktop\",\"server\":\"https://a.example/\"}");
        using var agent = On(A, ApiOfA);

        await agent.StartAsync();

        Assert.Equal(earlier, FadenstackPaths.UserFolder(agent.Profile.Principal!.UserId));
        Assert.Empty(Directory.GetDirectories(Users, "aside.*"));
        Assert.False(agent.EarlierDataSetAside);
    }

    [Fact]
    public async Task Without_its_api_address_an_app_cannot_tell_such_a_record_is_this_servers_and_sets_the_folder_aside()
    {
        var earlier = Path.Combine(Users, "u-1");
        EarlierFolder(earlier, ApiOfA.AbsoluteUri);
        File.WriteAllText(Path.Combine(earlier, "apps", "desktop.json"), "{\"app\":\"Desktop\",\"server\":\"https://a.example/\"}");
        using var agent = On(A);

        await agent.StartAsync();

        Assert.NotEqual(earlier, FadenstackPaths.UserFolder(agent.Profile.Principal!.UserId));
        Assert.Single(Directory.GetDirectories(Users, "aside.*"));
        Assert.True(agent.EarlierDataSetAside);
    }

    [Theory]
    [InlineData(null, true)] // no record: set aside
    [InlineData("https://b.example/", false)] // another server's only: untouched
    public async Task The_folder_is_decided_on_the_earlier_records_before_this_app_writes_its_own(string? server, bool setAside)
    {
        var earlier = Path.Combine(Users, "u-1");
        EarlierFolder(earlier, server ?? "");
        if (server is null)
        {
            Directory.Delete(Path.Combine(earlier, "apps"), true);
            Directory.CreateDirectory(Path.Combine(earlier, "apps"));
        }
        var before = RecordFiles(earlier);
        using var agent = On(A);

        await agent.StartAsync();

        var folder = FadenstackPaths.UserFolder(agent.Profile.Principal!.UserId);
        var left = setAside ? Assert.Single(Directory.GetDirectories(Users, "aside.*")) : earlier;
        Assert.Equal(!setAside, Directory.Exists(earlier));
        Assert.Equal(before, RecordFiles(left)); // this app's record went to the person's own folder, never into the earlier one
        Assert.NotEqual(earlier, folder);
        Assert.NotEmpty(RecordFiles(folder));
        Assert.Equal(setAside, agent.EarlierDataSetAside);
    }

    [Fact]
    public async Task Server_B_never_sees_what_server_A_kept_for_the_same_user_id()
    {
        string folderA;
        using (var a = On(A))
        {
            await a.StartSessionAsync();
            await a.ApprovalStore.AddAsync(Gateway.Slug, new StoredApproval("read_page", ToolClass.Read, DateTimeOffset.UtcNow));
            var id = a.Profile.Principal!.UserId;
            Assert.True(McpServerStore.ForUser(id).Add(new McpServerEntry
            {
                Label = "intranet", Url = "https://mcp.a.example/mcp", Headers = [new McpSecretPair("Authorization", "Bearer a-only")],
            }).IsValid);
            WebSearchStore.ForUser(id).SetBraveKey("brave-a-only");
            folderA = FadenstackPaths.UserFolder(id);
        }

        using var b = On(B);
        await b.StartAsync();
        var idB = b.Profile.Principal!.UserId;

        Assert.NotEqual(folderA, FadenstackPaths.UserFolder(idB));
        Assert.Empty(await b.ListSessionsAsync());
        Assert.Empty(await b.ApprovalStore.ListAsync(Gateway.Slug));
        Assert.Empty(McpServerStore.ForUser(idB).Entries);
        Assert.False(WebSearchStore.ForUser(idB).HasBraveKey);
        Assert.False(b.EarlierDataSetAside); // A's folder is A's: nothing of it is moved or opened for B
        Assert.Single(Directory.GetFiles(Path.Combine(folderA, "sessions", Gateway.Slug)));
    }

    /// <summary>An earlier version's folder of <paramref name="folder"/>: a chat and one app record naming <paramref name="server"/>.</summary>
    private static void EarlierFolder(string folder, string server)
    {
        Directory.CreateDirectory(Path.Combine(folder, "apps"));
        File.WriteAllText(Path.Combine(folder, "apps", "older-app.json"), "{\"app\":\"Older app\",\"server\":\"" + server + "\"}");
        Directory.CreateDirectory(Path.Combine(folder, "sessions", Gateway.Slug));
        File.WriteAllText(Path.Combine(folder, "sessions", Gateway.Slug, "older.jsonl"), "{}\n");
    }

    [Theory]
    [InlineData(DataScope.AllApps)]
    [InlineData(DataScope.ThisApp)]
    public async Task Once_its_folder_went_a_kept_earlier_folder_another_servers_app_made_anew_is_not_taken_up(DataScope scope)
    {
        var earlier = Path.Combine(FadenstackPaths.DataRoot, "users", "u-1");
        EarlierFolder(earlier, "https://a.example/");
        using var agent = On(A);
        await agent.StartSessionAsync();
        var kept = agent.Profile.Principal!.UserId;
        Assert.Equal(earlier, FadenstackPaths.UserFolder(kept)); // kept in place: every record names this server
        Assert.Equal(2, Directory.GetFiles(Path.Combine(earlier, "sessions", Gateway.Slug)).Length); // this chat went beside the earlier one

        File.Delete(Path.Combine(earlier, "apps", "older-app.json")); // the older app went before: this app is the folder's last
        await agent.DeleteMyDataAsync(scope);
        Assert.False(Directory.Exists(earlier));

        EarlierFolder(earlier, "https://b.example/"); // an app of an earlier version, signed in to B with the same id, makes it anew

        Assert.NotEqual(earlier, FadenstackPaths.UserFolder(kept));
        Assert.Empty(await agent.ListSessionsAsync());
    }

    [Fact]
    public async Task Server_B_tells_of_earlier_data_for_another_address_and_Remove_my_data_names_it_by_that_address()
    {
        using (var a = On(A))
        {
            await a.StartSessionAsync();
        }
        PersonFolderPreparer.ResetForTests();
        using var b = On(B);

        await b.StartAsync();

        Assert.True(b.EarlierDataOtherAddress);
        Assert.False(b.EarlierDataSetAside);
        var other = Assert.Single(await b.MyDataIdentitiesAsync(DataScope.AllApps));
        Assert.Equal(new Uri("https://a.example/"), other.Server);
        Assert.False(other.IsSetAside);
        b.AcknowledgeEarlierDataOtherAddress();
        Assert.False(b.EarlierDataOtherAddress);
        b.AcknowledgeEarlierDataOtherAddress(); // gone already: no error
    }

    private const string TestApp = "Test app";

    private static FadenstackAgent AppOn(Uri server) => FadenstackAgent.CreateBuilder()
        .UseServer(server, new StaticTokenProvider("agent-token"), o => o.HttpClient = new HttpClient(new Gateway { Principal = Principal }.Server))
        .UseAgent(Gateway.Slug)
        .DescribeApp(new AppDescription { Name = TestApp, Version = "1.0" })
        .Build();

    /// <summary>
    /// The data "Remove my data" offers that this server's person did not open: the same id's folder from an earlier version whose records
    /// name only server B, the same id under a third address (users/s.&lt;third key&gt;.u-1), and a folder set aside earlier.
    /// </summary>
    private static async Task<(string Plain, string Third, string Aside)> NotOpenedAsync()
    {
        var plain = Path.Combine(Users, "u-1");
        Directory.CreateDirectory(Path.Combine(plain, "sessions", Gateway.Slug));
        File.WriteAllText(Path.Combine(plain, "sessions", Gateway.Slug, "older.jsonl"), "{}\n");
        MyDataApps.TryRecord(plain, TestApp, Gateway.Slug, DateTimeOffset.UtcNow, server: B);
        using (var third = AppOn(new Uri("https://third.example")))
        {
            await third.StartSessionAsync();
        }
        var aside = Path.Combine(Users, "aside.20261201T000000Z.u-1");
        Directory.CreateDirectory(Path.Combine(aside, "sessions", "another-agent"));
        File.WriteAllText(Path.Combine(aside, "sessions", "another-agent", "s0.jsonl"), "{}\n");
        PersonFolderPreparer.ResetForTests();
        return (plain, Path.Combine(Users, "s." + FadenstackPaths.ServerKey(new Uri("https://third.example")) + ".u-1"), aside);
    }

    [Theory]
    [InlineData(DataScope.ThisApp)] // "Remove my data..."
    [InlineData(DataScope.AllApps)] // "Remove all my Fadenstack data on this device..."
    public async Task Remove_my_data_offers_each_folder_it_did_not_open_on_its_own_by_its_old_address_and_takes_none_unticked(DataScope scope)
    {
        // Earlier data the SDK did not open stays in reach of the person, in either removal (GDPR Art. 17; OWASP ASVS 5.0 V14).
        var (plain, third, aside) = await NotOpenedAsync();
        using var a = AppOn(A);
        await a.StartAsync();
        Assert.True(a.EarlierDataOtherAddress);

        var listed = await a.MyDataIdentitiesAsync(scope);

        Assert.Equal(new[] { "b.example", "third.example" }, listed.Where(i => !i.IsSetAside).Select(i => i.Server!.Host).OrderBy(h => h, StringComparer.Ordinal));
        var setAside = Assert.Single(listed, i => i.IsSetAside);
        Assert.Null(setAside.Server);
        Assert.Equal(3, listed.Count); // each its own choice
        Assert.All(listed, i => Assert.False(i.SharesSignInWithCurrent));

        await a.DeleteMyDataAsync(scope); // nothing ticked: only the identity in use

        Assert.True(Directory.Exists(plain));
        Assert.True(Directory.Exists(third));
        Assert.True(Directory.Exists(aside));
    }

    [Theory]
    [InlineData(DataScope.ThisApp)] // "Remove my data..."
    [InlineData(DataScope.AllApps)] // "Remove all my Fadenstack data on this device..."
    public async Task Remove_my_data_takes_a_folder_it_did_not_open_once_ticked_and_leaves_the_others(DataScope scope)
    {
        var (plain, third, aside) = await NotOpenedAsync();
        using var a = AppOn(A);
        await a.StartAsync();
        var listed = await a.MyDataIdentitiesAsync(scope);

        var once = await a.DeleteMyDataAsync(scope, listed.Where(i => i.Server?.Host == "b.example").ToArray());

        Assert.Equal(1, once.OtherIdentitiesRemoved);
        Assert.False(Directory.Exists(plain));
        Assert.True(Directory.Exists(third));
        Assert.True(Directory.Exists(aside));

        var rest = await a.DeleteMyDataAsync(scope, (await a.MyDataIdentitiesAsync(scope)).ToArray());

        Assert.Equal(2, rest.OtherIdentitiesRemoved);
        Assert.False(Directory.Exists(third));
        Assert.False(Directory.Exists(aside));
    }

    [Fact]
    public async Task The_same_server_finds_its_data_again()
    {
        using (var first = On(A))
        {
            await first.StartSessionAsync();
        }
        PersonFolderPreparer.ResetForTests();

        using var again = On(new Uri("https://A.example:443/"));
        await again.StartAsync();

        Assert.Single(await again.ListSessionsAsync());
    }
}
