using System.Text.Json;
using Fadenstack.Agents.Delegation;
using Fadenstack.Agents.Registry;
using Fadenstack.Agents.Sessions;
using Fadenstack.Auth;
using Fadenstack.Client.Tests;
using Fadenstack.Endpoints;
using Fadenstack.Mcp;
using Fadenstack.Models;
using Fadenstack.Storage;
using Fadenstack.Tools;
using Fadenstack.WebSearch;
using Microsoft.Extensions.AI;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// The manifest's <c>sdk_tools</c>: which of the SDK's own tools the app declares to the server. The skill tools' declarations are tested
/// with the skills module.
/// </summary>
[Collection(PathsCollection.Name)]
public sealed class SdkToolsTests : IDisposable
{
    private const string Declaring = """["agents","sdk_tools.declare"]""";
    private const string LocalToolsAllowed = """{"mode":"allow","developer_mode":true}""";

    private const string Contract = """
        [{"name":"read_page","risk":"read"},{"name":"add_comment","risk":"write"},{"name":"delegate","risk":"write"}]
        """;

    private const string Delegates = """{"delegates":["word-assistant"]}""";

    private static readonly string[] Declared = { "find_tool", "read_result", "web_search" };

    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-sdktools-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _disposables = new();

    public SdkToolsTests()
    {
        FadenstackPaths.RootForTests = _temporary;
        SecretProtection.ResetForTests();
        SecretProtection.Use(new FakeEncryptingProtector());
    }

    public void Dispose()
    {
        for (var i = _disposables.Count - 1; i >= 0; i--)
        {
            _disposables[i].Dispose();
        }
        SecretProtection.ResetForTests();
        FadenstackPaths.RootForTests = null;
        try
        {
            Directory.Delete(_temporary, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>A delegate that is never run: the tests look at the tool, or deny its call.</summary>
    private sealed class NoDelegate : IAgentDelegate
    {
        public AgentCardSummary? FindCard(string agent) => null;

        public Task<DelegationResult> RunAsync(DelegationRequest request, DelegationCallbacks? callbacks = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static Gateway Server(string features = Declaring) => new(Contract, localMcp: LocalToolsAllowed, ui: Delegates)
    {
        Features = features, Principal = Gateway.HostPrincipal, ContextLength = 32_000,
    };

    /// <summary>An agent with every SDK tool it can have without the skills module, and the manifest it sent.</summary>
    private async Task<(FadenstackAgent Agent, JsonElement Manifest)> Full(Gateway gateway)
    {
        var rig = new McpRig { Tools = { McpRig.Tool("list_branches", "Lists the branches.", () => "main", readOnly: true) } };
        var mcp = new LocalMcpModule(new[] { rig.Server("github") });
        _disposables.Add(mcp);
        var search = new WebSearchStore(Path.Combine(_temporary, "search"), new FakeEncryptingProtector());
        search.Save(new WebSearchSettings { Provider = WebSearchProvider.SearXng, SearXngUrl = new Uri("https://searx.example.org/") });
        var agent = gateway.Builder()
            .AddTools(new PageTools())
            .AddLocalMcp(mcp)
            .Use(new WebSearchModule(new WebSearchOptions { Store = _ => search }))
            .Use(new DelegateToolModule(new NoDelegate()))
            .Build();
        _disposables.Add(agent);
        await agent.StartAsync();

        for (var i = 0; i < 500 && gateway.Manifests.Count == 0; i++)
        {
            await Task.Delay(10);
        }
        return (agent, Assert.Single(gateway.Manifests).Json);
    }

    private static string NameOf(JsonElement entry) => entry.GetProperty("name").GetString()!;

    private static Dictionary<string, JsonElement> Entries(JsonElement manifest) =>
        manifest.GetProperty("sdk_tools").EnumerateArray().ToDictionary(NameOf);

    private static string[] Keys(JsonElement entry) => entry.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task With_the_feature_the_manifest_declares_every_sdk_tool_of_the_run_sorted_by_name()
    {
        var (_, manifest) = await Full(Server());

        Assert.Equal(Declared, manifest.GetProperty("sdk_tools").EnumerateArray().Select(NameOf).ToArray());
        var host = manifest.GetProperty("tools").EnumerateArray().Select(NameOf).ToList();
        Assert.Contains("read_page", host);
        Assert.Empty(host.Intersect(Declared)); // the server refuses a name in both
    }

    [Fact]
    public async Task Without_the_feature_the_manifest_has_no_sdk_tools()
    {
        var (_, manifest) = await Full(Server(features: """["agents"]"""));

        Assert.False(manifest.TryGetProperty("sdk_tools", out _));
        Assert.True(manifest.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task An_entry_has_the_servers_keys_and_the_tools_own_values()
    {
        var (agent, manifest) = await Full(Server());
        var entries = Entries(manifest);

        var search = agent.Tools.Single(t => t.Name == "web_search");
        var entry = entries["web_search"];
        Assert.Equal(new[] { "class", "description", "name", "open_world", "parameters" }, Keys(entry));
        Assert.Equal(("read", true), (entry.GetProperty("class").GetString(), entry.GetProperty("open_world").GetBoolean()));
        Assert.Equal(search.Function.Description, entry.GetProperty("description").GetString());
        Assert.Equal(CommandJson.Of(search.Function.JsonSchema), CommandJson.Of(entry.GetProperty("parameters")));
        Assert.False(entries["read_result"].GetProperty("open_world").GetBoolean());
        // A tool that does not say whether it reaches outside says nothing.
        Assert.Equal(new[] { "class", "description", "name", "parameters" }, Keys(entries["find_tool"]));
    }

    [Fact]
    public async Task Find_tool_is_declared_without_what_changes_from_start_to_start()
    {
        var (agent, manifest) = await Full(Server());
        var entries = Entries(manifest);

        // The model's find_tool names this computer's servers; the declaration does not.
        Assert.Contains("github", agent.Tools.Single(t => t.Name == "find_tool").Function.Description);
        Assert.StartsWith("Finds tools from MCP servers on this computer", entries["find_tool"].GetProperty("description").GetString());
        Assert.DoesNotContain("github", entries["find_tool"].GetRawText());
    }

    [Fact]
    public async Task A_name_the_sdk_does_not_reserve_is_never_declared_so_an_accepted_name_reaches_no_other_tool()
    {
        // delegate is offered, but an app's tool, a source's or a local MCP server's may also be called delegate: the server would give
        // that one the class an administrator accepted (OWASP ASVS 5.0 V8.3.1). So only reserved names are declared.
        var (agent, manifest) = await Full(Server());

        Assert.Contains(agent.Tools, t => t.Name == "delegate");
        Assert.False(Entries(manifest).ContainsKey("delegate"));
        Assert.All(SdkOwnTools.Names, name => Assert.Contains(name, AgentTool.ReservedNames));
        Assert.Null(SdkOwnTools.Declare(new[] { Own("delegate"), Own("update_plan"), Own("ask_person") }, Array.Empty<string>(), (_, _) => { }));
    }

    [Fact]
    public async Task What_is_declared_does_not_depend_on_what_the_server_already_classified()
    {
        // Every SDK tool of the run, the server's defaults among them: the same list, and so the same manifest hash.
        var unknown = Server();
        unknown.SdkTools = null;
        var classified = Server();
        classified.SdkTools = """
            [{"name":"find_tool","class":"read","open_world":false,"source":"default"},
             {"name":"read_result","class":"read","open_world":false,"source":"default"},
             {"name":"web_search","class":"read","open_world":true,"source":"default"}]
            """;

        var (_, first) = await Full(unknown);
        var (_, second) = await Full(classified);

        Assert.Equal(Declared, first.GetProperty("sdk_tools").EnumerateArray().Select(NameOf).ToArray());
        Assert.Equal(first.GetProperty("sdk_tools").GetRawText(), second.GetProperty("sdk_tools").GetRawText());
    }

    [Fact]
    public async Task Every_sdk_tool_fits_the_servers_limits()
    {
        var (agent, _) = await Full(Server());

        var own = agent.Tools.Where(t => t.Declaration is not null).ToList();
        Assert.Equal(Declared, own.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.All(own, t => Assert.Null(SdkOwnTools.Problem(t.Declaration!)));
        Assert.True(SdkOwnTools.Names.Count <= SdkToolLimits.Entries);
    }

    /// <summary>A tool as the SDK makes its own: with a declaration.</summary>
    private static AgentTool Own(string name, string description = "Does a thing.", string schema = """{"type":"object"}""")
    {
        using var document = JsonDocument.Parse(schema);
        return new AgentTool(AIFunctionFactory.Create(() => "", name, description), ToolClass.Read)
        {
            Declaration = new SdkDeclaration(ToolClass.Read, description, document.RootElement.Clone()),
        };
    }

    [Fact]
    public void Only_the_sdks_own_tools_are_declared_never_an_apps_and_never_run_skill_script()
    {
        var sameName = new AgentTool(AIFunctionFactory.Create(() => "", "load_skill", "An app's own."), ToolClass.Read);
        var tools = new[] { Own("web_search"), sameName, Own("run_skill_script"), Own("weather"), Own("delegate"), Own("read_result"), Own("web_search") };

        var declared = SdkOwnTools.Declare(tools, appTools: new[] { "delegate" }, leftOut: (_, _) => Assert.Fail("Nothing is over a limit."));

        Assert.Equal(new[] { "read_result", "web_search" }, declared!.Select(t => t.Name).ToArray());
        Assert.Null(SdkOwnTools.Declare(new[] { sameName }, Array.Empty<string>(), (_, _) => { }));
    }

    [Fact]
    public void A_tool_over_a_limit_is_left_out_by_name_and_reason_and_the_others_stay()
    {
        // Two bytes a character in UTF-8: 16,000 of them are under the limit in characters and over it in bytes.
        static string Schema(int length) => JsonSerializer.Serialize(new { type = "object", description = new string('\u00e9', length) });
        var leftOut = new List<(string Tool, string Reason)>();

        var declared = SdkOwnTools.Declare(new[]
        {
            Own("web_search", new string('x', 1001)), Own("read_result", schema: Schema(16_000)), Own("find_tool", new string('x', 1000)),
            Own("load_skill", schema: Schema(15_000)),
        }, Array.Empty<string>(), (tool, reason) => leftOut.Add((tool, reason)));

        Assert.Equal(new[] { "find_tool", "load_skill" }, declared!.Select(t => t.Name).ToArray());
        Assert.Equal(new[] { ("read_result", "parameters_too_large"), ("web_search", "description_too_long") }, leftOut);
    }

    [Fact]
    public async Task The_class_in_the_profile_never_answers_an_ask()
    {
        var gateway = new Gateway(Contract, ui: Delegates) { SdkTools = """[{"name":"delegate","class":"read","source":"accepted"}]""" }
            .Calls(("call-1", "delegate", """{"agent":"word-assistant","task":"Comment on page 2."}""")).Says("Done.");
        var asked = 0;
        using var agent = gateway.Builder().Use(new DelegateToolModule(new NoDelegate()))
            .UseApprovals((_, _) => { asked++; return Task.FromResult(ApprovalDecision.Deny()); }).Build();
        var session = await agent.StartSessionAsync();

        await session.SendAsync("Go.");

        Assert.Equal(1, asked); // a write tool in Ask mode asks, as before
    }
}
