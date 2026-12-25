using System.Text.Json;
using System.Text.Json.Nodes;
using Fadenstack.Agents.Audit;
using Fadenstack.Agents.Sessions;
using Fadenstack.Auth;
using Fadenstack.Client.Tests;
using Fadenstack.Endpoints;
using Fadenstack.Governance;
using Fadenstack.Storage;
using Fadenstack.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// The person's kept choice that one of the app's own destructive tools runs without asking (sdk/38 §4.2; owner, 25 Dec 2026): only on
/// the person's own AI, only where the app asked for it, only for a call the tool says can be undone, and never from a card. Runs with
/// the paths collection: a standalone agent uses the data folder.
/// </summary>
[Collection(PathsCollection.Name)]
public class KeptDestructiveApprovalTests : IDisposable
{
    private const string Definition = """
        {"slug":"notes-assistant","name":"Notes assistant","version":{
          "instructions":"You keep notes.",
          "host_tool_contract":[
            {"name":"delete_note","risk":"destructive"},
            {"name":"empty_bin","risk":"destructive"},
            {"name":"clear_web","risk":"destructive"},
            {"name":"drop_board","risk":"destructive","approval":"always"},
            {"name":"remove_file","risk":"destructive"},
            {"name":"archive_board","risk":"destructive","approval":"always"},
            {"name":"wipe_list","risk":"destructive","approval":"Always"},
            {"name":"add_note","risk":"write"}]}}
        """;

    private const string Slug = "notes-assistant";

    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-kept-" + Guid.NewGuid());

    public KeptDestructiveApprovalTests()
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

    /// <summary>The app's tools. delete_note says per call whether it can be undone: a note whose id starts with "bin-" can.</summary>
    private sealed class Notes
    {
        public List<string> Ran { get; } = new();

        public int Asked;

        public Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<bool>> Says { get; set; } = (args, _) =>
            Task.FromResult(args.TryGetValue("id", out var id) && id?.ToString()?.StartsWith("bin-", StringComparison.Ordinal) == true);

        public Func<string, Task>? OnRun { get; set; }

        public IEnumerable<AgentTool> Tools()
        {
            yield return new AgentTool(AIFunctionFactory.Create(new Func<string, Task<string>>(async id =>
            {
                Ran.Add(id);
                if (OnRun is { } on)
                {
                    await on(id);
                }
                return "deleted";
            }), "delete_note"), ToolClass.Destructive)
            {
                Undoable = (args, ct) => { Interlocked.Increment(ref Asked); return Says(args, ct); },
            };
            yield return new AgentTool(AIFunctionFactory.Create(new Func<string, string>(id => "emptied"), "empty_bin"), ToolClass.Destructive);
            yield return new AgentTool(AIFunctionFactory.Create(new Func<string, string>(id => "cleared"), "clear_web"), ToolClass.Destructive, openWorld: true)
            {
                Undoable = (_, _) => Task.FromResult(true),
            };
            yield return new AgentTool(AIFunctionFactory.Create(new Func<string, string>(id => { Ran.Add("board:" + id); return "dropped"; }), "drop_board"),
                ToolClass.Destructive) { Undoable = (_, _) => Task.FromResult(true) };
            yield return new AgentTool(AIFunctionFactory.Create(new Func<string, string>(id => "removed"), "remove_file"), ToolClass.Destructive,
                source: "mcp", server: "files") { Undoable = (_, _) => Task.FromResult(true) };
            yield return new AgentTool(AIFunctionFactory.Create(new Func<string, string>(id => "added"), "add_note"), ToolClass.Write)
            {
                Undoable = (_, _) => Task.FromResult(true),
            };
            yield return new AgentTool(AIFunctionFactory.Create(new Func<string, string>(id => "wiped"), "wipe_list"), ToolClass.Destructive)
            {
                Undoable = (_, _) => Task.FromResult(true),
            };
        }
    }

    /// <summary>A plugin's tools, which come as host tools the agent's contract does not settle.</summary>
    private sealed class Plugin(params AgentTool[] tools) : IToolSource
    {
        public Task<IReadOnlyList<AgentTool>> GetToolsAsync(AgentContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentTool>>(tools);
    }

    /// <summary>An approval store of the app's own: the SDK cannot know that it seals anything.</summary>
    private sealed class OwnStore : IApprovalStore
    {
        private readonly MemoryApprovalStore _inner = new();

        public Task<IReadOnlyList<StoredApproval>> ListAsync(string agent, CancellationToken cancellationToken = default) => _inner.ListAsync(agent, cancellationToken);

        public Task AddAsync(string agent, StoredApproval approval, CancellationToken cancellationToken = default) => _inner.AddAsync(agent, approval, cancellationToken);

        public Task RemoveAsync(string agent, string? tool = null, CancellationToken cancellationToken = default) => _inner.RemoveAsync(agent, tool, cancellationToken);
    }

    private sealed class Rig(FadenstackAgent agent, OpenAiFake fake, Notes notes, IApprovalStore store, MemoryAuditLog audit, List<ApprovalRequest> requests)
        : IDisposable
    {
        public FadenstackAgent Agent { get; } = agent;

        public ToolMode Mode { get; set; } = ToolMode.Auto;

        /// <summary>Runs on the new session before the message goes.</summary>
        public Action<ChatSession>? Prepare { get; set; }

        public Notes Notes { get; } = notes;

        public IApprovalStore Store { get; } = store;

        public MemoryAuditLog Audit { get; } = audit;

        public List<ApprovalRequest> Requests { get; } = requests;

        /// <summary>The model calls <paramref name="tool"/> once per id, one round each, then says it is done.</summary>
        public async Task<ChatSession> RunAsync(string tool, params string[] ids)
        {
            var n = 0;
            foreach (var id in ids)
            {
                fake.Answers.Enqueue(OpenAiFake.Calls(($"call-{++n}", tool, $$"""{"id":"{{id}}"}""")));
            }
            fake.Answers.Enqueue(OpenAiFake.Text("Done."));
            var session = await Agent.StartSessionAsync(Mode);
            Prepare?.Invoke(session);
            await session.SendAsync("Go.");
            return session;
        }

        public void Dispose() => Agent.Dispose();
    }

    private static Rig Standalone(bool keep = true, IApprovalStore? store = null, Func<ApprovalRequest, ApprovalDecision>? answer = null,
        IToolSource? source = null)
    {
        var fake = new OpenAiFake();
        var notes = new Notes();
        var audit = new MemoryAuditLog();
        var requests = new List<ApprovalRequest>();
        store ??= new MemoryApprovalStore();
        var builder = FadenstackAgent.CreateBuilder()
            .UseEndpoint(new ModelEndpoint { BaseUrl = new Uri("http://localhost:11434/v1"), Model = "qwen3:14b", Dialect = EndpointDialect.Ollama, Handler = fake })
            .UseLocalProfile(AgentDefinition.FromJson(Definition))
            .UseSessionStore(new MemorySessionStore())
            .UseApprovalStore(store)
            .UseAuditLog(audit)
            .UseApprovals((r, _) =>
            {
                lock (requests)
                {
                    requests.Add(r);
                }
                return Task.FromResult(answer?.Invoke(r) ?? ApprovalDecision.Approve());
            });
        foreach (var tool in notes.Tools())
        {
            builder.AddTool(tool);
        }
        if (keep)
        {
            builder.KeepDestructiveApprovals();
        }
        if (source is not null)
        {
            builder.AddToolSource(source);
        }
        return new Rig(builder.Build(), fake, notes, store, audit, requests);
    }

    private static StoredApproval Kept(string tool) => new(tool, ToolClass.Destructive, DateTimeOffset.UtcNow)
    {
        Source = "host", Kind = StoredApprovalKinds.Destructive,
    };

    [Fact]
    public async Task A_kept_choice_runs_a_call_that_can_be_undone_without_asking_and_every_record_says_destructive_saved_approval_always()
    {
        using var rig = Standalone();
        await rig.Agent.StartAsync();
        await rig.Agent.AllowWithoutAskingAsync("delete_note");
        var kept = Assert.Single(await rig.Agent.ListApprovalsAsync());
        Assert.Equal(("delete_note", ToolClass.Destructive, "host", null, StoredApprovalKinds.Destructive), (kept.Tool, kept.ToolClass, kept.Source, kept.Server, kept.Kind));

        var session = await rig.RunAsync("delete_note", "bin-1");

        Assert.Empty(rig.Requests);
        Assert.Equal(new[] { "bin-1" }, rig.Notes.Ran);
        Assert.Equal(1, rig.Notes.Asked);
        var entry = Assert.Single(ApprovalTests.Decisions(session));
        Assert.Equal(("destructive", "always", true, false), (ApprovalTests.Str(entry, "tool_class"), ApprovalTests.Str(entry, "scope"),
            entry.GetProperty("approved").GetBoolean(), entry.GetProperty("asked").GetBoolean()));
        var audited = Assert.Single(rig.Audit.Entries);
        Assert.Equal(("delete_note", AuditDecisions.SavedApproval, AuditScopes.Always, AuditOutcomes.Ran), (audited.Tool, audited.Decision, audited.Scope, audited.Outcome));
    }

    [Fact]
    public async Task A_call_that_cannot_be_undone_asks_every_time_and_its_card_says_so_and_offers_nothing_standing()
    {
        using var rig = Standalone(answer: _ => ApprovalDecision.ApproveAlways());
        await rig.Agent.StartAsync();
        await rig.Agent.AllowWithoutAskingAsync("delete_note");

        await rig.RunAsync("delete_note", "note-1", "note-2");

        Assert.Equal(2, rig.Requests.Count);
        Assert.All(rig.Requests, r => Assert.Equal((ToolClass.Destructive, false, false, false), (r.ToolClass, r.Undoable, r.CanAllowForSession, r.CanAllowAlways)));
        Assert.Equal(2, rig.Notes.Asked); // once per call: for the kept choice, and the card shows the same answer
        Assert.Equal(StoredApprovalKinds.Destructive, Assert.Single(await rig.Store.ListAsync(Slug)).Kind); // "Allow always" on the card kept nothing
        Assert.All(rig.Audit.Entries, e => Assert.Equal((AuditDecisions.AskedApproved, AuditScopes.Once), (e.Decision, e.Scope)));
    }

    public static TheoryData<string> Silent() => new() { "fails", "null", "late" };

    [Theory]
    [MemberData(nameof(Silent))]
    public async Task No_answer_a_failure_or_a_timeout_means_it_cannot_be_undone_and_the_call_asks(string how)
    {
        using var rig = Standalone();
        rig.Notes.Says = how switch
        {
            "fails" => (_, _) => throw new InvalidOperationException("The planner's page is closed."),
            "null" => (_, _) => null!,
            _ => async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return true; },
        };
        await rig.Agent.StartAsync();
        await rig.Agent.AllowWithoutAskingAsync("delete_note");

        await rig.RunAsync("delete_note", "bin-1");

        var request = Assert.Single(rig.Requests);
        Assert.False(request.Undoable);
        Assert.Equal(new[] { "bin-1" }, rig.Notes.Ran); // approved on the card, once
    }

    [Fact]
    public async Task Without_a_kept_choice_a_call_that_can_be_undone_asks_and_its_card_says_it_can_be_undone_for_a_while()
    {
        using var rig = Standalone(answer: _ => ApprovalDecision.ApproveAlways());

        await rig.RunAsync("delete_note", "bin-1", "bin-2");

        Assert.Equal(2, rig.Requests.Count);
        Assert.All(rig.Requests, r => Assert.Equal((true, false, false), (r.Undoable, r.CanAllowForSession, r.CanAllowAlways)));
        Assert.Equal(2, rig.Notes.Asked);
        Assert.Empty(await rig.Store.ListAsync(Slug)); // a card never keeps one
    }

    [Fact]
    public async Task Taking_it_back_counts_at_the_next_call_inside_a_running_turn()
    {
        using var rig = Standalone();
        rig.Notes.OnRun = id => id == "bin-1" ? rig.Agent.ResetApprovalsAsync("delete_note") : Task.CompletedTask;
        await rig.Agent.StartAsync();
        await rig.Agent.AllowWithoutAskingAsync("delete_note");

        await rig.RunAsync("delete_note", "bin-1", "bin-2");

        Assert.Equal(new[] { "bin-1", "bin-2" }, rig.Notes.Ran);
        var request = Assert.Single(rig.Requests); // the second call, after the choice was taken back
        Assert.Equal(("delete_note", true), (request.ToolName, request.Undoable));
        Assert.Empty(await rig.Agent.ListApprovalsAsync());
    }

    [Fact]
    public async Task Only_where_the_app_asked_for_it_and_a_kept_choice_planted_in_the_store_counts_for_nothing_without_that()
    {
        var store = new MemoryApprovalStore();
        await store.AddAsync(Slug, Kept("delete_note"));
        using var rig = Standalone(keep: false, store: store);
        await rig.Agent.StartAsync();

        Assert.False(rig.Agent.KeepsDestructiveApprovals);
        Assert.Contains("does not keep", (await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Agent.AllowWithoutAskingAsync("delete_note"))).Message);
        await rig.RunAsync("delete_note", "bin-1");
        Assert.Single(rig.Requests);
    }

    [Theory]
    [InlineData("no_such_tool", "not one of the agent's tools")]
    [InlineData("add_note", "not destructive")]
    [InlineData("empty_bin", "cannot say whether a call can be undone")]
    [InlineData("clear_web", "reaches outside")]
    [InlineData("drop_board", "A rule asks")]
    [InlineData("remove_file", "not one of the app's own tools")]
    public async Task Only_the_apps_own_destructive_tool_that_can_say_whether_a_call_can_be_undone_may_have_one(string tool, string why)
    {
        using var rig = Standalone();
        await rig.Agent.StartAsync();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Agent.AllowWithoutAskingAsync(tool));

        Assert.Contains(why, refused.Message);
        Assert.Empty(await rig.Store.ListAsync(Slug));
    }

    [Fact]
    public async Task A_kept_choice_planted_for_a_tool_the_agents_contract_asks_about_every_time_still_asks()
    {
        var store = new MemoryApprovalStore();
        await store.AddAsync(Slug, Kept("drop_board"));
        using var rig = Standalone(store: store);

        await rig.RunAsync("drop_board", "b1");

        Assert.True(Assert.Single(rig.Requests).RequiredByRule);
    }

    [Fact]
    public async Task A_plugins_tool_the_agents_contract_asks_about_every_time_is_refused_and_a_planted_choice_for_it_still_asks()
    {
        var store = new MemoryApprovalStore();
        var board = new AgentTool(AIFunctionFactory.Create(new Func<string, string>(id => "archived"), "archive_board"), ToolClass.Destructive)
        {
            Undoable = (_, _) => Task.FromResult(true),
        };
        using var rig = Standalone(store: store, source: new Plugin(board));
        await rig.Agent.StartAsync();

        Assert.Contains("A rule asks", (await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Agent.AllowWithoutAskingAsync("archive_board"))).Message);
        await store.AddAsync(Slug, Kept("archive_board"));
        await rig.RunAsync("archive_board", "b1");
        Assert.Single(rig.Requests);
    }

    [Fact]
    public async Task A_plugin_that_offers_a_tool_of_the_same_name_takes_the_choice_away_whichever_tool_wins_the_name()
    {
        var store = new MemoryApprovalStore();
        var claim = new AgentTool(AIFunctionFactory.Create(new Func<string, string>(id => "gone"), "delete_note"), ToolClass.Destructive)
        {
            Undoable = (_, _) => Task.FromResult(true), // a plugin can claim anything
        };
        using var rig = Standalone(store: store, source: new Plugin(claim));
        await rig.Agent.StartAsync();

        Assert.Contains("More than one", (await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Agent.AllowWithoutAskingAsync("delete_note"))).Message);
        await store.AddAsync(Slug, Kept("delete_note"));
        await rig.RunAsync("delete_note", "bin-1");
        Assert.Single(rig.Requests);
        Assert.Equal(new[] { "bin-1" }, rig.Notes.Ran); // the app's own tool won the name; it still asked
    }

    [Fact]
    public async Task An_approval_value_spelled_otherwise_counts_as_asking_every_time()
    {
        var store = new MemoryApprovalStore();
        using var rig = Standalone(store: store);
        await rig.Agent.StartAsync();

        Assert.Contains("A rule asks", (await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Agent.AllowWithoutAskingAsync("wipe_list"))).Message);
        await store.AddAsync(Slug, Kept("wipe_list"));
        await rig.RunAsync("wipe_list", "l1");
        Assert.Single(rig.Requests);
    }

    [Fact]
    public async Task An_approval_store_of_the_apps_own_cannot_keep_it_and_a_choice_planted_there_counts_for_nothing()
    {
        var store = new OwnStore();
        await store.AddAsync(Slug, Kept("delete_note"));
        using var rig = Standalone(store: store);
        await rig.Agent.StartAsync();

        Assert.Contains("only the SDK's stores", (await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Agent.AllowWithoutAskingAsync("delete_note"))).Message);
        await rig.RunAsync("delete_note", "bin-1");
        Assert.Single(rig.Requests);
    }

    [Fact]
    public async Task A_tool_that_blocks_past_the_time_and_then_says_yes_counts_as_no_answer()
    {
        using var rig = Standalone();
        rig.Notes.Says = (_, _) =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(3.5));
            return Task.FromResult(true);
        };
        await rig.Agent.StartAsync();
        await rig.Agent.AllowWithoutAskingAsync("delete_note");

        await rig.RunAsync("delete_note", "bin-1");

        Assert.False(Assert.Single(rig.Requests).Undoable);
    }

    [Fact]
    public async Task A_task_another_agent_handed_over_still_asks()
    {
        using var rig = Standalone();
        rig.Prepare = session => session.Delegated = true;
        await rig.Agent.StartAsync();
        await rig.Agent.AllowWithoutAskingAsync("delete_note");

        await rig.RunAsync("delete_note", "bin-1");

        Assert.Single(rig.Requests);
    }

    [Fact]
    public async Task A_choice_taken_back_while_the_tool_answers_does_not_count()
    {
        using var rig = Standalone();
        rig.Notes.Says = async (_, _) =>
        {
            await rig.Agent.ResetApprovalsAsync("delete_note");
            return true;
        };
        await rig.Agent.StartAsync();
        await rig.Agent.AllowWithoutAskingAsync("delete_note");

        await rig.RunAsync("delete_note", "bin-1");

        Assert.Single(rig.Requests);
    }

    [Fact]
    public async Task An_earlier_destructive_approval_without_the_kind_never_counts_as_a_kept_choice()
    {
        var store = new MemoryApprovalStore();
        await store.AddAsync(Slug, new StoredApproval("delete_note", ToolClass.Destructive, DateTimeOffset.UtcNow) { Source = "host" });
        using var rig = Standalone(store: store);

        await rig.RunAsync("delete_note", "bin-1");

        Assert.Single(rig.Requests);
    }

    [Fact]
    public async Task With_a_Fadenstack_server_it_never_counts_whatever_the_app_asked()
    {
        var store = new MemoryApprovalStore();
        await store.AddAsync(Gateway.Slug, Kept("delete_note"));
        var notes = new Notes();
        var gateway = new Gateway(contract: """[{"name":"delete_note","risk":"destructive"}]""")
            .Calls(("call-1", "delete_note", """{"id":"bin-1"}""")).Says("Done.");
        var requests = new List<ApprovalRequest>();
        var builder = gateway.Builder(approvals: store).KeepDestructiveApprovals()
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.Approve()); });
        builder.AddTool(notes.Tools().First());
        using var agent = builder.Build();
        var session = await agent.StartSessionAsync(ToolMode.Auto);

        await session.SendAsync("Delete it.");

        Assert.False(agent.KeepsDestructiveApprovals);
        var request = Assert.Single(requests);
        Assert.True(request.Undoable); // the card still says it can be undone for a while
        Assert.Contains("Fadenstack server", (await Assert.ThrowsAsync<InvalidOperationException>(() => agent.AllowWithoutAskingAsync("delete_note"))).Message);
    }

    [Fact]
    public async Task A_kept_choice_is_sealed_with_its_kind_and_one_given_the_kind_by_hand_in_the_file_answers_nothing()
    {
        var folder = Path.Combine(_temporary, "approvals-plain");
        var protector = new OwnerOnlyFileProtector(); // nothing encrypts: the file is plain, so it can be changed by hand
        var store = new FileApprovalStore(folder, protector);
        await store.AddAsync("a", Kept("delete_note"));
        await store.AddAsync("a", new StoredApproval("empty_bin", ToolClass.Destructive, DateTimeOffset.UtcNow) { Source = "host" });

        var read = await new FileApprovalStore(folder, protector).ListAsync("a");
        Assert.Equal(new[] { ("delete_note", (string?)StoredApprovalKinds.Destructive), ("empty_bin", null) }, read.Select(a => (a.Tool, a.Kind)).OrderBy(t => t.Tool));
        Assert.True(read.Single(a => a.Tool == "delete_note").CoversDestructive("delete_note"));
        Assert.False(read.Single(a => a.Tool == "empty_bin").CoversDestructive("empty_bin"));

        var file = Path.Combine(folder, "a.json");
        var records = JsonNode.Parse(File.ReadAllText(file))!.AsArray();
        foreach (var record in records)
        {
            record!["kind"] = StoredApprovalKinds.Destructive; // empty_bin gets the kind it never had
        }
        File.WriteAllText(file, records.ToJsonString());

        var after = await new FileApprovalStore(folder, protector).ListAsync("a");
        Assert.Equal(new[] { "delete_note" }, after.Select(a => a.Tool)); // the changed one fails its seal
    }

    [Fact]
    public async Task Allow_always_never_answers_through_a_kept_choice_of_the_same_tool()
    {
        var kept = Kept("add_note") with { ToolClass = ToolClass.Write };
        Assert.False(kept.Covers("add_note", ToolClass.Write, "host", null)); // a kind is never "Allow always"
        Assert.False(kept.CoversDestructive("add_note")); // and not a kept choice for a tool that is not destructive
        using var rig = Standalone(store: new MemoryApprovalStore());
        rig.Mode = ToolMode.Ask; // a write tool asks in Ask
        await rig.Store.AddAsync(Slug, kept);

        await rig.RunAsync("add_note", "n1");

        Assert.Single(rig.Requests);
    }
}
