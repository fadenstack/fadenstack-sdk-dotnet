using System.ComponentModel;
using System.Text.Json;
using Fadenstack.Agents.Sessions;
using Fadenstack.Governance;
using Fadenstack.Client.Tests;
using Fadenstack.Tools;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// Steering (sdk 0.3.7, after VS Code Copilot's "Steer with message"): the person's new message during a turn ends it after its
/// current step, and the message follows as the next turn with the step's calls and results in the history.
/// </summary>
public class SteeringTests
{
    /// <summary>A read tool that lets a test act while it runs, as the person typing during the call.</summary>
    public sealed class SheetTools
    {
        public Action? WhileRunning { get; set; }

        public List<int> Ran { get; } = new();

        [AgentTool(ToolClass.Read), Description("Reads a sheet of the workbook.")]
        public string ReadSheet([Description("Sheet number")] int sheet)
        {
            Ran.Add(sheet);
            WhileRunning?.Invoke();
            return $"Sheet {sheet} has 12 rows.";
        }
    }

    /// <summary>The server's contract for the test tool: a read tool, which runs without asking.</summary>
    private const string SheetContract = """[{"name":"read_sheet","risk":"read"}]""";

    private static List<JsonElement> Messages(Recorded request) => request.Json.GetProperty("messages").EnumerateArray().ToList();

    private static JsonElement LastEnd(ChatSession session) => session.Transcript.Last(e => e.Type == EntryTypes.TurnEnd).Data;

    [Fact]
    public async Task A_steer_ends_the_turn_after_its_calls_and_the_new_message_follows_with_them_in_the_history()
    {
        var tools = new SheetTools();
        var gateway = new Gateway(contract: SheetContract)
            .Calls(("call-1", "read_sheet", """{"sheet":1}"""))
            .Says("Sheet 3 then.");
        using var agent = gateway.Builder().AddTools(tools).Build();
        var session = await agent.StartSessionAsync();
        tools.WhileRunning = () => Assert.True(session.RequestYield());

        var first = await session.SendAsync("Sum up every sheet.");

        Assert.True(first.Yielded);
        Assert.Equal(ChatOutcome.Completed, first.Outcome);
        Assert.Equal(new[] { 1 }, tools.Ran); // the call the model made ran to its end
        Assert.Single(gateway.ChatRequests); // and the model was not asked again
        Assert.Equal("yield", LastEnd(session).GetProperty("ended_by").GetString());
        Assert.Equal(TurnStatus.Ok, LastEnd(session).GetProperty("status").GetString());

        var second = await session.SendAsync("Only sheet 3, please.");

        Assert.False(second.Yielded);
        Assert.Equal("Sheet 3 then.", second.Text);
        var sent = Messages(gateway.ChatRequests[1]);
        Assert.Equal(new[] { "user", "assistant", "tool", "user" }, sent.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("call-1", sent[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("Only sheet 3, please.", sent[3].GetProperty("content").GetString());
        Assert.False(LastEnd(session).TryGetProperty("ended_by", out _));
    }

    [Fact]
    public async Task A_steer_while_the_answer_is_final_lets_the_turn_end_as_it_would()
    {
        var gateway = new Gateway(contract: SheetContract).Says("All sheets have 12 rows.");
        using var agent = gateway.Builder().AddTools(new SheetTools()).Build();
        var session = await agent.StartSessionAsync();
        AgentResult? result = null;

        await foreach (var e in session.StreamAsync("Sum up every sheet."))
        {
            if (e is TurnStarted)
            {
                Assert.True(session.RequestYield());
            }
            if (e is TurnCompleted completed)
            {
                result = completed.Result;
            }
        }

        Assert.False(result!.Yielded);
        Assert.Equal("All sheets have 12 rows.", result.Text);
        Assert.False(LastEnd(session).TryGetProperty("ended_by", out _));
    }

    [Fact]
    public async Task Without_a_running_turn_a_steer_is_refused_and_the_next_turn_runs_to_its_end()
    {
        var tools = new SheetTools();
        var gateway = new Gateway(contract: SheetContract)
            .Calls(("call-1", "read_sheet", """{"sheet":1}"""))
            .Calls(("call-2", "read_sheet", """{"sheet":2}"""))
            .Says("Both sheets have 12 rows.");
        using var agent = gateway.Builder().AddTools(tools).Build();
        var session = await agent.StartSessionAsync();
        tools.WhileRunning = () => session.RequestYield();
        Assert.True((await session.SendAsync("Read sheet 1.")).Yielded);
        tools.WhileRunning = null;

        Assert.False(session.RequestYield()); // nothing runs: the app sends the message now
        Assert.False(session.YieldRequested);
        var next = await session.SendAsync("Now sheet 2.");

        Assert.False(next.Yielded); // the earlier steer does not cut this turn short
        Assert.Equal("Both sheets have 12 rows.", next.Text);
        Assert.Equal(new[] { 1, 2 }, tools.Ran);
    }

    [Fact]
    public async Task A_steer_at_the_round_limit_skips_the_closing_account()
    {
        var tools = new SheetTools();
        var gateway = new Gateway(contract: SheetContract).Calls(("call-1", "read_sheet", """{"sheet":1}""")).Says("I read sheet 1.");
        using var agent = gateway.Builder().AddTools(tools).UseMaxRounds(1).Build();
        var session = await agent.StartSessionAsync();
        tools.WhileRunning = () => session.RequestYield();

        var result = await session.SendAsync("Sum up every sheet.");

        Assert.Equal(new[] { 1 }, tools.Ran);
        Assert.True(result.Yielded);
        Assert.Single(gateway.ChatRequests); // no closing request
        Assert.Empty(result.Notices); // and no round_limit notice: the person's message goes next
    }

    [Fact]
    public async Task A_stop_during_the_step_wins_over_a_steer_and_the_turn_ends_as_stopped()
    {
        var tools = new SheetTools();
        var gateway = new Gateway(contract: SheetContract).Calls(("call-1", "read_sheet", """{"sheet":1}""")).Says("Never asked.");
        using var agent = gateway.Builder().AddTools(tools).Build();
        var session = await agent.StartSessionAsync();
        using var stop = new CancellationTokenSource();
        tools.WhileRunning = () =>
        {
            Assert.True(session.RequestYield());
            stop.Cancel(); // "Stop" after the steer, while the step still runs
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.SendAsync("Sum up every sheet.", stop.Token));

        Assert.Equal(TurnStatus.Cancelled, LastEnd(session).GetProperty("status").GetString());
        Assert.False(LastEnd(session).TryGetProperty("ended_by", out _));
        Assert.Single(gateway.ChatRequests);
        Assert.False(session.YieldRequested);
    }

    [Fact]
    public async Task A_stop_during_the_step_asks_the_model_nothing_more()
    {
        var tools = new SheetTools();
        var gateway = new Gateway(contract: SheetContract).Calls(("call-1", "read_sheet", """{"sheet":1}""")).Says("Never asked.");
        using var agent = gateway.Builder().AddTools(tools).Build();
        var session = await agent.StartSessionAsync();
        using var stop = new CancellationTokenSource();
        tools.WhileRunning = () => stop.Cancel(); // "Stop" while the step runs; the tool itself does not watch the token

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.SendAsync("Sum up every sheet.", stop.Token));

        Assert.Equal(TurnStatus.Cancelled, LastEnd(session).GetProperty("status").GetString());
        Assert.Equal(new[] { 1 }, tools.Ran);
        Assert.Single(gateway.ChatRequests);
    }
}
