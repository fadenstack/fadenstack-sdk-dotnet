using System.ComponentModel;
using System.Globalization;
using Fadenstack.Agents;
using Fadenstack.Agents.Sessions;
using Fadenstack.Agents.Tests;
using Fadenstack.Client.Tests;
using Fadenstack.Governance;
using Fadenstack.Tools;
using Fadenstack.UI.Parts;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Tests;

/// <summary>
/// One item per tool call (sdk 0.3.7, the owner's pick of 27 Dec 2026): an answered approval card folds into its call's row. The card
/// stays in the turn's parts for hosts that read it; the row says the answer and, opened, what the card said.
/// </summary>
public class FoldedApprovalTests
{
    private static AgentChatViewModel Chat(Gateway gateway, ISessionStore? store = null)
    {
        var broker = new ApprovalBroker();
        var agent = gateway.Builder(store).AddTools(new PageTools()).UseApprovals(broker).Build();
        return new AgentChatViewModel(agent, broker, InlineDispatcher.Instance, new AgentChatOptions { RenderInterval = TimeSpan.Zero });
    }

    private static async Task<T> WaitFor<T>(AgentChatViewModel chat) where T : ResponsePart
    {
        for (var i = 0; i < 500; i++)
        {
            try
            {
                if (chat.Turns.LastOrDefault()?.Parts.ToSnapshot().OfType<T>().FirstOrDefault() is { } part)
                {
                    return part;
                }
            }
            catch (InvalidOperationException)
            {
                // changed while read
            }
            await Task.Delay(10);
        }
        throw new TimeoutException(typeof(T).Name);
    }

    [Fact]
    public async Task An_allowed_card_folds_into_its_row_which_then_says_allowed()
    {
        var chat = Chat(new Gateway().Calls(("call-1", "add_comment", """{"page":2,"text":"ok"}""")).Says("Added."));
        await chat.InitializeAsync();
        var sending = chat.SendAsync("Comment page 2.");
        var card = await WaitFor<ApprovalPart>(chat);
        var tool = await WaitFor<ToolCallPart>(chat);

        // Still a question: the card shows, the row says nothing of an answer.
        Assert.Same(card, tool.Approval);
        Assert.Equal((false, "", false), (card.IsFolded, tool.Decision, tool.HasDecision));
        Assert.Equal("", tool.WhyAsked);
        var changed = new List<string?>();
        tool.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var folded = new List<string?>();
        card.PropertyChanged += (_, e) => folded.Add(e.PropertyName);

        card.AllowCommand.Execute(null);
        await sending;

        var turn = chat.Turns.Single();
        Assert.Equal(new[] { typeof(ApprovalPart), typeof(ToolCallPart), typeof(MarkdownPart) }, turn.Parts.Select(p => p.GetType()));
        Assert.True(card.IsFolded);
        Assert.Contains(nameof(ApprovalPart.IsFolded), folded);
        Assert.Equal(("Allowed", true, false), (tool.Decision, tool.HasDecision, tool.IsDecisionRefused));
        Assert.Equal("Ran add_comment, Allowed", tool.AccessibleName);
        Assert.Equal(card.Reason, tool.WhyAsked);
        Assert.NotEqual("", tool.WhyAsked);
        Assert.True(tool.HasDetails);
        Assert.Contains(nameof(ToolCallPart.Decision), changed);
        Assert.Contains(nameof(ToolCallPart.AccessibleName), changed);
    }

    [Fact]
    public async Task A_denied_card_folds_and_its_row_says_denied_with_the_reason_given()
    {
        var chat = Chat(new Gateway().Calls(("call-1", "delete_page", """{"page":2}""")).Says("Not deleted."));
        await chat.InitializeAsync();
        var sending = chat.SendAsync("Delete page 2.");
        var card = await WaitFor<ApprovalPart>(chat);
        card.DenyReason = "It is the cover page.";
        card.DenyCommand.Execute(null);
        await sending;

        var tool = chat.Turns.Single().Parts.OfType<ToolCallPart>().Single();
        Assert.True(card.IsFolded);
        Assert.Equal(("Denied", true), (tool.Decision, tool.IsDecisionRefused));
        Assert.Equal("Your reason: It is the cover page.", tool.DeclinedReasonText);
        Assert.Equal("delete_page was not run, Denied", tool.AccessibleName);
    }

    [Fact]
    public async Task A_card_stopped_with_its_turn_folds_and_its_row_says_stopped()
    {
        var chat = Chat(new Gateway().Calls(("call-1", "stamp", "{}")));
        await chat.InitializeAsync();
        var sending = chat.SendAsync("Stamp it.");
        var card = await WaitFor<ApprovalPart>(chat);
        chat.StopCommand.Execute(null);
        await sending;

        var tool = chat.Turns.Single().Parts.OfType<ToolCallPart>().Single();
        Assert.Equal((ApprovalState.Stopped, true), (card.State, card.IsFolded));
        Assert.Equal((card.StateText, true), (tool.Decision, tool.IsDecisionRefused));
        Assert.Equal("", tool.DeclinedReasonText);
    }

    [Fact]
    public async Task A_reopened_chat_folds_its_answered_cards_into_their_rows()
    {
        var store = new MemorySessionStore();
        var chat = Chat(new Gateway()
            .Calls(("call-1", "delete_page", """{"page":2}""")).Says("Not deleted.")
            .Calls(("call-2", "add_comment", """{"page":1,"text":"a"}""")).Says("Added."), store);
        await chat.InitializeAsync();
        var first = chat.SendAsync("Delete page 2.");
        var denied = await WaitFor<ApprovalPart>(chat);
        denied.DenyReason = "It is the cover page.";
        denied.DenyCommand.Execute(null);
        await first;
        var second = chat.SendAsync("Comment page 1.");
        for (var i = 0; i < 500 && chat.Turns.Count < 2; i++)
        {
            await Task.Delay(10);
        }
        (await WaitFor<ApprovalPart>(chat)).AllowForSessionCommand.Execute(null);
        await second;

        var again = Chat(new Gateway(), store);
        await again.InitializeAsync();
        await again.OpenSessionAsync(chat.CurrentSessionId!);
        var (card0, tool0) = (again.Turns[0].Parts.OfType<ApprovalPart>().Single(), again.Turns[0].Parts.OfType<ToolCallPart>().Single());
        Assert.Same(card0, tool0.Approval);
        Assert.True(card0.IsFolded);
        Assert.Equal(("Denied", true, "Your reason: It is the cover page."), (tool0.Decision, tool0.IsDecisionRefused, tool0.DeclinedReasonText));
        var (card1, tool1) = (again.Turns[1].Parts.OfType<ApprovalPart>().Single(), again.Turns[1].Parts.OfType<ToolCallPart>().Single());
        Assert.True(card1.IsFolded);
        Assert.Equal(("Allowed for this chat", false), (tool1.Decision, tool1.IsDecisionRefused));
    }

    private static readonly UiStrings English = new(CultureInfo.GetCultureInfo("en"));

    private static ApprovalPart Answered(string callId) =>
        new(new ApprovalRequest { CallId = callId, ToolName = "add_comment" }, ApprovalState.Approved, 200, English);

    [Fact]
    public void A_card_with_no_row_stays_a_card()
    {
        var turn = new TurnViewModel(null, "Go.", DateTimeOffset.UtcNow, 200);
        var card = Answered("call-1");
        turn.AddApprovalPart(card);
        Assert.Equal((false, null), (card.IsFolded, card.Tool));
    }

    [Fact]
    public void A_row_that_comes_after_its_card_takes_it()
    {
        var turn = new TurnViewModel(null, "Go.", DateTimeOffset.UtcNow, 200);
        turn.Retext(English);
        var card = Answered("call-1");
        turn.AddApprovalPart(card);
        turn.ToolCompleted(new ToolCallCompleted("call-1", "add_comment", "host", "ok", "added", TimeSpan.FromSeconds(1)));

        var tool = turn.Parts.OfType<ToolCallPart>().Single();
        Assert.Same(card, tool.Approval);
        Assert.Equal((true, "Allowed"), (card.IsFolded, tool.Decision));
    }

    [Fact]
    public void A_language_change_retells_the_rows_answer()
    {
        var turn = new TurnViewModel(null, "Go.", DateTimeOffset.UtcNow, 200);
        turn.Retext(English);
        turn.ToolStarted(new ToolCallStarted("call-1", "add_comment", ToolClass.Write, "host", new Dictionary<string, object?>()));
        turn.AddApprovalPart(Answered("call-1"));
        var tool = turn.Parts.OfType<ToolCallPart>().Single();
        Assert.Equal("Allowed", tool.Decision);
        var changed = new List<string?>();
        ((INotifyPropertyChanged)tool).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        turn.Retext(new UiStrings(CultureInfo.GetCultureInfo("de")));

        Assert.Equal("Zugelassen", tool.Decision);
        Assert.EndsWith(", Zugelassen", tool.AccessibleName);
        Assert.Contains(changed, n => n is null or "" or nameof(ToolCallPart.Decision));
    }

    [Fact]
    public async Task The_opened_row_of_a_server_tool_shows_the_arguments_and_the_warning_the_card_showed()
    {
        const string repo = "mcp.github.delete_repo";
        var chat = Chat(new Gateway().Then(
            Gateway.Custom("faden.approval_required", new
            {
                approvalId = "ap-1", toolCallId = "gw-1", toolCallName = repo, message = "Deleting needs your OK.", timeoutS = 300,
                toolClass = "destructive", rule = true, arguments = """{"repo":"acme/site"}""", argumentsTruncated = true,
            }),
            FakeServer.Fadenstack(new { type = "TOOL_CALL_START", toolCallId = "gw-1", toolCallName = repo }),
            FakeServer.Fadenstack(new { type = "TOOL_CALL_END", toolCallId = "gw-1", toolCallName = repo, durationMs = 5 }),
            Gateway.Text("Deleted."), Gateway.Finish("stop"), FakeServer.Done));
        await chat.InitializeAsync();
        var sending = chat.SendAsync("Delete it.");
        var card = await Waiting(chat);
        var shown = (card.ArgumentsText, card.ArgumentsNote, card.ClassLabel);
        card.AllowCommand.Execute(null);
        await sending;

        var tool = chat.Turns.Single().Parts.OfType<ToolCallPart>().Single();
        Assert.Equal(("", ""), (tool.ArgumentsText, tool.ArgumentsNote)); // formatted only when opened
        Assert.True(tool.HasDetails);
        var changed = new List<string?>();
        tool.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        tool.IsExpanded = true;

        Assert.Contains("acme/site", tool.ArgumentsText);
        Assert.Equal(shown, (tool.ArgumentsText, tool.ArgumentsNote, tool.DangerLabel));
        Assert.NotEqual("", tool.ArgumentsNote);
        Assert.Equal("", tool.SourceLine); // not a local MCP server's tool
        Assert.Contains(nameof(ToolCallPart.ArgumentsNote), changed);
    }

    [Fact]
    public void The_row_of_a_local_mcp_tool_says_where_the_tool_comes_from_and_keeps_its_own_arguments()
    {
        var turn = new TurnViewModel(null, "Go.", DateTimeOffset.UtcNow, 200);
        turn.Retext(English);
        turn.ToolStarted(new ToolCallStarted("call-1", "move_file", ToolClass.Write, "mcp", new Dictionary<string, object?> { ["to"] = "archive" }));
        var tool = turn.Parts.OfType<ToolCallPart>().Single();
        tool.IsExpanded = true;
        var changed = new List<string?>();
        tool.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var card = new ApprovalPart(new ApprovalRequest
        {
            CallId = "call-1", ToolName = "move_file", Source = "mcp", Server = "Files", ToolClass = ToolClass.Write,
            Arguments = new Dictionary<string, object?> { ["to"] = "archive" },
        }, ApprovalState.Approved, 200, English);

        turn.AddApprovalPart(card);

        Assert.Equal("From Files, an MCP server on this computer", tool.SourceLine);
        Assert.Contains(nameof(ToolCallPart.SourceLine), changed);
        Assert.Equal("", tool.DangerLabel); // the card showed no warning
        Assert.Contains("\"to\": \"archive\"", tool.ArgumentsText);
        Assert.Equal("", tool.ArgumentsNote);
    }

    // A model may give a later round's call the same id again (ids are its own words). Each answered card stays with its own call.

    private const string Search = "mcp.search.web";

    // Without a rule the card offers "Allow for this chat", and a later call of the tool then needs no card.
    private static string Held(string approvalId, bool rule = true) => Gateway.Custom("faden.approval_required", new
    {
        approvalId, toolCallId = "call_0", toolCallName = Search, message = "The tool mode asks.", timeoutS = 300, toolClass = "read", rule,
    });

    private static string Started() => FakeServer.Fadenstack(new { type = "TOOL_CALL_START", toolCallId = "call_0", toolCallName = Search });

    private static string Ended(bool allowed) =>
        FakeServer.Fadenstack(new { type = "TOOL_CALL_END", toolCallId = "call_0", toolCallName = Search, error = !allowed, durationMs = 5 });

    private static string Round(bool allowed) => Gateway.Custom("faden.gateway_round", new
    {
        messages = new object[]
        {
            new { role = "assistant", content = "", tool_calls = new[] { new { id = "call_0", type = "function", function = new { name = Search, arguments = "{}" } } } },
            new { role = "tool", tool_call_id = "call_0", content = allowed ? "Three pages." : "The user declined." },
        },
    });

    // The gateway says a call started before it asks (core 0.7), or only after the person allowed it (and then nothing for a declined one).
    private static string[] HeldRound(string approvalId, bool allowed, bool startFirst) =>
        startFirst ? new[] { Started(), Held(approvalId), Ended(allowed), Round(allowed) }
        : allowed ? new[] { Held(approvalId), Started(), Ended(allowed), Round(allowed) }
        : new[] { Held(approvalId), Round(allowed) };

    private static async Task<ApprovalPart> Waiting(AgentChatViewModel chat)
    {
        for (var i = 0; i < 500; i++)
        {
            var card = chat.Turns.ToSnapshot().SelectMany(t => t.Parts.ToSnapshot()).OfType<ApprovalPart>().FirstOrDefault(p => p.IsPending);
            if (card is not null)
            {
                return card;
            }
            await Task.Delay(10);
        }
        throw new TimeoutException("No approval card.");
    }

    private static string Shown(TurnViewModel turn) => string.Join(" | ", turn.Parts.Select(p => p switch
    {
        ApprovalPart c => $"card {c.StateText}{(c.IsFolded ? " folded" : "")}",
        ToolCallPart t => $"row {t.State} {t.Decision}".TrimEnd(),
        MarkdownPart => "text",
        _ => p.GetType().Name,
    }));

    [Theory]
    [InlineData(true, true, false,
        "card Allowed folded | row Succeeded Allowed | card Denied folded | row Failed Denied | text",
        "card Allowed folded | row Succeeded Allowed | card Denied | row Succeeded | text")]
    [InlineData(true, false, true,
        "card Denied folded | row Failed Denied | card Allowed folded | row Succeeded Allowed | text",
        "card Denied | row Succeeded | card Allowed folded | row Succeeded Allowed | text")]
    [InlineData(false, true, false,
        "card Allowed folded | row Succeeded Allowed | card Denied | text",
        "card Allowed folded | row Succeeded Allowed | card Denied | row Succeeded | text")]
    [InlineData(false, false, true,
        "card Denied | card Allowed folded | row Succeeded Allowed | text",
        "card Denied | row Succeeded | card Allowed folded | row Succeeded Allowed | text")]
    public async Task Two_approvals_under_one_call_id_each_stay_with_their_own_call(bool startFirst, bool first, bool second,
        string live, string reopened)
    {
        var store = new MemorySessionStore();
        var round = HeldRound("ap-1", first, startFirst).Concat(HeldRound("ap-2", second, startFirst))
            .Concat(new[] { Gateway.Text("Done."), Gateway.Finish("stop"), FakeServer.Done }).ToArray();
        var gateway = new Gateway().Then(round);
        gateway.Server.Json("POST", "/v1/agents/docs-assistant/approvals/ap-2", new { ok = true });
        var chat = Chat(gateway, store);
        await chat.InitializeAsync();
        var sending = chat.SendAsync("Search twice.");

        foreach (var allow in new[] { first, second })
        {
            var card = await Waiting(chat);
            (allow ? card.AllowCommand : card.DenyCommand).Execute(null);
        }
        await sending;

        Assert.Equal(live, Shown(chat.Turns.Single()));

        var again = Chat(new Gateway(), store);
        await again.InitializeAsync();
        await again.OpenSessionAsync(chat.CurrentSessionId!);
        Assert.Equal(reopened, Shown(again.Turns.Single()));
    }

    // A declined call may have no row at all. A later call with its id that needs no card must not take the old card.
    [Theory]
    [InlineData(false, "card Denied | card Allowed for this chat folded | row Succeeded Allowed for this chat | row Succeeded | text")]
    [InlineData(true, "card Denied | row Succeeded | card Allowed for this chat folded | row Succeeded Allowed for this chat | row Succeeded | text")]
    public async Task A_row_without_a_card_of_its_own_never_takes_a_declined_one(bool declinedInRound, string reopened)
    {
        var store = new MemorySessionStore();
        var declined = declinedInRound ? new[] { Held("ap-1", rule: false), Round(false) } : new[] { Held("ap-1", rule: false) };
        var gateway = new Gateway().Then(declined
            .Concat(new[] { Held("ap-2", rule: false), Started(), Ended(true), Round(true) })
            .Concat(new[] { Held("ap-3", rule: false), Started(), Ended(true), Round(true) })
            .Concat(new[] { Gateway.Text("Done."), Gateway.Finish("stop"), FakeServer.Done }).ToArray());
        gateway.Server.Json("POST", "/v1/agents/docs-assistant/approvals/ap-2", new { ok = true })
            .Json("POST", "/v1/agents/docs-assistant/approvals/ap-3", new { ok = true });
        var chat = Chat(gateway, store);
        await chat.InitializeAsync();
        var sending = chat.SendAsync("Search three times.");

        (await Waiting(chat)).DenyCommand.Execute(null);
        (await Waiting(chat)).AllowForSessionCommand.Execute(null);
        await sending;

        Assert.Equal("card Denied | card Allowed for this chat folded | row Succeeded Allowed for this chat | row Succeeded | text",
            Shown(chat.Turns.Single()));

        var again = Chat(new Gateway(), store);
        await again.InitializeAsync();
        await again.OpenSessionAsync(chat.CurrentSessionId!);
        Assert.Equal(reopened, Shown(again.Turns.Single()));
    }
}
