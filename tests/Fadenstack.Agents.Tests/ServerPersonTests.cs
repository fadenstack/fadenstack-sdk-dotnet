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

    private static FadenstackAgent On(Uri server, Uri? api = null, string principal = Principal) => FadenstackAgent.CreateBuilder()
        .UseServer(server, new StaticTokenProvider("agent-token"), o =>
        {
            o.HttpClient = new HttpClient(new Gateway { Principal = principal }.Server);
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
        // A flag in a folder kept in place (put back by hand, say) tells of nothing that is there, and asking never fails.
        Directory.CreateDirectory(Path.Combine(earlier, "notices"));
        File.WriteAllText(PersonFolderPreparer.OtherAddressNoticeFile(earlier), "");
        Assert.False(agent.EarlierDataOtherAddress);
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

    [Fact]
    public async Task Once_an_app_with_an_api_address_recorded_the_gateway_an_app_without_one_keeps_the_folder_too()
    {
        // IT set an API address for one app (Office) and none for another (Desktop) on the same server. The first app's 0.3.4 record
        // names only the API address; its first 0.3.5 start adds the gateway, and the second app then knows the record is its server's.
        var earlier = Path.Combine(Users, "u-1");
        Directory.CreateDirectory(Path.Combine(earlier, "apps"));
        var own = Path.Combine(earlier, "apps", Gateway.Slug + ".json");
        File.WriteAllText(own, "{\"app\":\"" + Gateway.Slug + "\",\"server\":\"" + ApiOfA.AbsoluteUri + "\"}");
        File.WriteAllText(Path.Combine(earlier, "apps", "desktop.json"), "{\"app\":\"Desktop\",\"server\":\"https://a.example/\"}");
        using (var withApi = On(A, ApiOfA))
        {
            await withApi.StartAsync();
            Assert.Equal(earlier, FadenstackPaths.UserFolder(withApi.Profile.Principal!.UserId));
        }
        using (var record = System.Text.Json.JsonDocument.Parse(File.ReadAllText(own)))
        {
            Assert.Equal((ApiOfA.AbsoluteUri, A.AbsoluteUri),
                (record.RootElement.GetProperty("server").GetString(), record.RootElement.GetProperty("gateway").GetString()));
        }
        PersonFolderPreparer.ResetForTests(); // the second app is another process: it does not know the API address
        using var without = On(A);

        await without.StartAsync();

        Assert.Equal(earlier, FadenstackPaths.UserFolder(without.Profile.Principal!.UserId));
        Assert.Empty(Directory.GetDirectories(Users, "aside.*"));
        Assert.False(without.EarlierDataSetAside);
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

    [Fact]
    public async Task Each_app_tells_of_data_for_another_address_until_its_own_OK_and_none_once_it_was_removed()
    {
        using (var a = On(A))
        {
            await a.StartSessionAsync();
        }
        PersonFolderPreparer.ResetForTests();
        using (var b = On(B))
        {
            await b.StartAsync();
            Assert.True(b.EarlierDataOtherAddress);
            b.AcknowledgeEarlierDataOtherAddress();
        }
        PersonFolderPreparer.ResetForTests();
        using (var other = AppOn(B)) // another app of the same person: its own notice
        {
            await other.StartAsync();
            Assert.True(other.EarlierDataOtherAddress);
        }
        PersonFolderPreparer.ResetForTests();
        using (var onA = On(A)) // the person signs in at the earlier address again and removes all of it there
        {
            await onA.StartAsync();
            await onA.DeleteMyDataAsync(DataScope.AllApps);
        }
        PersonFolderPreparer.ResetForTests();
        using var again = AppOn(B);
        await again.StartAsync();
        Assert.False(again.EarlierDataOtherAddress); // what it would tell of is gone, though this app never said OK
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

    [Theory]
    [InlineData(DataScope.ThisApp)] // "Remove my data..."
    [InlineData(DataScope.AllApps)] // "Remove all my Fadenstack data on this device..."
    public async Task Remove_my_data_offers_a_folder_whose_records_cannot_be_read_and_takes_it_only_once_ticked(DataScope scope)
    {
        // Compliance, 22 Dec 2026: records that cannot be read, or name no address, name nothing; the folder is still offered, unticked.
        var other = Path.Combine(Users, "s." + FadenstackPaths.ServerKey(new Uri("https://third.example")) + ".u-1");
        Directory.CreateDirectory(Path.Combine(other, "sessions", Gateway.Slug));
        File.WriteAllText(Path.Combine(other, "sessions", Gateway.Slug, "older.jsonl"), "{}\n");
        Directory.CreateDirectory(Path.Combine(other, "apps"));
        File.WriteAllText(Path.Combine(other, "apps", "broken.json"), "{not json");
        File.WriteAllBytes(Path.Combine(other, "apps", "bytes.json"), [0x7B, 0x22, 0x73, 0x65, 0x72, 0x76, 0x65, 0x72, 0x22, 0x3A, 0x22, 0xFF, 0x22, 0x7D]); // {"server":"<not UTF-8>"}
        File.WriteAllText(Path.Combine(other, "apps", "odd.json"), "{\"app\":\"Odd\",\"server\":\"not a url\"}");
        using var a = On(A);
        await a.StartAsync();
        Assert.True(a.EarlierDataOtherAddress);

        var listed = Assert.Single(await a.MyDataIdentitiesAsync(scope));
        Assert.Null(listed.Server); // no address to name it by
        Assert.False(listed.SharesSignInWithCurrent);
        await a.DeleteMyDataAsync(scope); // nothing ticked
        Assert.True(Directory.Exists(other));

        var removed = await a.DeleteMyDataAsync(scope, [listed]);

        Assert.Equal(1, removed.OtherIdentitiesRemoved);
        Assert.False(File.Exists(Path.Combine(other, "sessions", Gateway.Slug, "older.jsonl")));
        Assert.Equal(scope == DataScope.ThisApp, Directory.Exists(other)); // "Remove my data" leaves what other apps kept there
    }

    private static string PrincipalOf(string tenant, string user) =>
        "{\"tenant_id\":\"" + tenant + "\",\"user_id\":\"" + user + "\",\"agent_id\":\"a-1\",\"device_id\":null}";

    // Data for another address (Compliance, 22 Dec 2026): only the same user id counts. Folders are keyed by the server and the user id, as
    // the design says, so another tenant's person with the same user id under another address counts too; the notice shows nothing of it.
    [Theory]
    [InlineData("t-1", "u-1", true)]
    [InlineData("t-2", "u-1", true)] // another tenant, the same user id
    [InlineData("t-1", "u-2", false)] // another user
    [InlineData("t-1", "xu-1", false)] // a user id that ends the same
    [InlineData("t-1", "u-1x", false)] // one that starts the same
    public async Task Server_B_tells_of_data_for_another_address_only_for_the_same_user_id(string tenant, string user, bool told)
    {
        using (var a = On(A))
        {
            await a.StartSessionAsync();
        }
        PersonFolderPreparer.ResetForTests();
        using var b = On(B, principal: PrincipalOf(tenant, user));

        await b.StartAsync();

        Assert.Equal(told, b.EarlierDataOtherAddress);
        Assert.False(b.EarlierDataSetAside);
        Assert.Empty(await b.ListSessionsAsync()); // A's chat stays A's
    }

    // A server that gives an id that looks like one the SDK keeps (s.<key>.<id>) gets it inside its own key, never another person's folder.
    [Theory]
    [InlineData(true)] // the id A's person u-1 is kept under
    [InlineData(false)] // the id B's own person u-1 is kept under
    public async Task A_server_that_gives_a_kept_looking_id_never_reaches_another_persons_data(bool asA)
    {
        string folderA, folderB;
        using (var a = On(A))
        {
            await a.StartSessionAsync();
            folderA = FadenstackPaths.UserFolder(a.Profile.Principal!.UserId);
        }
        using (var b = On(B))
        {
            await b.StartSessionAsync();
            folderB = FadenstackPaths.UserFolder(b.Profile.Principal!.UserId);
        }
        var forged = FadenstackPaths.ServerUserId(asA ? A : B, "u-1");
        PersonFolderPreparer.ResetForTests();
        using var hostile = On(B, principal: PrincipalOf("t-1", forged));

        await hostile.StartAsync();

        var principal = hostile.Profile.Principal!;
        Assert.Equal(forged, principal.ServerUserId); // the server still gets the id it gave
        Assert.Equal(FadenstackPaths.ServerUserId(B, forged), principal.UserId);
        var folder = FadenstackPaths.UserFolder(principal.UserId);
        Assert.NotEqual(folderA, folder);
        Assert.NotEqual(folderB, folder);
        Assert.StartsWith("s." + FadenstackPaths.ServerKey(B) + ".h.", Path.GetFileName(folder));
        Assert.Empty(await hostile.ListSessionsAsync());
        Assert.False(hostile.EarlierDataOtherAddress);
        Assert.False(hostile.EarlierDataSetAside);
        Assert.Single(Directory.GetFiles(Path.Combine(folderA, "sessions", Gateway.Slug))); // untouched, and no marker in either
        Assert.Single(Directory.GetFiles(Path.Combine(folderB, "sessions", Gateway.Slug)));
        Assert.False(File.Exists(Path.Combine(folderA, "shared-folder.marker")));
        Assert.False(File.Exists(Path.Combine(folderB, "shared-folder.marker")));
        Assert.Empty(Directory.GetDirectories(Users, "aside.*"));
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
