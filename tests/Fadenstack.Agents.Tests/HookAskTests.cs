using Fadenstack.Client.Tests;
using Fadenstack.Governance;
using Fadenstack.Tools;
using Microsoft.Extensions.AI;
using Xunit;
using static Fadenstack.Agents.Tests.ApprovalTests;
using Card = Fadenstack.Agents.Tests.BypassTests.Card;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// A hook's Ask is a rule of its own (0.3.1; the owner, 21 Nov 2026): in every tool mode the person is asked about this very call, the
/// card carries the hook's reason and offers allow once and deny only, and nothing standing answers it: not "for this chat", not
/// "always", not a grant for a time, a stretch of work or Bypass. Without an approval handler the call is declined. Also what a tool's
/// <see cref="AgentTool.Describe"/> is promised. TypeScript: <c>hookAsk.test.ts</c>.
/// </summary>
public class HookAskTests
{
    private const string Reason = "The app wants to see this one.";

    private const string Offered =
        """{"standing":null,"longest_grant_minutes":120,"grant_classes":["read","write"],"bypass":{"allowed":true,"longest_minutes":60,"evidence":"calls"}}""";

    /// <summary>Asks about the calls of one tool (those <c>which</c> picks) and goes on for the rest; keeps what it saw.</summary>
    internal sealed class Asking : AgentHooks
    {
        private readonly string _tool;
        private readonly Func<IReadOnlyDictionary<string, object?>, bool>? _which;

        public Asking(string tool, Func<IReadOnlyDictionary<string, object?>, bool>? which = null) => (_tool, _which) = (tool, which);

        public List<ToolCallContext> Seen { get; } = new();

        public override Task<ToolHookVerdict> BeforeToolCallAsync(ToolCallContext context, CancellationToken cancellationToken)
        {
            Seen.Add(context);
            return Task.FromResult(context.ToolName == _tool && (_which?.Invoke(context.Arguments) ?? true)
                ? ToolHookVerdict.Ask(Reason) : ToolHookVerdict.Continue);
        }
    }

    private static bool Page(IReadOnlyDictionary<string, object?> arguments, int page) => arguments["page"]?.ToString() == page.ToString();

    /// <summary>The card a hook's Ask shows: for this call, with the hook's reason, allow once or deny only.</summary>
    private static void OnceOnly(ApprovalRequest card, string callId)
    {
        Assert.Equal((callId, Reason, true), (card.CallId, card.Reason, card.RequiredByRule));
        Assert.Equal((false, false, false), (card.CanAllowForSession, card.CanAllowAlways, card.CanAllowForTime));
    }

    private static (string? Scope, bool Asked)[] Scopes(ChatSession session) =>
        Decisions(session).Select(d => (Str(d, "scope"), d.GetProperty("asked").GetBoolean())).ToArray();

    [Fact]
    public async Task In_ask_mode_a_hooks_ask_is_asked_even_after_the_person_allowed_the_tool_for_this_chat()
    {
        var gateway = new Gateway()
            .Calls(("call-1", "add_comment", """{"page":1,"text":"a"}""")).Says("Added.")
            .Calls(("call-2", "add_comment", """{"page":2,"text":"b"}""")).Says("Added.");
        var hook = new Asking("add_comment", a => Page(a, 2));
        var cards = new List<ApprovalRequest>();
        var tools = new PageTools();
        using var agent = gateway.Builder().AddTools(tools).AddHooks(hook)
            .UseApprovals((r, _) => { cards.Add(r); return Task.FromResult(ApprovalDecision.ApproveForSession()); }).Build();
        var session = await agent.StartSessionAsync(ToolMode.Ask);

        await session.SendAsync("Comment on page 1."); // the policy asks; the person allows add_comment for this chat
        Assert.Contains("add_comment", session.ApprovedForSession);
        await session.SendAsync("Comment on page 2."); // the hook asks: "for this chat" does not answer it

        Assert.Equal(new[] { ToolPolicyDecision.Asks, ToolPolicyDecision.Asks }, hook.Seen.Select(s => s.Decision));
        Assert.Equal(2, cards.Count);
        OnceOnly(cards[1], "call-2");
        Assert.Equal(new[] { "add_comment 1 a", "add_comment 2 b" }, tools.Ran);
        Assert.Equal(new (string?, bool)[] { ("chat", true), ("once", true) }, Scopes(session));
    }

    [Fact]
    public async Task In_ask_mode_a_hooks_ask_is_asked_over_an_always_the_person_kept_and_the_answer_is_not_kept()
    {
        var store = new MemoryApprovalStore();
        await store.AddAsync(Gateway.Slug, new StoredApproval("add_comment", ToolClass.Write, DateTimeOffset.UtcNow) { Source = "host" });
        var gateway = new Gateway().Calls(("call-1", "add_comment", """{"page":1,"text":"a"}""")).Says("Added.");
        var cards = new List<ApprovalRequest>();
        var tools = new PageTools();
        using var agent = gateway.Builder(approvals: store).AddTools(tools).AddHooks(new Asking("add_comment"))
            .UseApprovals((r, _) => { cards.Add(r); return Task.FromResult(ApprovalDecision.ApproveAlways()); }).Build();
        var session = await agent.StartSessionAsync(ToolMode.Ask);

        await session.SendAsync("Comment.");

        OnceOnly(Assert.Single(cards), "call-1");
        Assert.Equal(new[] { "add_comment 1 a" }, tools.Ran);
        Assert.Equal(new (string?, bool)[] { ("once", true) }, Scopes(session));
    }

    [Fact]
    public async Task A_work_grant_that_covers_the_call_does_not_answer_a_hooks_ask()
    {
        var contract = """[{"name":"add_comment","risk":"write","target_argument":"/text","target_type":"document"},{"name":"read_page","risk":"read"}]""";
        var gateway = new Gateway(contract: contract);
        var grants = gateway.UseGrants();
        var id = grants.Hold("work", new { classes = new[] { "write" }, targets = new[] { new { type = "document", identifiers = new[] { "Fine." } } } });
        gateway.Then(Gateway.Custom("faden.grant_used", new { toolCallId = "call-1", toolCallName = "add_comment", grantId = id }),
            Gateway.ToolCalls(("call-1", "add_comment", """{"page":1,"text":"Fine."}""")), Gateway.Finish("tool_calls"), FakeServer.Done).Says("Done.");
        var cards = new List<ApprovalRequest>();
        var tools = new PageTools();
        using var agent = gateway.Builder().AddTools(tools).AddHooks(new Asking("add_comment"))
            .UseApprovals((r, _) => { cards.Add(r); return Task.FromResult(ApprovalDecision.Approve()); }).Build();
        var session = await agent.StartSessionAsync(ToolMode.Ask);

        await session.SendAsync("Comment.");

        OnceOnly(Assert.Single(cards), "call-1");
        Assert.Equal(new[] { "add_comment 1 Fine." }, tools.Ran);
        Assert.Equal(new (string?, bool)[] { ("once", true) }, Scopes(session)); // the person's yes, not the grant's
    }

    [Fact]
    public async Task A_bypass_grant_that_covers_the_call_does_not_answer_a_hooks_ask()
    {
        var gateway = new Gateway { MaxLevel = "\"bypass\"" };
        gateway.UseGrants(Offered);
        var card = new Card(approve: false);
        var hook = new Asking("delete_page");
        var tools = new PageTools();
        using var agent = gateway.Builder().AddTools(tools).AddHooks(hook).UseApprovals(card).Build();
        var session = await agent.StartSessionAsync(ToolMode.Ask);
        Assert.NotNull(await session.StartBypassAsync());
        gateway.Then(Gateway.Custom("faden.grant_used", new { toolCallId = "call-1", toolCallName = "delete_page", grantId = session.Bypass!.Id }),
            Gateway.ToolCalls(("call-1", "delete_page", """{"page":1}""")), Gateway.Finish("tool_calls"), FakeServer.Done).Says("Not deleted.");

        await session.SendAsync("Delete page 1.");

        Assert.Equal(ToolPolicyDecision.Asks, Assert.Single(hook.Seen).Decision); // destructive: the policy asks, and the grant would answer
        OnceOnly(Assert.Single(card.Asked), "call-1");
        Assert.Empty(tools.Ran); // the person said no
        Assert.All(gateway.ChatRequests, r => Assert.Equal("bypass", r.Header("x-faden-tool-mode")));
    }

    [Fact]
    public async Task In_auto_mode_a_hooks_ask_shows_the_card_for_a_call_the_policy_would_run_as_before()
    {
        var gateway = new Gateway().Calls(("call-1", "add_comment", """{"page":1,"text":"a"}""")).Says("Added.");
        var hook = new Asking("add_comment");
        var cards = new List<ApprovalRequest>();
        var tools = new PageTools();
        using var agent = gateway.Builder().AddTools(tools).AddHooks(hook)
            .UseApprovals((r, _) => { cards.Add(r); return Task.FromResult(ApprovalDecision.ApproveForSession()); }).Build();
        var session = await agent.StartSessionAsync(ToolMode.Auto);

        await session.SendAsync("Comment.");

        Assert.Equal(ToolPolicyDecision.Runs, Assert.Single(hook.Seen).Decision);
        OnceOnly(Assert.Single(cards), "call-1");
        Assert.Equal(new[] { "add_comment 1 a" }, tools.Ran);
        Assert.Empty(session.ApprovedForSession); // "for this chat" was not offered, so not kept
    }

    [Theory]
    [InlineData(ToolMode.Ask)]
    [InlineData(ToolMode.Auto)]
    public async Task Without_an_approval_handler_a_hooks_ask_is_declined_even_where_an_always_would_have_answered(ToolMode mode)
    {
        var store = new MemoryApprovalStore();
        await store.AddAsync(Gateway.Slug, new StoredApproval("add_comment", ToolClass.Write, DateTimeOffset.UtcNow) { Source = "host" });
        var gateway = new Gateway().Calls(("call-1", "add_comment", """{"page":1,"text":"a"}""")).Says("Not added.");
        var tools = new PageTools();
        using var agent = gateway.Builder(approvals: store).AddTools(tools).AddHooks(new Asking("add_comment")).Build(); // headless
        var session = await agent.StartSessionAsync(mode);

        var result = await session.SendAsync("Comment.");

        Assert.Equal(ChatOutcome.ToolDenied, result.Outcome);
        Assert.Empty(tools.Ran);
        var decision = Assert.Single(Decisions(session));
        Assert.Equal((false, true), (decision.GetProperty("approved").GetBoolean(), decision.GetProperty("asked").GetBoolean()));
    }

    [Fact]
    public async Task A_no_on_the_card_of_a_hooks_ask_means_the_tool_never_runs_and_the_model_hears_it()
    {
        var gateway = new Gateway().Calls(("call-1", "add_comment", """{"page":1,"text":"a"}""")).Says("Not added.");
        var cards = new List<ApprovalRequest>();
        var tools = new PageTools();
        using var agent = gateway.Builder().AddTools(tools).AddHooks(new Asking("add_comment"))
            .UseApprovals((r, _) => { cards.Add(r); return Task.FromResult(ApprovalDecision.Deny("Not this one.")); }).Build();
        var session = await agent.StartSessionAsync(ToolMode.Ask);

        var result = await session.SendAsync("Comment.");

        OnceOnly(Assert.Single(cards), "call-1");
        Assert.Equal(ChatOutcome.ToolDenied, result.Outcome);
        Assert.Empty(tools.Ran);
        var told = gateway.ChatRequests[1].Json.GetProperty("messages").EnumerateArray().Last();
        Assert.Equal("The user declined to run 'add_comment'. Their reason: Not this one.", told.GetProperty("content").GetString());
    }

    /// <summary>
    /// The documented promise of <see cref="AgentTool.Describe"/>: called only when the user is asked (the SDK hands the call to the approval
    /// handler), once per card, before the card; never for a call that runs unasked, one that "for this chat" answers, or one a hook denies.
    /// A later change that calls it anywhere else (an activity line, the transcript, an audit entry) fails here.
    /// </summary>
    [Fact]
    public async Task Describe_is_called_only_when_the_user_is_asked_once_per_card_and_before_the_card()
    {
        var order = new List<string>();
        var fill = new AgentTool(AIFunctionFactory.Create(new Func<string, string>(q => { order.Add("run " + q); return "filled"; }), "fill_field"), ToolClass.Write)
        {
            Describe = (arguments, _) =>
            {
                order.Add("describe " + arguments["q"]);
                return Task.FromResult<string?>("field " + arguments["q"]);
            },
        };
        var gateway = new Gateway(contract: """[{"name":"fill_field","risk":"write"}]""")
            .Calls(("call-1", "fill_field", """{"q":"a"}""")).Says("Filled.") // Auto: runs unasked
            .Calls(("call-2", "fill_field", """{"q":"y"}""")).Says("Filled.") // Auto: a hook asks
            .Calls(("call-3", "fill_field", """{"q":"b"}""")).Says("Filled.") // Ask: the policy asks; "for this chat"
            .Calls(("call-4", "fill_field", """{"q":"c"}""")).Says("Filled.") // Ask: answered by "for this chat"
            .Calls(("call-5", "fill_field", """{"q":"x"}""")).Says("Not filled."); // a hook denies
        var hooks = new DescribeHooks(order);
        var cards = new List<ApprovalRequest>();
        using var agent = gateway.Builder().AddTool(fill).AddHooks(hooks).UseApprovals((r, _) =>
        {
            order.Add("card " + r.Arguments["q"]);
            cards.Add(r);
            return Task.FromResult(ApprovalDecision.ApproveForSession());
        }).Build();

        var auto = await agent.StartSessionAsync(ToolMode.Auto);
        await auto.SendAsync("Fill a.");
        await auto.SendAsync("Fill y.");
        var ask = await agent.StartSessionAsync(ToolMode.Ask);
        await ask.SendAsync("Fill b.");
        await ask.SendAsync("Fill c.");
        await ask.SendAsync("Fill x.");

        Assert.Equal(new[]
        {
            "look a", "run a",
            "look y", "describe y", "card y", "run y",
            "look b", "describe b", "card b", "run b",
            "look c", "run c",
            "look x",
        }, order);
        Assert.Equal(new[] { "field y", "field b" }, cards.Select(c => c.Target));
    }

    /// <summary>Asks about <c>q = y</c>, denies <c>q = x</c>, and notes each look.</summary>
    private sealed class DescribeHooks : AgentHooks
    {
        private readonly List<string> _order;

        public DescribeHooks(List<string> order) => _order = order;

        public override Task<ToolHookVerdict> BeforeToolCallAsync(ToolCallContext context, CancellationToken cancellationToken)
        {
            var q = context.Arguments["q"]?.ToString();
            _order.Add("look " + q);
            return Task.FromResult(q == "y" ? ToolHookVerdict.Ask(Reason) : q == "x" ? ToolHookVerdict.Deny("not x") : ToolHookVerdict.Continue);
        }
    }
}
