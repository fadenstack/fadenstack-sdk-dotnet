using System.Text.Json;
using Fadenstack.Agents.Sessions;
using Fadenstack.Client.Tests;
using Fadenstack.Governance;
using Fadenstack.Tools;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// Who decides a call that needs approval, in order: an admin's rule, bypass mode, a destructive or unclassified
/// tool, "Allow always", "Allow for this chat", the user.
/// </summary>
public class ApprovalTests
{
    internal static List<JsonElement> Decisions(ChatSession session) =>
        session.Transcript.Where(e => e.Type == EntryTypes.ApprovalDecision).Select(e => e.Data).ToList();

    internal static List<JsonElement> Decided(Gateway gateway) =>
        gateway.Reported.Where(e => e.GetProperty("type").GetString() == "approval.decided").ToList();

    internal static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The gateway marks a call of the agent's own tool, then the model calls it.</summary>
    internal static Gateway MarkedCall(Gateway gateway, string callId, string tool, string arguments, object mark) =>
        gateway.Then(Gateway.Custom("faden.approval_required", mark), Gateway.ToolCalls((callId, tool, arguments)), Gateway.Finish("tool_calls"), FakeServer.Done);

    [Theory]
    [InlineData("delete_page", ToolClass.Destructive)]
    [InlineData("stamp", ToolClass.Unknown)]
    public async Task Destructive_and_unclassified_tools_are_never_offered_for_the_chat_or_always_and_such_an_answer_counts_once(string tool, ToolClass toolClass)
    {
        var gateway = new Gateway()
            .Calls(("call-1", tool, """{"page":1}""")).Says("Done.")
            .Calls(("call-2", tool, """{"page":2}""")).Says("Done again.");
        var store = new MemoryApprovalStore();
        var requests = new List<ApprovalRequest>();
        var answers = new Queue<ApprovalDecision>(new[] { ApprovalDecision.ApproveForSession(), ApprovalDecision.ApproveAlways() });
        using var agent = gateway.Builder(approvals: store).AddTools(new PageTools())
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(answers.Dequeue()); }).Build();
        var session = await agent.StartSessionAsync(ToolMode.Auto);
        var decided = new List<ApprovalDecided>();

        await foreach (var e in session.StreamAsync("Go."))
        {
            if (e is ApprovalDecided d)
            {
                decided.Add(d);
            }
        }
        await session.SendAsync("Again.");

        Assert.Equal(2, requests.Count); // asked both times
        Assert.All(requests, r => Assert.Equal((toolClass, false, false, false), (r.ToolClass, r.CanAllowForSession, r.CanAllowAlways, r.RequiredByRule)));
        Assert.Empty(session.ApprovedForSession);
        Assert.Empty(await store.ListAsync(Gateway.Slug));
        Assert.All(Decisions(session), d => Assert.Equal(("once", true, false), (Str(d, "scope"), d.GetProperty("asked").GetBoolean(), d.GetProperty("for_session").GetBoolean())));
        Assert.All(Decisions(session), d => Assert.Equal(toolClass.ToWire(), Str(d, "tool_class"))); // a reopened chat's card keeps it
        Assert.Equal((false, false), (decided.Single().Decision.ForSession, decided.Single().Decision.Always));
        Assert.All(Decided(gateway), e => Assert.Equal("once", Str(e, "scope")));
    }

    [Fact]
    public async Task A_contracts_always_asks_every_time_whatever_the_user_allowed_before()
    {
        // 39 G2: approval "always" on a write tool did not stop an "always" approval the user had kept.
        var gateway = new Gateway(contract: """[{"name":"add_comment","risk":"write","approval":"always"}]""")
            .Calls(("call-1", "add_comment", """{"page":1,"text":"a"}""")).Says("Commented.");
        var store = new MemoryApprovalStore();
        await store.AddAsync(Gateway.Slug, new StoredApproval("add_comment", ToolClass.Write, DateTimeOffset.UtcNow));
        var tools = new PageTools();
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder(approvals: store).AddTools(tools)
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.ApproveAlways()); }).Build();

        await (await agent.StartSessionAsync(ToolMode.Auto)).SendAsync("Comment.");

        var request = Assert.Single(requests);
        Assert.Equal((true, false, false), (request.RequiredByRule, request.CanAllowForSession, request.CanAllowAlways));
        Assert.Contains("every time", request.Reason);
        Assert.Single(tools.Ran);
        Assert.Equal("once", Str(Assert.Single(Decided(gateway)), "scope"));
    }

    [Theory]
    [InlineData("add_comment", "write", "never", ToolMode.Ask, false, 0)] // the author pre-approved it
    [InlineData("delete_page", "destructive", "never", ToolMode.Ask, false, 1)] // never for a destructive tool
    [InlineData("read_page", "read", "ask", ToolMode.Auto, false, 1)] // asks where the mode would run it
    [InlineData("add_comment", "write", "ask", ToolMode.Auto, true, 0)] // but an "always" the user kept answers it
    public async Task The_contracts_never_and_ask_go_on_top_of_the_tool_mode(
        string tool, string risk, string approval, ToolMode mode, bool keptAlways, int asked)
    {
        var arguments = tool == "add_comment" ? """{"page":1,"text":"a"}""" : """{"page":1}""";
        var gateway = new Gateway(contract: $$"""[{"name":"{{tool}}","risk":"{{risk}}","approval":"{{approval}}"}]""")
            .Calls(("call-1", tool, arguments)).Says("Done.");
        var store = new MemoryApprovalStore();
        if (keptAlways)
        {
            await store.AddAsync(Gateway.Slug, new StoredApproval(tool, ToolModes.ParseClass(risk), DateTimeOffset.UtcNow) { Source = "host" });
        }
        var tools = new PageTools();
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder(approvals: store).AddTools(tools)
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.Approve()); }).Build();

        await (await agent.StartSessionAsync(mode)).SendAsync("Go.");

        Assert.Equal(asked, requests.Count);
        Assert.Single(tools.Ran);
        Assert.All(requests, r => Assert.False(r.RequiredByRule));
    }

    [Fact]
    public async Task A_request_for_a_tool_that_reaches_outside_says_so()
    {
        var gateway = new Gateway(contract: WebTools.Contract)
            .Calls(("call-1", "search_web", """{"query":"pumps"}""")).Says("Found some.")
            .Calls(("call-2", "fill_field", """{"query":"pumps"}""")).Says("Filled.");
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder().AddTools(new WebTools())
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.Approve()); }).Build();
        var session = await agent.StartSessionAsync();

        await session.SendAsync("Search the web for pumps.");
        await session.SendAsync("Fill it in.");

        Assert.Equal(new[] { ("search_web", true), ("fill_field", false) }, requests.Select(r => (r.ToolName, r.OpenWorld)));
    }

    /// <summary>publish_post (destructive: asks every time) and fill_field (write), with what a call acts on.</summary>
    private static IReadOnlyList<AgentTool> Described(Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<string?>> describe, List<string>? ran = null) => new[]
    {
        new AgentTool(Microsoft.Extensions.AI.AIFunctionFactory.Create(new Func<string, string>(q => { ran?.Add(q); return "published"; }), "publish_post"),
            ToolClass.Destructive) { Describe = describe },
        new AgentTool(Microsoft.Extensions.AI.AIFunctionFactory.Create(new Func<string, string>(q => "filled"), "fill_field"),
            ToolClass.Write) { Describe = describe },
    };

    private static AgentBuilder WithTools(AgentBuilder builder, IEnumerable<AgentTool> tools)
    {
        foreach (var tool in tools)
        {
            builder.AddTool(tool);
        }
        return builder;
    }

    [Fact]
    public async Task What_a_call_acts_on_is_on_the_card_as_the_tool_says_it_in_one_line()
    {
        var gateway = new Gateway(contract: WebTools.Contract).Calls(("call-1", "publish_post", """{"q":"e5"}""")).Says("Done.");
        var requests = new List<ApprovalRequest>();
        var ran = new List<string>();
        using var agent = WithTools(gateway.Builder(), Described((args, _) => Task.FromResult<string?>($"button \"Publish\"\n on example.com ({args["q"]})"), ran))
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.Approve()); }).Build();
        var session = await agent.StartSessionAsync();

        await session.SendAsync("Publish it.");

        var request = Assert.Single(requests);
        Assert.Equal("button \"Publish\" on example.com (e5)", request.Target);
        Assert.Equal(new[] { "e5" }, ran);
    }

    [Fact]
    public async Task A_tool_that_fails_to_say_or_says_nothing_leaves_the_card_with_the_arguments_and_the_call_still_asks()
    {
        var describes = new Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<string?>>[]
        {
            (_, _) => throw new InvalidOperationException("gone"),
            (_, _) => Task.FromException<string?>(new InvalidOperationException("gone")),
            (_, _) => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult<string?>("  "),
        };
        foreach (var describe in describes)
        {
            var gateway = new Gateway(contract: WebTools.Contract).Calls(("call-1", "publish_post", """{"q":"e5"}""")).Says("Done.");
            var requests = new List<ApprovalRequest>();
            using var agent = WithTools(gateway.Builder(), Described(describe))
                .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.Approve()); }).Build();
            var session = await agent.StartSessionAsync();

            await session.SendAsync("Publish it.");

            Assert.Null(Assert.Single(requests).Target);
        }
    }

    [Fact]
    public async Task A_target_is_clipped_to_300_characters()
    {
        var gateway = new Gateway(contract: WebTools.Contract).Calls(("call-1", "publish_post", """{"q":"e5"}""")).Says("Done.");
        var requests = new List<ApprovalRequest>();
        using var agent = WithTools(gateway.Builder(), Described((_, _) => Task.FromResult<string?>(new string('x', 500))))
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.Approve()); }).Build();
        var session = await agent.StartSessionAsync();

        await session.SendAsync("Publish it.");

        var target = Assert.Single(requests).Target!;
        Assert.Equal(300, target.Length);
        Assert.EndsWith("…", target);
    }

    [Fact]
    public async Task A_call_allowed_for_this_chat_runs_without_asking_the_tool_what_it_acts_on()
    {
        var gateway = new Gateway(contract: WebTools.Contract)
            .Calls(("call-1", "fill_field", """{"q":"e2"}""")).Says("Filled.")
            .Calls(("call-2", "fill_field", """{"q":"e2"}""")).Says("Filled again.");
        var described = 0;
        var requests = new List<ApprovalRequest>();
        using var agent = WithTools(gateway.Builder(), Described((_, _) => { described++; return Task.FromResult<string?>("field e2"); }))
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.ApproveForSession()); }).Build();
        var session = await agent.StartSessionAsync();

        await session.SendAsync("Fill it.");
        await session.SendAsync("Fill it again.");

        Assert.Single(requests);
        Assert.Equal(1, described);
    }

    [Fact]
    public async Task An_admins_rule_asks_even_for_a_read_tool_and_offers_this_call_only_with_the_admins_message()
    {
        var gateway = MarkedCall(new Gateway(), "call-1", "read_page", """{"page":1}""",
            new { toolCallId = "call-1", toolCallName = "read_page", message = "Pages of project Falcon need a second look.", decisionId = "d-1", toolClass = "read", rule = true })
            .Says("Page 1.");
        var tools = new PageTools();
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder().AddTools(tools)
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.ApproveForSession()); }).Build();
        var session = await agent.StartSessionAsync();

        await session.SendAsync("Read page 1.");

        var request = Assert.Single(requests);
        Assert.Equal((true, false, false, ToolClass.Read), (request.RequiredByRule, request.CanAllowForSession, request.CanAllowAlways, request.ToolClass));
        Assert.Equal("Pages of project Falcon need a second look.", request.Reason);
        Assert.Single(tools.Ran);
        Assert.Empty(session.ApprovedForSession); // the handler's "for this chat" counted once
        var entry = Assert.Single(Decisions(session));
        Assert.Equal(("once", true, true), (Str(entry, "scope"), entry.GetProperty("rule").GetBoolean(), entry.GetProperty("asked").GetBoolean()));
    }

    [Fact]
    public async Task An_admins_rule_asks_even_when_the_tool_was_allowed_for_the_chat_and_always()
    {
        var store = new MemoryApprovalStore();
        await store.AddAsync(Gateway.Slug, new StoredApproval("add_comment", ToolClass.Write, DateTimeOffset.UtcNow) { Source = "host" });
        var gateway = new Gateway().Calls(("call-1", "add_comment", """{"page":1,"text":"a"}""")).Says("Added.");
        MarkedCall(gateway, "call-2", "add_comment", """{"page":2,"text":"b"}""",
            new { toolCallId = "call-2", toolCallName = "add_comment", message = "Comments on page 2 need approval.", rule = true }).Says("Added.");
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder(approvals: store).AddTools(new PageTools())
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.Approve()); }).Build();
        var session = await agent.StartSessionAsync();

        await session.SendAsync("Comment page 1."); // allowed always: not asked
        Assert.Empty(requests);

        await session.SendAsync("Comment page 2.");
        var request = Assert.Single(requests);
        Assert.True(request.RequiredByRule);
        Assert.Equal("Comments on page 2 need approval.", request.Reason);
        Assert.Equal(new (string?, bool)[] { ("always", false), ("once", true) },
            Decisions(session).Select(d => (Str(d, "scope"), d.GetProperty("asked").GetBoolean())));
    }

    [Fact]
    public async Task A_mark_without_rule_takes_the_stricter_class_and_a_mark_from_an_older_gateway_counts_as_a_rule()
    {
        var gateway = new Gateway();
        // The gateway holds add_comment as destructive: asks every time, once only, in Auto too.
        MarkedCall(gateway, "call-1", "add_comment", """{"page":1,"text":"a"}""",
            new { toolCallId = "call-1", toolCallName = "add_comment", message = "The tool mode asks.", toolClass = "destructive", rule = false }).Says("Ok.");
        // No rule field: an older gateway; taken as a rule.
        MarkedCall(gateway, "call-2", "read_page", """{"page":1}""",
            new { toolCallId = "call-2", toolCallName = "read_page", message = "Approval required." }).Says("Ok.");
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder().AddTools(new PageTools())
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.Approve()); }).Build();
        var session = await agent.StartSessionAsync(ToolMode.Auto);

        await session.SendAsync("Comment.");
        await session.SendAsync("Read.");

        Assert.Equal(2, requests.Count);
        Assert.Equal((ToolClass.Destructive, false, false), (requests[0].ToolClass, requests[0].RequiredByRule, requests[0].CanAllowForSession));
        Assert.Equal("'add_comment' is destructive; the tool mode is auto.", requests[0].Reason);
        Assert.Equal((ToolClass.Read, true, "Approval required."), (requests[1].ToolClass, requests[1].RequiredByRule, requests[1].Reason));
    }

    [Fact]
    public async Task A_call_the_gateway_refused_by_its_id_does_not_run_and_is_not_asked()
    {
        var gateway = new Gateway()
            .Then(Gateway.Custom("faden.tool_denied", new { toolCallId = "call-1", toolCallName = "read_page", message = "Not here." }),
                Gateway.ToolCalls(("call-1", "read_page", """{"page":1}""")), Gateway.Finish("tool_calls"), FakeServer.Done)
            .Says("OK.");
        var tools = new PageTools();
        var asked = 0;
        using var agent = gateway.Builder().AddTools(tools)
            .UseApprovals((_, _) => { asked++; return Task.FromResult(ApprovalDecision.Approve()); }).Build();
        var result = await (await agent.StartSessionAsync()).SendAsync("Read page 1.");
        Assert.Empty(tools.Ran);
        Assert.Equal(0, asked);
        Assert.Equal(ChatOutcome.ToolDenied, result.Outcome);
    }

    [Fact]
    public async Task Allow_always_is_stored_and_lets_the_tool_through_in_a_new_session_without_asking()
    {
        var store = new MemoryApprovalStore();
        var gateway = new Gateway()
            .Calls(("call-1", "add_comment", """{"page":1,"text":"a"}""")).Says("Added.")
            .Calls(("call-2", "add_comment", """{"page":2,"text":"b"}""")).Says("Added again.");
        var tools = new PageTools();
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder(approvals: store).AddTools(tools)
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.ApproveAlways()); }).Build();

        var first = await agent.StartSessionAsync();
        await first.SendAsync("Comment page 1.");
        var request = Assert.Single(requests);
        Assert.Equal((true, true), (request.CanAllowForSession, request.CanAllowAlways));
        var kept = Assert.Single(await store.ListAsync(Gateway.Slug));
        Assert.Equal(("add_comment", ToolClass.Write), (kept.Tool, kept.ToolClass));

        var second = await agent.StartSessionAsync();
        var events = new List<AgentEvent>();
        await foreach (var e in second.StreamAsync("Comment page 2."))
        {
            events.Add(e);
        }
        Assert.Single(requests);
        Assert.Equal(2, tools.Ran.Count);
        Assert.DoesNotContain(events, e => e is ApprovalRequested or ApprovalDecided); // let through: no card
        var entry = Assert.Single(Decisions(second));
        Assert.Equal(("always", false, 0L, false), (Str(entry, "scope"), entry.GetProperty("asked").GetBoolean(),
            entry.GetProperty("wait_ms").GetInt64(), entry.GetProperty("for_session").GetBoolean()));
        Assert.Equal(new[] { "always", "always" }, Decided(gateway).Select(e => Str(e, "scope")));
        Assert.False(Decided(gateway)[1].TryGetProperty("wait_ms", out _)); // nobody was asked
    }

    [Fact]
    public async Task Allow_always_no_longer_holds_when_the_tool_became_destructive()
    {
        var store = new MemoryApprovalStore();
        await store.AddAsync(Gateway.Slug, new StoredApproval("add_comment", ToolClass.Write, DateTimeOffset.UtcNow));
        var gateway = new Gateway(contract: """[{"name":"add_comment","risk":"destructive"}]""")
            .Calls(("call-1", "add_comment", """{"page":1,"text":"a"}""")).Says("Added.");
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder(approvals: store).AddTools(new PageTools())
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.Approve()); }).Build();
        await (await agent.StartSessionAsync()).SendAsync("Comment page 1.");
        Assert.Equal(ToolClass.Destructive, Assert.Single(requests).ToolClass);
    }

    [Fact]
    public async Task Reset_forgets_what_was_allowed_always_for_one_tool_or_all_and_what_this_chat_allowed()
    {
        var store = new MemoryApprovalStore();
        var gateway = new Gateway();
        using var agent = gateway.Builder(approvals: store).AddTools(new PageTools()).Build();
        await store.AddAsync(Gateway.Slug, new StoredApproval("add_comment", ToolClass.Write, DateTimeOffset.UtcNow));
        await store.AddAsync(Gateway.Slug, new StoredApproval("read_page", ToolClass.Read, DateTimeOffset.UtcNow));
        await store.AddAsync("other-agent", new StoredApproval("add_comment", ToolClass.Write, DateTimeOffset.UtcNow));

        await agent.ResetApprovalsAsync("add_comment");
        Assert.Equal(new[] { "read_page" }, (await store.ListAsync(Gateway.Slug)).Select(a => a.Tool));
        await agent.ResetApprovalsAsync();
        Assert.Empty(await store.ListAsync(Gateway.Slug));
        Assert.Single(await store.ListAsync("other-agent")); // another agent's stay

        var chat = new Gateway()
            .Calls(("call-1", "add_comment", """{"page":1,"text":"a"}""")).Says("Added.")
            .Calls(("call-2", "add_comment", """{"page":2,"text":"b"}""")).Says("Added.");
        var asked = 0;
        using var chatAgent = chat.Builder().AddTools(new PageTools())
            .UseApprovals((_, _) => { asked++; return Task.FromResult(ApprovalDecision.ApproveForSession()); }).Build();
        var session = await chatAgent.StartSessionAsync();
        await session.SendAsync("Comment page 1.");
        session.ResetApprovals("read_page");
        Assert.Contains("add_comment", session.ApprovedForSession);
        session.ResetApprovals();
        Assert.Empty(session.ApprovedForSession);
        await session.SendAsync("Comment page 2.");
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task The_first_that_applies_decides_rule_destructive_always_chat_then_the_user()
    {
        var store = new MemoryApprovalStore();
        var gateway = new Gateway()
            .Calls(("call-1", "add_comment", """{"page":1,"text":"a"}""")).Says("1.")
            .Calls(("call-2", "add_comment", """{"page":2,"text":"b"}""")).Says("2.")
            .Calls(("call-3", "add_comment", """{"page":3,"text":"c"}""")).Says("3.");
        MarkedCall(gateway, "call-4", "add_comment", """{"page":4,"text":"d"}""",
            new { toolCallId = "call-4", toolCallName = "add_comment", message = "Rule.", rule = true }).Says("4.");
        gateway.Calls(("call-5", "delete_page", """{"page":5}""")).Says("5.");
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder(approvals: store).AddTools(new PageTools())
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.ApproveForSession()); }).Build();
        var session = await agent.StartSessionAsync();

        await session.SendAsync("1"); // asked: allowed for this chat
        await session.SendAsync("2"); // this chat
        await store.AddAsync(Gateway.Slug, new StoredApproval("add_comment", ToolClass.Write, DateTimeOffset.UtcNow) { Source = "host" });
        await session.SendAsync("3"); // always comes before this chat
        await session.SendAsync("4"); // a rule asks, over both
        await session.SendAsync("5"); // destructive asks, once only

        Assert.Equal(new[] { "call-1", "call-4", "call-5" }, requests.Select(r => r.CallId));
        Assert.Equal(new (string?, bool)[] { ("chat", true), ("chat", false), ("always", false), ("once", true), ("once", true) },
            Decisions(session).Select(d => (Str(d, "scope"), d.GetProperty("asked").GetBoolean())));
        Assert.Equal(new[] { "chat", "chat", "always", "once", "once" }, Decided(gateway).Select(e => Str(e, "scope")));
    }

    [Fact]
    public async Task A_gateway_tool_without_a_rule_may_be_allowed_for_the_chat_and_is_then_answered_without_asking()
    {
        var gateway = new Gateway()
            .Then(Gateway.Custom("faden.approval_required", new { approvalId = "ap-1", toolCallId = "gw-1", toolCallName = "mcp.github.comment", message = "The tool mode asks.", timeoutS = 300, toolClass = "write", rule = false }),
                Gateway.Text("Commented."), Gateway.Finish("stop"), FakeServer.Done)
            .Then(Gateway.Custom("faden.approval_required", new { approvalId = "ap-2", toolCallId = "gw-2", toolCallName = "mcp.github.comment", message = "The tool mode asks.", timeoutS = 300, toolClass = "write", rule = false }),
                Gateway.Text("Commented again."), Gateway.Finish("stop"), FakeServer.Done);
        gateway.Server.Json("POST", "/v1/agents/docs-assistant/approvals/ap-2", new { ok = true });
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder()
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.ApproveForSession()); }).Build();
        var session = await agent.StartSessionAsync();

        await session.SendAsync("Comment.");
        await session.SendAsync("Comment again.");

        var request = Assert.Single(requests);
        Assert.Equal((ToolClass.Write, true, true, false), (request.ToolClass, request.CanAllowForSession, request.CanAllowAlways, request.RequiredByRule));
        Assert.True(gateway.Server.Requests.Single(r => r.Path.EndsWith("/approvals/ap-2")).Json.GetProperty("approved").GetBoolean());
        Assert.Equal(new[] { "chat", "chat" }, Decided(gateway).Select(e => Str(e, "scope")));
        Assert.Equal(new[] { "chat", "chat" }, AnswerScopes(gateway));
    }

    /// <summary>What each answer to a gateway wait said it covers, in order.</summary>
    internal static IEnumerable<string?> AnswerScopes(Gateway gateway) =>
        gateway.Server.Requests.Where(r => r.Path.Contains("/approvals/")).Select(r => Str(r.Json, "scope"));

    [Fact]
    public async Task A_gateway_tool_without_a_rule_field_is_taken_as_a_rule_and_offered_once_only()
    {
        var gateway = new Gateway()
            .Then(Gateway.Custom("faden.approval_required", new { approvalId = "ap-1", toolCallId = "gw-1", toolCallName = "mcp.github.merge", message = "Merging needs your OK.", timeoutS = 300 }),
                Gateway.Text("Merged."), Gateway.Finish("stop"), FakeServer.Done);
        ApprovalRequest? asked = null;
        using var agent = gateway.Builder()
            .UseApprovals((r, _) => { asked = r; return Task.FromResult(ApprovalDecision.ApproveAlways()); }).Build();
        var session = await agent.StartSessionAsync();
        await session.SendAsync("Merge it.");
        Assert.Equal((ToolClass.Unknown, true, false, false), (asked!.ToolClass, asked.RequiredByRule, asked.CanAllowForSession, asked.CanAllowAlways));
        Assert.Equal("once", Str(Assert.Single(Decided(gateway)), "scope"));
        Assert.Equal(new[] { "once" }, AnswerScopes(gateway));
    }

    [Fact]
    public async Task A_request_carries_its_session_and_turn_for_a_tool_the_mode_asks_about()
    {
        var gateway = new Gateway().Calls(("call-1", "add_comment", """{"page":1,"text":"ok"}""")).Says("Done.");
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder().AddTools(new PageTools())
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.Approve()); }).Build();
        var session = await agent.StartSessionAsync(ToolMode.Ask);
        var announced = new List<ApprovalRequest>();
        await foreach (var e in session.StreamAsync("Go."))
        {
            if (e is ApprovalRequested a)
            {
                announced.Add(a.Request);
            }
        }
        var asked = Assert.Single(requests);
        Assert.Equal(session.Id, asked.SessionId);
        Assert.NotEmpty(asked.TurnId);
        Assert.Equal((asked.SessionId, asked.TurnId), (Assert.Single(announced).SessionId, announced[0].TurnId));
    }

    [Fact]
    public async Task A_request_for_a_gateway_tool_carries_its_session_and_turn()
    {
        var gateway = new Gateway()
            .Then(Gateway.Custom("faden.approval_required", new { approvalId = "ap-1", toolCallId = "gw-1", toolCallName = "mcp.github.merge", message = "Merging needs your OK.", timeoutS = 300 }),
                Gateway.Text("Merged."), Gateway.Finish("stop"), FakeServer.Done);
        ApprovalRequest? asked = null;
        using var agent = gateway.Builder()
            .UseApprovals((r, _) => { asked = r; return Task.FromResult(ApprovalDecision.Approve()); }).Build();
        var session = await agent.StartSessionAsync();
        await session.SendAsync("Merge it.");
        Assert.Equal(session.Id, asked!.SessionId);
        Assert.NotEmpty(asked.TurnId);
    }

    [Fact]
    public void A_request_built_by_a_caller_has_no_session_or_turn()
    {
        var request = new ApprovalRequest();
        Assert.Equal(("", ""), (request.SessionId, request.TurnId));
    }
}

/// <summary>Bypass mode: what it lets through, what it still asks, and its warning. One class: the warning is global.</summary>
public class PermissionModeTests
{
    [Fact]
    public async Task Bypass_asks_about_the_apps_own_tools_while_the_server_does_not_allow_it()
    {
        var gateway = new Gateway().Calls(("call-1", "delete_page", """{"page":1}""")).Says("Not deleted.");
        var tools = new PageTools();
        var asked = 0;
        using var agent = gateway.Builder().AddTools(tools).UsePermissionMode(PermissionMode.Bypass)
            .UseApprovals((_, _) => { asked++; return Task.FromResult(ApprovalDecision.Deny()); }).Build();
        Assert.Equal(PermissionMode.Bypass, agent.PermissionMode);
        var session = await agent.StartSessionAsync();

        var result = await session.SendAsync("Delete page 1.");

        Assert.Equal(1, asked);
        Assert.Empty(tools.Ran);
        Assert.Equal(ChatOutcome.ToolDenied, result.Outcome);
        var entry = Assert.Single(ApprovalTests.Decisions(session));
        Assert.Equal(((string?)null, true, false), (ApprovalTests.Str(entry, "scope"), entry.GetProperty("asked").GetBoolean(), entry.GetProperty("approved").GetBoolean()));
    }

    [Fact]
    public async Task Bypass_never_answers_a_gateway_wait_the_person_is_asked_and_approves_once()
    {
        // 39 G1a: before, bypass answered "yes" to a destructive gateway tool with nobody asked.
        var gateway = new Gateway()
            .Then(Gateway.Custom("faden.approval_required", new { approvalId = "ap-1", toolCallId = "gw-1", toolCallName = "mcp.github.delete_repo", message = "The tool mode asks.", timeoutS = 300, toolClass = "destructive", rule = false }),
                Gateway.Text("Deleted."), Gateway.Finish("stop"), FakeServer.Done);
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder().UsePermissionMode(PermissionMode.Bypass)
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.ApproveAlways()); }).Build();

        await (await agent.StartSessionAsync()).SendAsync("Delete the repository.");

        var request = Assert.Single(requests);
        Assert.Equal((ToolClass.Destructive, false, false), (request.ToolClass, request.CanAllowForSession, request.CanAllowAlways));
        var answer = gateway.Server.Requests.Single(r => r.Path.EndsWith("/approvals/ap-1")).Json;
        Assert.Equal((true, "once"), (answer.GetProperty("approved").GetBoolean(), ApprovalTests.Str(answer, "scope")));
        Assert.Equal("once", ApprovalTests.Str(Assert.Single(ApprovalTests.Decided(gateway)), "scope"));
    }

    [Fact]
    public async Task Bypass_still_asks_where_an_admins_rule_does()
    {
        var gateway = ApprovalTests.MarkedCall(new Gateway(), "call-1", "add_comment", """{"page":1,"text":"a"}""",
            new { toolCallId = "call-1", toolCallName = "add_comment", message = "Comments need approval.", rule = true }).Says("Ok.");
        var requests = new List<ApprovalRequest>();
        using var agent = gateway.Builder().AddTools(new PageTools()).UsePermissionMode(PermissionMode.Bypass)
            .UseApprovals((r, _) => { requests.Add(r); return Task.FromResult(ApprovalDecision.Deny()); }).Build();
        var result = await (await agent.StartSessionAsync()).SendAsync("Comment.");
        Assert.True(Assert.Single(requests).RequiredByRule);
        Assert.Equal(ChatOutcome.ToolDenied, result.Outcome);
    }

    [Fact]
    public async Task Bypass_never_widens_the_tool_mode()
    {
        var gateway = new Gateway().Calls(("call-1", "delete_page", """{"page":1}""")).Says("No.");
        var tools = new PageTools();
        using var agent = gateway.Builder().AddTools(tools).UsePermissionMode(PermissionMode.Bypass).Build();
        var result = await (await agent.StartSessionAsync(ToolMode.ReadOnly)).SendAsync("Delete page 1.");
        Assert.Empty(tools.Ran);
        Assert.Equal("mode", result.Notice!.Category);
    }

    [Fact]
    public async Task An_agent_in_bypass_warns_once_and_one_that_asks_does_not()
    {
        var logs = new CapturingLoggerFactory();
        using var asks = new Gateway().Builder().UseLogging(logs).Build();
        await asks.StartAsync();
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains("bypass mode"));

        using var bypass = new Gateway().Builder().UseLogging(logs).UsePermissionMode(PermissionMode.Bypass).Build();
        await bypass.StartAsync();
        await bypass.StartAsync();
        await bypass.StartSessionAsync();
        var warning = Assert.Single(logs.Entries, e => e.Message.Contains("is set to bypass mode"));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal("Agent docs-assistant is set to bypass mode, which this server does not allow: every tool call that would ask " +
            "still asks; bypass mode never answers the gateway's own tools", warning.Message);
    }
}

/// <summary>"Allow always" on disk: one protected file per agent, never the user's data folder in tests.</summary>
public class ApprovalStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "faden-approvals-" + Guid.NewGuid());

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    [Fact]
    public async Task Approvals_are_kept_per_agent_protected_replaced_by_tool_and_removed()
    {
        var store = new FileApprovalStore(_directory, new XorProtector());
        var at = DateTimeOffset.Parse("2026-10-11T08:00:00Z");
        await store.AddAsync("a", new StoredApproval("add_comment", ToolClass.Write, at));
        await store.AddAsync("a", new StoredApproval("add_comment", ToolClass.Read, at)); // replaces
        await store.AddAsync("a", new StoredApproval("read_page", ToolClass.Read, at));
        await store.AddAsync("b", new StoredApproval("stamp", ToolClass.Write, at));

        var again = new FileApprovalStore(_directory, new XorProtector());
        Assert.Equal(new[] { ("add_comment", ToolClass.Read, at), ("read_page", ToolClass.Read, at) },
            (await again.ListAsync("a")).Select(a => (a.Tool, a.ToolClass, a.ApprovedAt)));
        Assert.DoesNotContain("add_comment", File.ReadAllText(Path.Combine(_directory, "a.json")));

        await again.RemoveAsync("a", "read_page");
        Assert.Equal(new[] { "add_comment" }, (await again.ListAsync("a")).Select(a => a.Tool));
        await again.RemoveAsync("a");
        Assert.Empty(await again.ListAsync("a"));
        Assert.Single(await again.ListAsync("b"));
    }

    [Fact]
    public async Task An_approval_given_after_the_folder_was_removed_is_held_at_the_next_start()
    {
        var at = DateTimeOffset.Parse("2026-10-11T08:00:00Z");
        var running = new FileApprovalStore(_directory, new XorProtector());
        await running.AddAsync("a", new StoredApproval("add_comment", ToolClass.Write, at));
        Directory.Delete(_directory, true); // "Remove my data"
        await running.AddAsync("a", new StoredApproval("read_page", ToolClass.Read, at));

        Assert.Equal(new[] { "read_page" }, (await running.ListAsync("a")).Select(a => a.Tool));
        Assert.Equal(new[] { "read_page" }, (await new FileApprovalStore(_directory, new XorProtector()).ListAsync("a")).Select(a => a.Tool));
    }

    [Fact]
    public async Task A_running_store_takes_the_key_another_app_made_after_a_removal()
    {
        var at = DateTimeOffset.Parse("2026-10-11T08:00:00Z");
        var running = new FileApprovalStore(_directory, new XorProtector());
        await running.AddAsync("a", new StoredApproval("add_comment", ToolClass.Write, at));
        Directory.Delete(_directory, true);
        await new FileApprovalStore(_directory, new XorProtector()).AddAsync("b", new StoredApproval("stamp", ToolClass.Write, at));
        File.SetLastWriteTimeUtc(Path.Combine(_directory, FileApprovalStore.SealKeyName), DateTime.UtcNow.AddMinutes(1)); // a coarse clock would hide it

        Assert.Equal(new[] { "stamp" }, (await running.ListAsync("b")).Select(a => a.Tool));
        await running.AddAsync("a", new StoredApproval("read_page", ToolClass.Read, at));
        Assert.Single(await new FileApprovalStore(_directory, new XorProtector()).ListAsync("a"));
    }

    [Fact]
    public async Task Stores_that_write_for_the_first_time_together_seal_with_one_key()
    {
        for (var round = 0; round < 25; round++)
        {
            var folder = Path.Combine(_directory, "round-" + round);
            using var start = new Barrier(6);
            await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Factory.StartNew(() =>
            {
                var store = new FileApprovalStore(folder, new XorProtector());
                start.SignalAndWait();
                store.AddAsync("agent-" + i, new StoredApproval("add_comment", ToolClass.Write, DateTimeOffset.UtcNow)).GetAwaiter().GetResult();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

            var later = new FileApprovalStore(folder, new XorProtector());
            for (var i = 0; i < 6; i++)
            {
                Assert.Single(await later.ListAsync("agent-" + i));
            }
        }
    }

    [Fact]
    public async Task A_damaged_seal_key_costs_what_it_sealed_and_a_new_one_takes_its_place()
    {
        var at = DateTimeOffset.Parse("2026-10-11T08:00:00Z");
        await new FileApprovalStore(_directory, new XorProtector()).AddAsync("a", new StoredApproval("add_comment", ToolClass.Write, at));
        File.WriteAllText(Path.Combine(_directory, FileApprovalStore.SealKeyName), "damaged");

        var store = new FileApprovalStore(_directory, new XorProtector());
        Assert.Empty(await store.ListAsync("a")); // asked again
        await store.AddAsync("a", new StoredApproval("read_page", ToolClass.Read, at));
        Assert.Equal(new[] { "read_page" }, (await new FileApprovalStore(_directory, new XorProtector()).ListAsync("a")).Select(a => a.Tool));
    }

    [Fact]
    public async Task A_key_store_that_is_locked_for_a_moment_costs_no_approval()
    {
        var at = DateTimeOffset.Parse("2026-10-11T08:00:00Z");
        await new FileApprovalStore(_directory, new XorProtector()).AddAsync("a", new StoredApproval("add_comment", ToolClass.Write, at));
        var before = File.ReadAllBytes(Path.Combine(_directory, FileApprovalStore.SealKeyName));

        var locked = new XorProtector { Locked = true };
        var store = new FileApprovalStore(_directory, locked);
        Assert.Empty(await store.ListAsync("a")); // approves nothing while it is
        await Assert.ThrowsAnyAsync<IOException>(() => store.AddAsync("b", new StoredApproval("read_page", ToolClass.Read, at))); // not kept, asked again

        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_directory, FileApprovalStore.SealKeyName)));
        locked.Locked = false;
        Assert.Equal(new[] { "add_comment" }, (await store.ListAsync("a")).Select(a => a.Tool));
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_approves_nothing()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "a.json"), "not json");
        Assert.Empty(await new FileApprovalStore(_directory, new XorProtector()).ListAsync("a"));
    }

    private sealed class XorProtector : Fadenstack.Auth.ISecretProtector
    {
        public bool Encrypts => true;

        public byte[] Protect(byte[] data) => data.Select(b => (byte)(b ^ 0x5A)).ToArray();

        /// <summary>Encrypts, but decrypts nothing, as a key store the person denied once.</summary>
        public bool Locked { get; set; }

        public byte[] Unprotect(byte[] data) => Locked ? throw new System.Security.Cryptography.CryptographicException("locked") : Protect(data);
    }
}
