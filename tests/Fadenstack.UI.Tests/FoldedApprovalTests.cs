using System.ComponentModel;
using System.Globalization;
using Fadenstack.Agents;
using Fadenstack.Agents.Sessions;
using Fadenstack.Agents.Tests;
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
}
