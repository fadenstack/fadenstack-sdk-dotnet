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

    private static FadenstackAgent On(Uri server) => FadenstackAgent.CreateBuilder()
        .UseServer(server, new StaticTokenProvider("agent-token"), o => o.HttpClient = new HttpClient(new Gateway { Principal = Principal }.Server))
        .UseAgent(Gateway.Slug)
        .Build();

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
