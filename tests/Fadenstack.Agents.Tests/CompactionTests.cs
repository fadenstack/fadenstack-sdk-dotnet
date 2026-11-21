using System.Net;
using System.Text.Json;
using Fadenstack.Agents.Sessions;
using Fadenstack.Client.Tests;
using Fadenstack.Http;
using Fadenstack.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>
/// Compaction part A (sdk 0.3.1-rc.4; planning's design of 21 Nov from Copilot, CrewAI, Open WebUI, Claude Code, Cline and Roo): the
/// history budget from the model's window, a tool result cut to a quarter of it with a footer that names its tool, the oldest whole
/// turns dropped in a batch with a marker line, found by replaying the history so every build lands on the same cut, and one retry at
/// 75% when the model refuses a request as too long. The owner's case: two 50,000-character PDF reads, then "what did page 3 say?".
/// </summary>
public class CompactionTests
{
    private static TranscriptEntry Entry(string type, string turnId, object data, string? status = null) => new()
    {
        Id = Guid.NewGuid().ToString("N"), Type = type, TurnId = turnId, Status = status,
        Data = JsonSerializer.SerializeToElement(data, FadenstackJson.Options),
    };

    /// <summary>A finished turn: the question, a call of read_file whose result is <paramref name="result"/>, and the answer.</summary>
    private static IEnumerable<TranscriptEntry> Turn(string turnId, string question, string? result = null, string answer = "Done.")
    {
        yield return Entry(EntryTypes.UserMessage, turnId, new { text = question });
        if (result is not null)
        {
            yield return Entry(EntryTypes.AssistantMessage, turnId, new
            {
                text = "", tool_calls = new[] { new { id = "call-" + turnId, name = "nc_read_file", arguments = """{"path":"a.pdf"}""" } }, origin = "model",
            });
            yield return Entry(EntryTypes.ToolComplete, turnId, new { call_id = "call-" + turnId, result });
        }
        yield return Entry(EntryTypes.AssistantMessage, turnId, new { text = answer, tool_calls = Array.Empty<object>(), origin = "model" });
        yield return Entry(EntryTypes.TurnEnd, turnId, new { }, TurnStatus.Ok);
    }

    private static string Pdf(int characters) => string.Concat(Enumerable.Repeat("[Page 1] Wiring of terminal block X1, lines L1 to L3. ", characters / 54 + 1)).Substring(0, characters);

    private static readonly ContextBudget Qwen32k = new() { Window = 32_768, ToolTokens = 1_500 };

    // ---- the budget ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_budget_follows_the_window_and_can_only_be_smaller_than_before()
    {
        var builder = new ContextBuilder();

        // P = (32768 - 4096) * 0.9 = 25804; H = min(24000, 25804 - 1500) - 300 = 23700.
        Assert.Equal(23_700, builder.HistoryTokens(Qwen32k with { InstructionsTokens = 300 }, 32_768));
        // A small window: H follows it. Ollama at num_ctx 4096 with the default reserve leaves almost nothing: the floor.
        Assert.Equal(512, builder.HistoryTokens(new ContextBudget { Window = 4_096 }, 4_096));
        Assert.Equal(3_686, builder.HistoryTokens(new ContextBudget { Window = 8_192, ReplyReserve = 4_096 }, 8_192)); // (8192 - 4096) * 0.9
        // A large window never raises today's budget.
        Assert.Equal(24_000, builder.HistoryTokens(new ContextBudget { Window = 1_000_000 }, 1_000_000));
        // After a refusal: 75%.
        Assert.Equal(17_775, builder.HistoryTokens(Qwen32k with { InstructionsTokens = 300, Factor = 0.75 }, 32_768));
    }

    [Fact]
    public void Tokens_are_counted_on_the_safe_side_for_every_script()
    {
        Assert.Equal(25, ContextBuilder.Tokens(new string('a', 100)));
        Assert.Equal(100, ContextBuilder.Tokens(new string('字', 100))); // about a token each: never four to a token
        Assert.Equal(0, ContextBuilder.Tokens(""));
    }

    [Fact]
    public void Without_a_known_window_the_history_is_as_today()
    {
        var entries = Turn("t1", "Read the plan.", Pdf(50_000)).Concat(Turn("t2", "And page 3?")).ToList();
        var builder = new ContextBuilder();

        var built = builder.Build(entries, new ContextBudget { InstructionsTokens = 100 });

        Assert.Equal((0, 0, (long?)null), (built.TurnsDropped, built.ResultsCut, built.HistoryTokens));
        Assert.Equal(Texts(builder.Build(entries, 100)), Texts(built.Messages));
    }

    // ---- the cut on first delivery ------------------------------------------------------------------------------------------------

    [Fact]
    public void A_large_result_is_cut_to_a_quarter_of_the_budget_with_a_footer_that_names_its_tool()
    {
        var builder = new ContextBuilder();
        var entries = Turn("t1", "Read the plan.", Pdf(50_000)).ToList();

        var built = builder.Build(entries, Qwen32k);

        Assert.Equal(1, built.ResultsCut);
        var result = Assert.Single(built.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        var text = (string)result.Result!;
        var quarter = built.HistoryTokens!.Value / 4;
        Assert.True(ContextBuilder.Tokens(text) <= quarter + 80, "the cut keeps about a quarter of the budget");
        Assert.EndsWith("[Cut at " + (quarter * 4).ToString("N0", System.Globalization.CultureInfo.InvariantCulture)
            + " of 50,000 characters. For the part you need, call nc_read_file again with a narrower range, or search in the source; do not answer details of the rest from memory.]", text);
        Assert.StartsWith("[Page 1] Wiring", text);
    }

    [Fact]
    public void Three_large_reads_in_one_turn_fit_the_window_together()
    {
        var builder = new ContextBuilder();
        var entries = new List<TranscriptEntry> { Entry(EntryTypes.UserMessage, "t1", new { text = "Compare the three plans." }) };
        for (var i = 1; i <= 3; i++)
        {
            entries.Add(Entry(EntryTypes.AssistantMessage, "t1", new
            {
                text = "", tool_calls = new[] { new { id = $"c{i}", name = "nc_read_file", arguments = $$"""{"path":"{{i}}.pdf"}""" } }, origin = "model",
            }));
            entries.Add(Entry(EntryTypes.ToolComplete, "t1", new { call_id = $"c{i}", result = Pdf(48_000) }));
        }

        var built = builder.Build(entries, Qwen32k);

        Assert.Equal(3, built.ResultsCut);
        var tokens = built.Messages.Sum(m => m.Contents.Sum(c => c is FunctionResultContent r ? ContextBuilder.Tokens((string)r.Result!) : c is TextContent t ? ContextBuilder.Tokens(t.Text) : 20));
        Assert.True(tokens + 1_500 <= 32_768 - 4_096, $"the request ({tokens} tokens of history) stays under the window less the answer's reserve");
    }

    // ---- the batch drop -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void Past_the_budget_the_oldest_turns_go_in_one_batch_and_a_marker_says_so()
    {
        var builder = new ContextBuilder();
        var entries = Enumerable.Range(1, 12).SelectMany(i => Turn($"t{i}", $"Question {i}.", Pdf(20_000))).ToList();

        var built = builder.Build(entries, Qwen32k);

        Assert.True(built.TurnsDropped > 0);
        var first = built.Messages[0];
        Assert.Equal(ChatRole.System, first.Role);
        Assert.Equal($"[The first {built.TurnsDropped} turns of this conversation are not included here. If the question needs them, read the source again "
            + "or tell the person that you no longer have that part. Do not guess.]", first.Text);
        Assert.Contains(built.Messages, m => m.Text == "Question 12."); // the newest turn always stays
        Assert.DoesNotContain(built.Messages, m => m.Text == "Question 1.");
    }

    [Fact]
    public void The_cut_stays_where_it_is_until_the_history_passes_the_budget_again()
    {
        // The replay rule: a batch drop goes to 60%, so the next turns fit again under the same cut and the prompt's start stays the same.
        var builder = new ContextBuilder();
        var entries = Enumerable.Range(1, 12).SelectMany(i => Turn($"t{i}", $"Question {i}.", Pdf(20_000))).ToList();
        var before = builder.Build(entries, Qwen32k);

        var after = builder.Build(entries.Concat(Turn("t13", "A short one?")).ToList(), Qwen32k);

        Assert.Equal(before.TurnsDropped, after.TurnsDropped);
        Assert.Equal(Texts(before.Messages), Texts(after.Messages).Take(before.Messages.Count));
    }

    [Theory]
    [InlineData(new long[] { 10, 10, 10 }, 100, 0)]
    [InlineData(new long[] { 40, 40, 40 }, 100, 2)] // 120 > 100: drop to <= 60, which takes two
    [InlineData(new long[] { 40, 40, 40, 10 }, 100, 2)] // 50 after the cut: fits
    [InlineData(new long[] { 40, 40, 40, 30 }, 100, 2)] // 70: still fits, the cut stays
    [InlineData(new long[] { 40, 40, 40, 30, 40 }, 100, 4)] // 110: the cut moves again
    [InlineData(new long[] { 500 }, 100, 0)] // the newest turn always stays
    [InlineData(new long[] { 10, 500 }, 100, 1)]
    public void The_cut_is_replayed_from_the_first_turn(long[] sizes, long budget, int dropped) =>
        Assert.Equal(dropped, ContextBuilder.DroppedTurns(sizes, budget));

    [Fact]
    public void One_dropped_turn_is_named_in_the_singular() =>
        Assert.StartsWith("[The first turn of this conversation is not included here.", ContextBuilder.DroppedMarker(1));

    // ---- in the session: the window from the profile, the retry ---------------------------------------------------------------------

    private const string ReadContract = """[{"name":"nc_read_file","risk":"read"}]""";

    public sealed class Files
    {
        [AgentTool(ToolClass.Read)]
        public string NcReadFile(string path) => Pdf(50_000);
    }

    private static List<JsonElement> Messages(Recorded request) => request.Json.GetProperty("messages").EnumerateArray().ToList();

    private static HttpResponseMessage Overflow(Recorded _) => FakeServer.Respond(HttpStatusCode.BadRequest, new
    {
        error = new { message = "This model's maximum context length is 32768 tokens.", type = "invalid_request_error", code = "context_length_exceeded", param = (string?)null },
    });

    [Fact]
    public async Task With_the_window_in_the_profile_a_long_read_goes_to_the_model_cut_and_the_app_is_told()
    {
        var gateway = new Gateway(contract: ReadContract) { ContextLength = 32_768 }
            .Calls(("call-1", "nc_read_file", """{"path":"plan.pdf"}""")).Says("Page 1 shows the wiring.");
        using var agent = gateway.Builder().AddTools(new Files()).Build();
        var session = await agent.StartSessionAsync();
        var events = new List<AgentEvent>();

        await foreach (var e in session.StreamAsync("Read the plan."))
        {
            events.Add(e);
        }

        Assert.Equal(32_768, agent.Profile.ContextLength);
        var sent = Messages(gateway.ChatRequests[1]).Single(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString()!;
        Assert.True(sent.Length < 30_000);
        Assert.Contains("call nc_read_file again with a narrower range", sent);
        var trimmed = Assert.Single(events.OfType<ContextTrimmed>());
        Assert.Equal((0, 1, false), (trimmed.TurnsDropped, trimmed.ResultsCut, trimmed.Retried));
        // The transcript keeps the whole result: only the request is cut.
        Assert.Contains(session.Transcript, e => e.Type == EntryTypes.ToolComplete && e.Data.GetProperty("result").GetString()!.Length == 50_000);
    }

    [Fact]
    public async Task A_request_the_model_refuses_as_too_long_is_built_again_at_75_percent_once()
    {
        var gateway = new Gateway(contract: ReadContract) { ContextLength = 32_768 }.Then(Overflow).Says("Fine.");
        using var agent = gateway.Builder().Build();
        var session = await agent.StartSessionAsync();
        var events = new List<AgentEvent>();

        await foreach (var e in session.StreamAsync("Hello."))
        {
            events.Add(e);
        }

        Assert.Equal(2, gateway.ChatRequests.Count);
        Assert.Contains(events, e => e is TurnCompleted);
        Assert.True(Assert.Single(events.OfType<ContextTrimmed>()).Retried);
    }

    [Fact]
    public async Task The_gateways_refusal_inside_a_stream_is_retried_the_same_way()
    {
        // Core 0.7.2 rc2: a streamed request gets a 200 stream whose model event is the error, then [DONE]; Faden events may come first.
        const string inStream = "data: " + """{"error":{"type":"invalid_request_error","code":"context_length_exceeded","message":"The conversation is longer than the model's context window. Try again with less of it, or start a new chat.","param":null}}""" + "\n\n";
        var gateway = new Gateway(contract: ReadContract) { ContextLength = 32_768 }
            .Then(Gateway.Custom("faden.pii", new { entities = new { } }), inStream, FakeServer.Done).Says("Fine.");
        using var agent = gateway.Builder().Build();
        var session = await agent.StartSessionAsync();

        var result = await session.SendAsync("Hello.");

        Assert.Equal("Fine.", result.Text);
        Assert.Equal(2, gateway.ChatRequests.Count);
    }

    [Fact]
    public async Task A_second_refusal_ends_the_turn_as_today()
    {
        var gateway = new Gateway(contract: ReadContract) { ContextLength = 32_768 }.Then(Overflow).Then(Overflow);
        using var agent = gateway.Builder().Build();
        var session = await agent.StartSessionAsync();

        await Assert.ThrowsAnyAsync<FadenstackApiException>(() => session.SendAsync("Hello."));

        Assert.Equal(2, gateway.ChatRequests.Count);
    }

    [Fact]
    public async Task Without_a_window_a_refusal_is_not_retried_either_way_it_keeps_todays_behaviour_but_the_retry()
    {
        // The retry keys on the code alone: it also helps a server that names no window.
        var gateway = new Gateway(contract: ReadContract).Then(Overflow).Says("Fine.");
        using var agent = gateway.Builder().Build();
        var session = await agent.StartSessionAsync();

        var result = await session.SendAsync("Hello.");

        Assert.Equal("Fine.", result.Text);
        Assert.Equal(2, gateway.ChatRequests.Count);
    }

    private static List<string> Texts(IEnumerable<ChatMessage> messages) => messages.Select(m => m.Role + ":" + string.Join("|", m.Contents.Select(c => c switch
    {
        TextContent t => t.Text,
        FunctionResultContent r => (string?)r.Result ?? "",
        FunctionCallContent f => f.Name,
        _ => c.GetType().Name,
    }))).ToList();
}
