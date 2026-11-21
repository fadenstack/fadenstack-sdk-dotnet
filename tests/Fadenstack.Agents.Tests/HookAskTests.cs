using Fadenstack.Agents.Audit;
using Fadenstack.Agents.Sessions;
using Fadenstack.Client.Tests;
using Fadenstack.Governance;
using Fadenstack.Tools;
using Microsoft.Extensions.AI;
using Xunit;
using static Fadenstack.Agents.Tests.ApprovalTests;
using Card = Fadenstack.Agents.Tests.BypassTests.Card;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// A hook's Ask is a rule of its own (0.3.1; the owner, 20 Nov 2026): in every tool mode the person is asked about this very call, the
/// card carries the hook's reason and offers allow once and deny only, and nothing standing answers it: not "for this chat", not
/// "always", not a grant for a time, a stretch of work or Bypass. Without an approval handler the call is declined. The hooks learn which
/// call a card is for and how it was decided (<see cref="IAgentApprovalHooks"/>), and what a tool's <see cref="AgentTool.Describe"/> is
/// promised. TypeScript: <c>hookAsk.test.ts</c>.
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
        Assert.Equal("The person declined this call of 'add_comment' and it was not run. Do not retry this call unless the person asks for it. Their reason: Not this one.", told.GetProperty("content").GetString());
    }

    /// <summary>A hook that notes each point of a call (before, requested, decided, after) and asks about the calls <c>ask</c> picks.</summary>
    internal sealed class Watcher : AgentHooks
    {
        private readonly List<string> _order;
        private readonly Func<ToolCallContext, bool> _ask;

        public Watcher(List<string> order, Func<ToolCallContext, bool>? ask = null) => (_order, _ask) = (order, ask ?? (_ => false));

        public List<ToolApprovalContext> Requested { get; } = new();

        public List<ToolApprovalResult> Decided { get; } = new();

        private void Note(string text)
        {
            lock (_order)
            {
                _order.Add(text);
            }
        }

        public override Task<ToolHookVerdict> BeforeToolCallAsync(ToolCallContext context, CancellationToken cancellationToken)
        {
            Note("before " + context.CallId);
            return Task.FromResult(_ask(context) ? ToolHookVerdict.Ask(Reason) : ToolHookVerdict.Continue);
        }

        public override Task ApprovalRequestedAsync(ToolApprovalContext context, CancellationToken cancellationToken)
        {
            Note("requested " + context.CallId);
            lock (Requested)
            {
                Requested.Add(context);
            }
            return Task.CompletedTask;
        }

        public override Task ApprovalDecidedAsync(ToolApprovalResult result, CancellationToken cancellationToken)
        {
            Note($"decided {result.CallId} {result.Outcome}");
            lock (Decided)
            {
                Decided.Add(result);
            }
            return Task.CompletedTask;
        }

        public override Task AfterToolCallAsync(ToolCallResult result, CancellationToken cancellationToken)
        {
            Note($"after {result.CallId} {result.Outcome}");
            return Task.CompletedTask;
        }
    }

    private const string NoteContract = """[{"name":"note","risk":"write"}]""";

    /// <summary>A write tool that notes its runs, and says what a call acts on.</summary>
    private static AgentTool NoteTool(List<string> order) =>
        new(AIFunctionFactory.Create(new Func<string, string>(text => { lock (order) { order.Add("run"); } return "noted " + text; }), "note"), ToolClass.Write)
        {
            Describe = (arguments, _) =>
            {
                lock (order)
                {
                    order.Add("describe");
                }
                return Task.FromResult<string?>($"note \"{arguments["text"]}\"");
            },
        };

    [Fact]
    public async Task The_card_callbacks_come_in_order_with_the_calls_ids_before_describe_requested_card_decided_tool_after()
    {
        var order = new List<string>();
        var hook = new Watcher(order, c => c.CallId == "call-1");
        var gateway = new Gateway(contract: NoteContract)
            .Calls(("call-1", "note", """{"text":"a"}""")).Says("Noted.") // Auto: the hook asks
            .Calls(("call-2", "note", """{"text":"b"}""")).Says("Noted.") // Auto: runs unasked, no card
            .Calls(("call-3", "note", """{"text":"c"}""")).Says("Not noted."); // Ask: the policy asks, the person says no
        using var agent = gateway.Builder().AddTool(NoteTool(order)).AddHooks(hook).UseApprovals((r, _) =>
        {
            order.Add("card " + r.CallId);
            return Task.FromResult(r.CallId == "call-3" ? ApprovalDecision.Deny() : ApprovalDecision.ApproveForSession());
        }).Build();

        var auto = await agent.StartSessionAsync(ToolMode.Auto);
        var first = await auto.SendAsync("Note a.");
        await auto.SendAsync("Note b.");
        var ask = await agent.StartSessionAsync(ToolMode.Ask);
        var third = await ask.SendAsync("Note c.");

        Assert.Equal(new[]
        {
            "before call-1", "describe", "requested call-1", "card call-1", "decided call-1 Allowed", "run", "after call-1 Ok",
            "before call-2", "run", "after call-2 Ok",
            "before call-3", "describe", "requested call-3", "card call-3", "decided call-3 Denied", "after call-3 Denied",
        }, order);
        var (requested, decided) = (hook.Requested[0], hook.Decided[0]);
        Assert.Equal((Gateway.Slug, auto.Id, first.TurnId, "note", "host", (string?)null, ToolClass.Write, "call-1", true),
            (requested.AgentName, requested.SessionId, requested.TurnId, requested.ToolName, requested.Source, requested.Server, requested.Class,
                requested.CallId, requested.AskedByHook));
        Assert.Equal((auto.Id, "call-1", ApprovalOutcome.Allowed, ApprovalScopes.Once), (decided.SessionId, decided.CallId, decided.Outcome, decided.Scope)); // once only
        Assert.Equal((ask.Id, third.TurnId, "call-3", false), (hook.Requested[1].SessionId, hook.Requested[1].TurnId, hook.Requested[1].CallId, hook.Requested[1].AskedByHook));
        Assert.Equal((ask.Id, "call-3", ApprovalOutcome.Denied, (string?)null), (hook.Decided[1].SessionId, hook.Decided[1].CallId, hook.Decided[1].Outcome, hook.Decided[1].Scope));
    }

    [Fact]
    public async Task The_card_callbacks_tell_the_scope_of_a_policy_card_and_say_nothing_of_a_call_a_standing_approval_answers()
    {
        var order = new List<string>();
        var hook = new Watcher(order);
        var gateway = new Gateway(contract: NoteContract)
            .Calls(("call-1", "note", """{"text":"a"}""")).Says("Noted.")
            .Calls(("call-2", "note", """{"text":"b"}""")).Says("Noted.");
        using var agent = gateway.Builder().AddTool(NoteTool(order)).AddHooks(hook)
            .UseApprovals((_, _) => Task.FromResult(ApprovalDecision.ApproveForSession())).Build();
        var session = await agent.StartSessionAsync(ToolMode.Ask);

        await session.SendAsync("Note a.");
        await session.SendAsync("Note b."); // answered by "for this chat": no card

        var decided = Assert.Single(hook.Decided);
        Assert.Equal(("call-1", ApprovalOutcome.Allowed, ApprovalScopes.Chat, false), (decided.CallId, decided.Outcome, decided.Scope, decided.AskedByHook));
        Assert.Equal("call-1", Assert.Single(hook.Requested).CallId);
    }

    [Fact]
    public async Task Two_sessions_with_identical_arguments_and_call_ids_get_their_own_callbacks_each_with_its_own_answer()
    {
        var order = new List<string>();
        var hook = new Watcher(order, _ => true);
        var cards = new Dictionary<string, TaskCompletionSource<ApprovalDecision>>();
        var asked = new SemaphoreSlim(0);
        var same = ("call-1", "note", """{"text":"same"}""");
        var gateway = new Gateway(contract: NoteContract).Calls(same).Calls(same).Says("Not noted.").Says("Noted.");
        using var agent = gateway.Builder().AddTool(NoteTool(order)).AddHooks(hook).UseApprovals((r, ct) =>
        {
            var card = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => card.TrySetCanceled());
            lock (cards)
            {
                cards[r.SessionId!] = card;
            }
            asked.Release();
            return card.Task;
        }).Build();
        var a = await agent.StartSessionAsync(ToolMode.Auto);
        var b = await agent.StartSessionAsync(ToolMode.Auto);

        var turnA = Task.Run(() => a.SendAsync("Note it."));
        Assert.True(await asked.WaitAsync(TimeSpan.FromSeconds(10)));
        var turnB = Task.Run(() => b.SendAsync("Note it."));
        Assert.True(await asked.WaitAsync(TimeSpan.FromSeconds(10))); // two cards for the identical call are open at once
        cards[b.Id].SetResult(ApprovalDecision.Deny());
        await turnB;
        cards[a.Id].SetResult(ApprovalDecision.Approve());
        await turnA;

        Assert.Equal(new[] { (a.Id, "call-1"), (b.Id, "call-1") }, hook.Requested.Select(c => (c.SessionId, c.CallId)));
        Assert.Equal(new[] { (b.Id, "call-1", ApprovalOutcome.Denied), (a.Id, "call-1", ApprovalOutcome.Allowed) },
            hook.Decided.Select(d => (d.SessionId, d.CallId, d.Outcome)));
        Assert.Equal(1, order.Count(o => o == "run")); // only the call the person allowed ran, in its own session
        Assert.Equal("ok", Str(a.Transcript.Single(e => e.Type == EntryTypes.ToolComplete).Data, "outcome"));
        Assert.Equal("denied", Str(b.Transcript.Single(e => e.Type == EntryTypes.ToolComplete).Data, "outcome"));
    }

    [Fact]
    public async Task A_card_the_turns_stop_ended_is_decided_cancelled_before_the_after_hook_and_the_tool_does_not_run()
    {
        var order = new List<string>();
        var hook = new Watcher(order, _ => true);
        var asked = new SemaphoreSlim(0);
        var gateway = new Gateway(contract: NoteContract).Calls(("call-1", "note", """{"text":"a"}"""));
        using var agent = gateway.Builder().AddTool(NoteTool(order)).AddHooks(hook).UseApprovals((_, ct) =>
        {
            var card = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously); // the person never answers
            ct.Register(() => card.TrySetCanceled(ct));
            asked.Release();
            return card.Task;
        }).Build();
        var session = await agent.StartSessionAsync(ToolMode.Auto);

        var turn = Task.Run(async () =>
        {
            try
            {
                await session.SendAsync("Note a.");
                return false;
            }
            catch (OperationCanceledException)
            {
                return true; // stopped
            }
        });
        Assert.True(await asked.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(session.Stop());

        Assert.True(await turn);
        Assert.Equal(new[] { "before call-1", "describe", "requested call-1", "decided call-1 Cancelled", "after call-1 Cancelled" }, order);
    }

    /// <summary>Asks about every call, and throws in both card callbacks.</summary>
    private sealed class ThrowingAtTheCard : AgentHooks
    {
        public override Task<ToolHookVerdict> BeforeToolCallAsync(ToolCallContext context, CancellationToken cancellationToken) =>
            Task.FromResult(ToolHookVerdict.Ask(Reason));

        public override Task ApprovalRequestedAsync(ToolApprovalContext context, CancellationToken cancellationToken) =>
            throw new ArgumentException($"requested {Sentinel}");

        public override Task ApprovalDecidedAsync(ToolApprovalResult result, CancellationToken cancellationToken) =>
            Task.FromException(new NotSupportedException($"decided {Sentinel}"));
    }

    private const string Sentinel = "SENTINEL-HOOK-42";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_hook_that_throws_at_the_card_never_lets_a_call_through_nor_breaks_the_run_and_is_logged_without_the_message(bool approve)
    {
        var logs = new CapturingLoggerFactory();
        var order = new List<string>();
        var later = new Watcher(order);
        var gateway = new Gateway(contract: NoteContract).Calls(("call-1", "note", """{"text":"a"}""")).Says("Done.");
        using var agent = gateway.Builder().AddTool(NoteTool(order)).UseLogging(logs).AddHooks(new ThrowingAtTheCard(), -1).AddHooks(later, 0)
            .UseApprovals((_, _) => Task.FromResult(approve ? ApprovalDecision.Approve() : ApprovalDecision.Deny())).Build();
        var session = await agent.StartSessionAsync(ToolMode.Auto);

        var result = await session.SendAsync("Note a.");

        Assert.Equal((approve ? ChatOutcome.Completed : ChatOutcome.ToolDenied, "Done."), (result.Outcome, result.Text));
        Assert.Equal(approve ? 1 : 0, order.Count(o => o == "run")); // the person's answer stands
        Assert.Contains("requested call-1", order); // the hook after the throwing one is still told
        Assert.Contains($"decided call-1 {(approve ? ApprovalOutcome.Allowed : ApprovalOutcome.Denied)}", order);
        var failures = logs.Entries.Where(e => e.EventId == 2060).ToList();
        Assert.Equal(2, failures.Count);
        Assert.All(failures, f => Assert.Contains(nameof(ThrowingAtTheCard), f.Message));
        Assert.Contains(nameof(ArgumentException), failures[0].Message);
        Assert.Contains(nameof(NotSupportedException), failures[1].Message);
        Assert.DoesNotContain(logs.Texts, t => t.Contains(Sentinel));
    }

    /// <summary>A hook written against <see cref="IAgentHooks"/> alone, as before 0.3.1; and one that adds the card's points.</summary>
    private class Plain : IAgentHooks
    {
        public List<string> Seen { get; } = new();

        public Task BeforeModelCallAsync(ModelCallContext context, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task AfterModelCallAsync(ModelCallResult result, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ToolHookVerdict> BeforeToolCallAsync(ToolCallContext context, CancellationToken cancellationToken)
        {
            Seen.Add("before");
            return Task.FromResult(ToolHookVerdict.Ask(Reason));
        }

        public Task AfterToolCallAsync(ToolCallResult result, CancellationToken cancellationToken)
        {
            Seen.Add("after " + result.Outcome);
            return Task.CompletedTask;
        }
    }

    private sealed class PlainWithCard : Plain, IAgentApprovalHooks
    {
        public Task ApprovalRequestedAsync(ToolApprovalContext context, CancellationToken cancellationToken)
        {
            Seen.Add("requested " + context.CallId);
            return Task.CompletedTask;
        }

        public Task ApprovalDecidedAsync(ToolApprovalResult result, CancellationToken cancellationToken)
        {
            Seen.Add($"decided {result.CallId} {result.Outcome}");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_hook_on_IAgentHooks_alone_works_as_before_and_one_that_adds_IAgentApprovalHooks_is_told()
    {
        var (plain, withCard) = (new Plain(), new PlainWithCard());
        var gateway = new Gateway(contract: NoteContract).Calls(("call-1", "note", """{"text":"a"}""")).Says("Noted.");
        using var agent = gateway.Builder().AddTool(NoteTool(new List<string>())).AddHooks(plain).AddHooks(withCard)
            .UseApprovals((_, _) => Task.FromResult(ApprovalDecision.Approve())).Build();

        await (await agent.StartSessionAsync(ToolMode.Auto)).SendAsync("Note a.");

        Assert.Equal(new[] { "before", "after Ok" }, plain.Seen);
        Assert.Equal(new[] { "before", "requested call-1", "decided call-1 Allowed", "after Ok" }, withCard.Seen);
        Assert.True(typeof(IAgentApprovalHooks).IsAssignableFrom(typeof(AgentHooks)));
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

    /// <summary>Asks about every call and keeps the arguments' hash it was given at each point.</summary>
    private sealed class HashWatcher : AgentHooks
    {
        public List<string> Before { get; } = new();

        public List<string> Requested { get; } = new();

        public List<string> Decided { get; } = new();

        public override Task<ToolHookVerdict> BeforeToolCallAsync(ToolCallContext context, CancellationToken cancellationToken)
        {
            Before.Add(context.ArgumentsSha256);
            return Task.FromResult(ToolHookVerdict.Ask(Reason));
        }

        public override Task ApprovalRequestedAsync(ToolApprovalContext context, CancellationToken cancellationToken)
        {
            Requested.Add(context.ArgumentsSha256);
            return Task.CompletedTask;
        }

        public override Task ApprovalDecidedAsync(ToolApprovalResult result, CancellationToken cancellationToken)
        {
            Decided.Add(result.ArgumentsSha256);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task The_arguments_hash_ties_what_a_hook_looked_at_to_the_card_and_to_the_record()
    {
        // The lanes session's hardening point (20 Nov): a hash, not the arguments, in every point a hook sees, equal to the card's and to
        // what the record of tool calls keeps (the hash of the arguments as the model sent them).
        var hook = new HashWatcher();
        var cards = new List<ApprovalRequest>();
        var runs = new RunWatcher();
        var gateway = new Gateway(contract: NoteContract)
            .Calls(("call-1", "note", """{"text":"a"}""")).Says("Noted.")
            .Calls(("call-2", "note", """{"text":"b"}""")).Says("Noted.");
        using var agent = gateway.Builder().AddTool(NoteTool(new List<string>())).AddHooks(hook).AddToolStage(StageOrder.Custom, runs).UseApprovals((r, _) =>
        {
            cards.Add(r);
            return Task.FromResult(ApprovalDecision.Approve());
        }).Build();
        var session = await agent.StartSessionAsync(ToolMode.Auto);

        await session.SendAsync("Note a.");
        await session.SendAsync("Note b.");

        Assert.Equal(new[] { AuditChain.ArgumentsSha256("""{"text":"a"}"""), AuditChain.ArgumentsSha256("""{"text":"b"}""") }, hook.Before);
        Assert.All(hook.Before, h => Assert.Matches("^[0-9a-f]{64}$", h));
        Assert.Equal(hook.Before, hook.Requested);
        Assert.Equal(hook.Before, hook.Decided);
        Assert.Equal(hook.Before, cards.Select(c => c.ArgumentsSha256));
        Assert.Equal(hook.Before, runs.Hashes.Select(h => h!)); // and the run itself (rc.4: the lanes' call_changed check)
        Assert.NotEqual(hook.Before[0], hook.Before[1]);
    }

    /// <summary>A stage that keeps the arguments' hash of each call it runs, then changes the arguments, which must not change the hash.</summary>
    private sealed class RunWatcher : IToolStage
    {
        public List<string?> Hashes { get; } = new();

        public Task<object?> InvokeAsync(ToolInvocation invocation, ToolInvoker next, CancellationToken cancellationToken)
        {
            Hashes.Add(invocation.ArgumentsSha256);
            invocation.Arguments["text"] = "changed by a stage";
            Assert.Equal(Hashes[Hashes.Count - 1], invocation.ArgumentsSha256);
            return next(invocation, cancellationToken);
        }
    }

    /// <summary>Asks about every call; told of the card, it says so and waits for the turn's stop. Keeps how the card ended.</summary>
    private sealed class SlowAtTheCard : AgentHooks
    {
        public SemaphoreSlim Told { get; } = new(0);

        public List<ApprovalOutcome> Decided { get; } = new();

        public override Task<ToolHookVerdict> BeforeToolCallAsync(ToolCallContext context, CancellationToken cancellationToken) =>
            Task.FromResult(ToolHookVerdict.Ask(Reason));

        public override async Task ApprovalRequestedAsync(ToolApprovalContext context, CancellationToken cancellationToken)
        {
            Told.Release();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public override Task ApprovalDecidedAsync(ToolApprovalResult result, CancellationToken cancellationToken)
        {
            lock (Decided)
            {
                Decided.Add(result.Outcome);
            }
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_turn_stopped_while_the_hooks_are_told_of_a_card_tells_only_the_hooks_already_told_how_it_ended()
    {
        // 0.3.1-rc.2 told every hook how the card ended, so the hook after the slow one heard of a decision for a card it never heard of.
        var order = new List<string>();
        var slow = new SlowAtTheCard();
        var later = new Watcher(order);
        var asked = 0;
        var gateway = new Gateway(contract: NoteContract).Calls(("call-1", "note", """{"text":"a"}"""));
        using var agent = gateway.Builder().AddTool(NoteTool(order)).AddHooks(slow, -1).AddHooks(later, 0).UseApprovals((_, _) =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult(ApprovalDecision.Approve());
        }).Build();
        var session = await agent.StartSessionAsync(ToolMode.Auto);

        var turn = Task.Run(async () =>
        {
            try
            {
                await session.SendAsync("Note a.");
            }
            catch (OperationCanceledException)
            {
                // stopped
            }
        });
        Assert.True(await slow.Told.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(session.Stop());
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new[] { ApprovalOutcome.Cancelled }, slow.Decided); // told of the card, so told how it ended
        Assert.Empty(later.Requested);
        Assert.Empty(later.Decided); // never told of the card, so not told how it ended
        Assert.Equal(0, asked); // the person was not asked
        Assert.DoesNotContain("run", order);
    }

    [Fact]
    public async Task A_handler_that_gives_up_waiting_ends_the_card_timed_out_and_the_tool_does_not_run()
    {
        // As a delegated agent's handler does when its caller does not answer in time: a cancellation of its own, the turn still running.
        var order = new List<string>();
        var hook = new Watcher(order, _ => true);
        var gateway = new Gateway(contract: NoteContract).Calls(("call-1", "note", """{"text":"a"}""")).Says("Not noted.");
        using var agent = gateway.Builder().AddTool(NoteTool(order)).AddHooks(hook)
            .UseApprovals((_, _) => Task.FromCanceled<ApprovalDecision>(new CancellationToken(canceled: true))).Build();
        var session = await agent.StartSessionAsync(ToolMode.Auto);

        var result = await session.SendAsync("Note a.");

        Assert.Equal("Not noted.", result.Text);
        Assert.Equal("call-1", Assert.Single(hook.Requested).CallId);
        var decided = Assert.Single(hook.Decided);
        Assert.Equal(("call-1", ApprovalOutcome.TimedOut, (string?)null), (decided.CallId, decided.Outcome, decided.Scope));
        Assert.DoesNotContain("run", order);
    }

    [Fact]
    public async Task A_handler_that_fails_ends_the_card_cancelled_and_the_tool_does_not_run()
    {
        var order = new List<string>();
        var hook = new Watcher(order, _ => true);
        var gateway = new Gateway(contract: NoteContract).Calls(("call-1", "note", """{"text":"a"}""")).Says("Noted.");
        using var agent = gateway.Builder().AddTool(NoteTool(order)).AddHooks(hook)
            .UseApprovals((_, _) => throw new InvalidOperationException("The card could not be shown.")).Build();
        var session = await agent.StartSessionAsync(ToolMode.Auto);

        var thrown = await Record.ExceptionAsync(() => session.SendAsync("Note a."));

        Assert.IsType<InvalidOperationException>(thrown); // the handler's failure is the app's to see
        Assert.Equal("call-1", Assert.Single(hook.Requested).CallId);
        Assert.Equal(("call-1", ApprovalOutcome.Cancelled), (Assert.Single(hook.Decided).CallId, hook.Decided[0].Outcome));
        Assert.DoesNotContain("run", order);
    }
}
