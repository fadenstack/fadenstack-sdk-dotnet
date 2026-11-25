using System.ComponentModel;
using Fadenstack.Agents.Delegation;
using Fadenstack.Client.Tests;
using Fadenstack.Tools;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// An honest end (sdk 0.3.1, doc 55 S-A and S-B): a turn the round limit stops asks the model once more, without tools, for a short account;
/// a call that fails again with the same arguments says so in its result. The delegation host's tally is in <see cref="DelegationTests"/>.
/// </summary>
public class HonestEndTests
{
    /// <summary>A tool that always fails, as Word's insert did with a phrase that was not in the document.</summary>
    public sealed class FailingTools
    {
        public int Ran { get; private set; }

        [AgentTool(ToolClass.Read), Description("Inserts text after a phrase.")]
        public string Boom(string after)
        {
            Ran++;
            throw new InvalidOperationException("The text after 'after:' is not in the document.");
        }
    }

    [Fact]
    public async Task At_the_round_limit_the_model_is_asked_once_more_without_tools_for_an_account()
    {
        var gateway = new Gateway()
            .Calls(("call-1", "read_page", """{"page":1}"""))
            .Calls(("call-2", "read_page", """{"page":2}"""))
            .Says("I read pages 1 and 2; page 3 is left.");
        using var agent = gateway.Builder().AddTools(new PageTools()).UseMaxRounds(2).Build();
        var session = await agent.StartSessionAsync();

        var result = await session.SendAsync("Read every page.");

        Assert.Equal("I read pages 1 and 2; page 3 is left.", result.Text);
        Assert.Equal("round_limit", Assert.Single(result.Notices).Outcome);
        Assert.Equal(3, gateway.ChatRequests.Count);
        var closing = gateway.ChatRequests[2];
        Assert.False(closing.Json.TryGetProperty("tools", out var tools) && tools.GetArrayLength() > 0); // no tools offered
        Assert.Equal("off", closing.Header("X-Faden-Tool-Mode")); // nor by the gateway
        var last = closing.Json.GetProperty("messages").EnumerateArray().Last();
        Assert.Equal("user", last.GetProperty("role").GetString());
        Assert.Equal(ChatSession.RoundLimitNote(2), last.GetProperty("content").GetString());
        Assert.Contains("limit of 2 rounds", ChatSession.RoundLimitNote(2));
        // The note is for that one request: the transcript keeps the account, not the note.
        Assert.DoesNotContain(session.Transcript, e => e.Data.GetRawText().Contains("[Note from the app"));
        Assert.Contains(session.Transcript, e => e.Data.GetRawText().Contains("page 3 is left"));
    }

    [Fact]
    public async Task An_empty_account_adds_no_notice_of_its_own()
    {
        var gateway = new Gateway()
            .Calls(("call-1", "read_page", """{"page":1}"""))
            .Then(Gateway.Finish("stop"), FakeServer.Done);
        using var agent = gateway.Builder().AddTools(new PageTools()).UseMaxRounds(1).Build();

        var result = await (await agent.StartSessionAsync()).SendAsync("Read every page.");

        Assert.Equal("round_limit", Assert.Single(result.Notices).Outcome);
        Assert.Equal(2, gateway.ChatRequests.Count);
    }

    [Fact]
    public async Task A_call_in_the_closing_answer_is_never_run()
    {
        var tools = new PageTools();
        var gateway = new Gateway()
            .Calls(("call-1", "read_page", """{"page":1}"""))
            .Then(Gateway.Text("One more page."), Gateway.ToolCalls(("call-2", "read_page", """{"page":2}""")), Gateway.Finish("tool_calls"), FakeServer.Done);
        using var agent = gateway.Builder().AddTools(tools).UseMaxRounds(1).Build();

        var result = await (await agent.StartSessionAsync()).SendAsync("Read every page.");

        Assert.Equal(new[] { "read_page 1" }, tools.Ran);
        Assert.Equal("One more page.", result.Text);
        Assert.Equal(2, gateway.ChatRequests.Count);
    }

    [Fact]
    public async Task A_call_that_fails_again_with_the_same_arguments_says_to_change_them()
    {
        var failing = new FailingTools();
        var gateway = new Gateway()
            .Calls(("call-1", "boom", """{"after":"Dear team"}"""))
            .Calls(("call-2", "boom", """{"after":"Dear team"}"""))
            .Calls(("call-3", "boom", """{"after":"Hello"}"""))
            .Calls(("call-4", "boom", """{"after":"Dear team"}"""))
            .Says("I could not insert the text.");
        using var agent = gateway.Builder().AddTools(failing).Build();
        var session = await agent.StartSessionAsync();
        var results = new List<ToolCallCompleted>();

        await foreach (var e in session.StreamAsync("Insert a greeting."))
        {
            if (e is ToolCallCompleted completed)
            {
                results.Add(completed);
            }
        }

        Assert.Equal(4, failing.Ran);
        Assert.All(results, r => Assert.Equal("error", r.Outcome));
        Assert.DoesNotContain("[Note from the app", results[0].Result);
        Assert.EndsWith(ChatSession.RepeatedFailureNote(2), results[1].Result);
        Assert.DoesNotContain("[Note from the app", results[2].Result); // other arguments: a call of its own
        Assert.EndsWith(ChatSession.RepeatedFailureNote(3), results[3].Result);
        Assert.StartsWith("Error: The text after 'after:' is not in the document.", results[1].Result);
        // The model reads it in the tool result of the next request.
        Assert.Contains("failed 2 times with the same arguments", gateway.ChatRequests[2].Body);
    }

    [Fact]
    public async Task The_same_call_twice_in_one_round_counts_once()
    {
        var gateway = new Gateway()
            .Calls(("call-1", "boom", """{"after":"Dear team"}"""), ("call-2", "boom", """{"after":"Dear team"}"""))
            .Calls(("call-3", "boom", """{"after":"Dear team"}"""))
            .Says("No.");
        using var agent = gateway.Builder().AddTools(new FailingTools()).Build();
        var results = new List<ToolCallCompleted>();

        await foreach (var e in (await agent.StartSessionAsync()).StreamAsync("Insert a greeting."))
        {
            if (e is ToolCallCompleted completed)
            {
                results.Add(completed);
            }
        }

        Assert.DoesNotContain("[Note from the app", results[1].Result); // the model had not seen the first failure
        Assert.EndsWith(ChatSession.RepeatedFailureNote(2), results[2].Result);
    }

    [Fact]
    public async Task The_count_starts_again_with_each_turn()
    {
        var gateway = new Gateway()
            .Calls(("call-1", "boom", """{"after":"Dear team"}""")).Says("No.")
            .Calls(("call-2", "boom", """{"after":"Dear team"}""")).Says("Still no.");
        using var agent = gateway.Builder().AddTools(new FailingTools()).Build();
        var session = await agent.StartSessionAsync();

        await session.SendAsync("Insert a greeting.");
        await session.SendAsync("Try again.");

        Assert.DoesNotContain("failed 2 times", gateway.ChatRequests[3].Body);
    }

    [Theory]
    [InlineData("Error: String parameter too long.", "String parameter too long")]
    [InlineData("Error: The text is not in the document.\n[Note from the app: ...]", "The text is not in the document")]
    [InlineData("Tool 'x' does not exist here.", "Tool 'x' does not exist here")]
    [InlineData("", "no message")]
    [InlineData(null, "no message")]
    public void A_failure_is_named_by_its_first_line(string? result, string reason) =>
        Assert.Equal(reason, ActionTally.Reason(result));

    [Fact]
    public void A_long_reason_is_cut_and_the_tally_names_the_most_frequent_first()
    {
        var tally = new ActionTally();
        tally.Add(Done("ok"));
        for (var i = 0; i < 10; i++)
        {
            tally.Add(Done("error", "Error: String parameter too long."));
        }
        tally.Add(Done("error", "Error: not in the document"));
        tally.Add(Done("error", "Error: not in the document"));
        tally.Add(Done("denied", "The person declined this call."));

        Assert.Equal("14 actions, 12 failed (String parameter too long " + Times + "10, not in the document " + Times + "2), 1 declined", tally.Summary());
        Assert.Equal(63, ActionTally.Reason("Error: " + new string('x', 100)).Length);
        Assert.Equal(".", new ActionTally().Sentence());
    }

    private const char Times = (char)0xD7; // the times sign

    private static ToolCallCompleted Done(string outcome, string? result = null) => new("c", "t", "host", outcome, result, TimeSpan.Zero);
}
