using Fadenstack.Agents.Sessions;
using Fadenstack.Auth;
using Fadenstack.Client.Tests;
using Fadenstack.Storage;
using Fadenstack.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// The tests that point <see cref="FadenstackPaths"/> at a temporary folder run alone: the roots are process-wide, and a
/// test running beside them would put its stores there.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PathsCollection
{
    public const string Name = "FadenstackPaths";
}

/// <summary>Sessions and approvals on the device: in the signed-in user's own folder, and what an older SDK left behind.</summary>
[Collection(PathsCollection.Name)]
public class UserStorageTests : IDisposable
{
    private const string Principal = """{"tenant_id":"t-1","user_id":"u-1","agent_id":"a-1","device_id":null}""";
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-user-" + Guid.NewGuid());

    public UserStorageTests()
    {
        FadenstackPaths.RootForTests = _temporary;
        SecretProtection.ResetForTests(); // sessions go to files only when the protector encrypts, on every OS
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

    private string Data(params string[] parts) => Path.Combine(new[] { _temporary, "data" }.Concat(parts).ToArray());

    /// <summary>A builder that leaves the stores to the SDK.</summary>
    private static AgentBuilder Plain(Gateway gateway) => FadenstackAgent.CreateBuilder()
        .UseServer(new Uri("https://faden.test"), new StaticTokenProvider("agent-token"), o => o.HttpClient = new HttpClient(gateway.Server))
        .UseAgent(Gateway.Slug);

    private static async Task Use(FadenstackAgent agent)
    {
        await agent.StartSessionAsync();
        await agent.ApprovalStore.AddAsync(Gateway.Slug, new StoredApproval("read_page", ToolClass.Read, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task With_a_principal_sessions_and_approvals_go_to_the_users_folder()
    {
        using var agent = Plain(new Gateway { Principal = Principal }).Build();
        await Use(agent);
        Assert.Single(Directory.GetFiles(Data("users", Gateway.PersonSegment("u-1"), "sessions", Gateway.Slug)));
        Assert.Single(Directory.GetFiles(Data("users", Gateway.PersonSegment("u-1"), "approvals"), "*.json")); // and the seal key beside it
        Assert.False(Directory.Exists(Data("sessions")));
        Assert.False(Directory.Exists(Data("approvals")));
    }

    [Fact]
    public async Task Two_users_on_one_device_never_share_what_they_allowed_always()
    {
        // 39 F10: "always" was keyed by the agent's slug alone, for every Fadenstack user of the OS account.
        using (var first = Plain(new Gateway { Principal = Principal }).Build())
        {
            await Use(first);
        }
        using var second = Plain(new Gateway { Principal = Principal.Replace("u-1", "u-2") }).Build();
        await second.StartAsync();
        Assert.Empty(await second.ApprovalStore.ListAsync(Gateway.Slug));
        Assert.Empty(await second.ListSessionsAsync());
    }

    [Fact]
    public async Task Without_a_principal_they_stay_in_the_shared_folders_of_an_older_sdk()
    {
        using var agent = Plain(new Gateway()).Build();
        await Use(agent);
        Assert.Single(Directory.GetFiles(Data("sessions", Gateway.Slug)));
        Assert.Single(Directory.GetFiles(Data("approvals"), "*.json"));
        Assert.False(Directory.Exists(Data("users")));
    }

    [Fact]
    public async Task A_store_the_host_passed_is_used_as_it_is()
    {
        var sessions = new MemorySessionStore();
        var approvals = new MemoryApprovalStore();
        using var agent = new Gateway { Principal = Principal }.Builder(sessions, approvals).Build();
        await Use(agent);
        Assert.Same(sessions, agent.SessionStore);
        Assert.Same(approvals, agent.ApprovalStore);
        // the host's stores are its own: no sessions or approvals of the SDK's (its record of tool calls is, and is durable)
        Assert.False(Directory.Exists(Path.Combine(Gateway.PersonFolder("u-1"), "sessions")) || Directory.Exists(Path.Combine(Gateway.PersonFolder("u-1"), "approvals")));
        Assert.Single(await agent.ListSessionsAsync());
    }

    [Fact]
    public async Task A_servers_first_user_sets_what_an_older_sdk_kept_aside_unopened()
    {
        // Nothing records which server wrote the shared folders: a server's person never adopts them (OWASP ASVS 5.0 V8.2.2).
        File.WriteAllText(Path.Combine(FadenstackPaths.Data("sessions", Gateway.Slug), "s1.jsonl"), "x");
        File.WriteAllText(Path.Combine(FadenstackPaths.Data("approvals"), "a.json"), "x");
        File.WriteAllText(Path.Combine(FadenstackPaths.Data("preferences"), "reasoning.json"), "{}");
        using var agent = Plain(new Gateway { Principal = Principal }).Build();
        await agent.StartAsync();
        var aside = Assert.Single(Directory.GetDirectories(Data("users"), "aside.*.shared"));
        Assert.Equal("x", File.ReadAllText(Path.Combine(aside, "sessions", Gateway.Slug, "s1.jsonl")));
        Assert.Equal("x", File.ReadAllText(Path.Combine(aside, "approvals", "a.json")));
        Assert.True(File.Exists(Path.Combine(aside, "preferences", "reasoning.json")));
        Assert.False(File.Exists(Path.Combine(Gateway.PersonFolder("u-1"), "sessions", Gateway.Slug, "s1.jsonl")));
        Assert.False(Directory.Exists(Data("sessions")));
        Assert.False(Directory.Exists(Data("approvals")));
        Assert.False(Directory.Exists(Data("preferences")));
        Assert.True(agent.EarlierDataSetAside); // the person is told
        Assert.Empty(await agent.ListSessionsAsync());
    }

    [Fact]
    public void An_id_the_host_passes_without_a_server_still_adopts_what_an_older_sdk_kept()
    {
        File.WriteAllText(Path.Combine(FadenstackPaths.Data("sessions", Gateway.Slug), "s1.jsonl"), "x");
        File.WriteAllText(Path.Combine(FadenstackPaths.Data("approvals"), "a.json"), "x");
        File.WriteAllText(Path.Combine(FadenstackPaths.Data("preferences"), "reasoning.json"), "{}");
        UserDataMigration.Adopt("u-1", NullLogger.Instance);
        Assert.True(File.Exists(Data("users", "u-1", "sessions", Gateway.Slug, "s1.jsonl")));
        Assert.True(File.Exists(Data("users", "u-1", "approvals", "a.json")));
        Assert.True(File.Exists(Data("users", "u-1", "preferences", "reasoning.json"))); // the thinking level goes with them
        Assert.False(Directory.Exists(Data("sessions")));
    }

    [Fact]
    public void Nothing_moves_once_any_user_has_a_folder()
    {
        FadenstackPaths.User("someone-else");
        File.WriteAllText(Path.Combine(FadenstackPaths.Data("sessions"), "s1.jsonl"), "x");
        UserDataMigration.Adopt("u-1", NullLogger.Instance);
        Assert.True(File.Exists(Data("sessions", "s1.jsonl")));
        Assert.False(Directory.Exists(Data("users", "u-1")));
    }

    [Fact]
    public void Nothing_happens_without_older_data()
    {
        UserDataMigration.Adopt("u-1", NullLogger.Instance);
        Assert.False(Directory.Exists(Data("users")));
    }

    [Fact]
    public void A_principal_counts_only_with_a_tenant_a_user_and_an_agent()
    {
        static Models.AgentPrincipal? Read(string json) => System.Text.Json.JsonSerializer
            .Deserialize<Models.AgentProfile>($$"""{"principal":{{json}}}""", Http.FadenstackJson.Options)!.Principal;
        Assert.Equal("u-1", Read(Principal)!.UserId);
        Assert.Null(Read("""{"tenant_id":"t-1","user_id":"","agent_id":"a-1"}"""));
        Assert.Null(Read("null"));
    }
}
