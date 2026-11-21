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
        Assert.Contains("For the rest, call read_result with id \"call-1\" and offset", sent); // part B: the window is known, so read_result is offered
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

    // ---- part B: older results as a preview with their id, and read_result ----------------------------------------------------------

    private static readonly ContextBudget ReadBack32k = Qwen32k with { ReadBack = true };

    private static string ResultOf(IEnumerable<ChatMessage> messages, string callId) =>
        (string)messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == callId).Result!;

    [Fact]
    public void An_older_large_result_goes_as_a_preview_with_its_id_and_the_three_newest_stay_whole()
    {
        var builder = new ContextBuilder();
        var entries = Enumerable.Range(1, 5).SelectMany(i => Turn($"t{i}", $"Read part {i}.", Pdf(9_000))).ToList();

        var built = builder.Build(entries, ReadBack32k);

        Assert.Equal(2, built.ResultsStubbed);
        var first = ResultOf(built.Messages, "call-t1");
        Assert.StartsWith("[Earlier result, not repeated here: nc_read_file, 9,000 characters. It begins: \"[Page 1] Wiring", first);
        Assert.EndsWith("To quote or check anything in it, call read_result with id \"call-t1\" and an offset and length, or with find; "
            + "read only the part you need. Do not answer details of it from memory.]", first);
        Assert.True(first.Length < 1_200);
        Assert.Equal(9_000, ResultOf(built.Messages, "call-t3").Length); // the three newest stay whole
        Assert.Equal(9_000, ResultOf(built.Messages, "call-t5").Length);
    }

    [Fact]
    public void A_result_of_the_turn_in_progress_is_never_a_preview()
    {
        var builder = new ContextBuilder();
        var entries = new List<TranscriptEntry> { Entry(EntryTypes.UserMessage, "t1", new { text = "Read all." }) };
        for (var i = 1; i <= 5; i++)
        {
            entries.Add(Entry(EntryTypes.AssistantMessage, "t1", new { text = "", tool_calls = new[] { new { id = $"c{i}", name = "nc_read_file", arguments = "{}" } }, origin = "model" }));
            entries.Add(Entry(EntryTypes.ToolComplete, "t1", new { call_id = $"c{i}", result = Pdf(9_000) }));
        }

        Assert.Equal(0, builder.Build(entries, ReadBack32k).ResultsStubbed);
    }

    [Fact]
    public void With_read_back_the_cut_footer_and_the_marker_point_to_read_result()
    {
        Assert.EndsWith("[Cut at 8 of 100 characters. For the rest, call read_result with id \"c1\" and offset 8, or use find.]",
            ContextBuilder.CutResultReadBack(new string('a', 100), 2, "c1"));
        Assert.Equal("[The first 4 turns of this conversation are not included here. They are kept: search them with read_result (find) if the "
            + "question needs them. Do not answer from memory.]", ContextBuilder.DroppedMarkerReadBack(4));
    }

    [Fact]
    public void Read_result_reads_a_part_or_finds_passages_and_only_in_this_conversation()
    {
        var pdf = string.Concat(Enumerable.Range(1, 40).Select(p => $"[Page {p}] Text of page {p}. " + new string('x', 500) + " "));
        var entries = Turn("t1", "Read the plan.", pdf).Concat(Turn("t2", "And the price list?", "Price list: X1 costs 40 EUR.")).ToList();

        var part = ReadResult.Run(entries, "call-t1", 100, 50, null);
        Assert.StartsWith("[read_result call-t1: characters 100 to 150 of " + pdf.Length.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + "]", part);
        Assert.Contains("[More from offset 150.]", part);

        var page3 = ReadResult.Run(entries, "call-t1", null, null, "[Page 3]");
        Assert.Contains("1 passage(s) for \"[Page 3]\"", page3);
        Assert.Contains("Text of page 3.", page3);

        var anywhere = ReadResult.Run(entries, null, null, null, "40 EUR");
        Assert.Contains("turn 2, the result with id \"call-t2\"", anywhere);

        Assert.Equal("No earlier result of this conversation has the id \"call-other\".", ReadResult.Run(entries, "call-other", null, null, null));
        Assert.True(ReadResult.Run(entries, "call-t1", 0, 1_000_000, null).Length <= ReadResult.MaxLength + 200); // one call returns at most its share
    }

    [Fact]
    public void Read_result_never_reaches_what_the_history_never_carried()
    {
        // A host command's result (the person's own tool run) and a refused turn's results are never sent to the model: read_result
        // follows the same rule (ASVS 5.0 V8).
        var entries = new List<TranscriptEntry>
        {
            Entry(EntryTypes.UserCommand, "cmd", new { name = "nc_read_file" }),
            Entry(EntryTypes.ToolComplete, "cmd", new { call_id = "c-cmd", result = "a private file the model never saw" }),
            Entry(EntryTypes.TurnEnd, "cmd", new { }, TurnStatus.Ok),
            Entry(EntryTypes.UserMessage, "t2", new { text = "Read it." }),
            Entry(EntryTypes.ToolComplete, "t2", new { call_id = "c-refused", result = "refused content" }),
            Entry(EntryTypes.TurnEnd, "t2", new { }, TurnStatus.ResponseBlocked),
        };

        Assert.StartsWith("No earlier result", ReadResult.Run(entries, "c-cmd", null, null, null));
        Assert.StartsWith("No earlier result", ReadResult.Run(entries, "c-refused", null, null, null));
        Assert.Contains("is nowhere in this conversation", ReadResult.Run(entries, null, null, null, "private file"));
    }

    [Fact]
    public async Task The_owners_case_two_long_reads_then_a_question_about_the_first_finds_the_page_again()
    {
        // Two 50,000-character reads, then "what did page 3 of the first say?": the first read is a preview with its id, read_result
        // is offered, and its call finds the page in this conversation's transcript.
        var gateway = new Gateway(contract: ReadContract) { ContextLength = 32_768 }
            .Calls(("c1", "nc_read_file", """{"path":"a.pdf"}""")).Says("Read a.")
            .Calls(("c2", "nc_read_file", """{"path":"b.pdf"}""")).Says("Read b.")
            .Calls(("c3", "nc_read_file", """{"path":"c.pdf"}""")).Says("Read c.")
            .Calls(("c4", "nc_read_file", """{"path":"d.pdf"}""")).Says("Read d.")
            .Calls(("r1", "read_result", """{"id":"c1","find":"[Page 1]"}""")).Says("Page 1 shows the wiring of X1.");
        using var agent = gateway.Builder().AddTools(new Files()).Build();
        var session = await agent.StartSessionAsync();
        foreach (var file in new[] { "a", "b", "c", "d" })
        {
            await session.SendAsync($"Read {file}.pdf.");
        }

        var answer = await session.SendAsync("What did page 1 of the first say?");

        Assert.Equal("Page 1 shows the wiring of X1.", answer.Text);
        var asked = gateway.ChatRequests[^2];
        Assert.Contains("read_result", ToolNamesOf(asked));
        var sentFirst = Messages(asked).Where(m => m.GetProperty("role").GetString() == "tool")
            .Single(m => m.GetProperty("tool_call_id").GetString() == "c1").GetProperty("content").GetString()!;
        Assert.StartsWith("[Earlier result, not repeated here: nc_read_file, 50,000 characters.", sentFirst);
        var readBack = Messages(gateway.ChatRequests[^1]).Last(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString()!;
        Assert.Contains("passage(s) for \"[Page 1]\"", readBack);
    }

    /// <summary>An app's stage that keeps only its own tools (the Nextcloud app's scope policy did this): read_result goes.</summary>
    private sealed class OnlyAppTools(IChatClient inner) : DelegatingChatClient(inner)
    {
        private static ChatOptions? Narrow(ChatOptions? options)
        {
            if (options?.Tools is { } tools)
            {
                options.Tools = tools.Where(t => t.Name != "read_result").ToList();
            }
            return options;
        }

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            base.GetResponseAsync(messages, Narrow(options), cancellationToken);

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            base.GetStreamingResponseAsync(messages, Narrow(options), cancellationToken);
    }

    [Fact]
    public async Task When_an_apps_stage_drops_read_result_the_history_never_points_the_model_to_it()
    {
        // The Nextcloud kit, 21 Nov: the app's own stage narrowed the tools, and the footer and the preview still named read_result.
        var gateway = new Gateway(contract: ReadContract) { ContextLength = 32_768 };
        foreach (var file in new[] { "a", "b", "c", "d" })
        {
            gateway.Calls(($"c-{file}", "nc_read_file", $$"""{"path":"{{file}}.pdf"}""")).Says($"Read {file}.");
        }
        gateway.Says("I can read the first file again for that page.");
        using var agent = gateway.Builder().AddTools(new Files()).AddChatStage(StageOrder.Custom, inner => new OnlyAppTools(inner)).Build();
        var session = await agent.StartSessionAsync();
        foreach (var file in new[] { "a", "b", "c", "d" })
        {
            await session.SendAsync($"Read {file}.pdf.");
        }

        await session.SendAsync("What did page 1 of the first say?");

        var last = gateway.ChatRequests[^1];
        Assert.DoesNotContain("read_result", ToolNamesOf(last));
        Assert.DoesNotContain("read_result", last.Body);
        var first = Messages(last).Where(m => m.GetProperty("role").GetString() == "tool")
            .Single(m => m.GetProperty("tool_call_id").GetString() == "c-a").GetProperty("content").GetString()!;
        Assert.StartsWith("[Earlier result, not repeated here: nc_read_file, 50,000 characters.", first);
        Assert.EndsWith("To quote or check anything in it, call nc_read_file again and read only the part you need. Do not answer details of it from memory.]", first);
        var cut = Messages(last).Where(m => m.GetProperty("role").GetString() == "tool")
            .Single(m => m.GetProperty("tool_call_id").GetString() == "c-d").GetProperty("content").GetString()!;
        Assert.Contains("call nc_read_file again with a narrower range", cut);
    }

    [Fact]
    public async Task When_the_servers_governance_takes_read_result_out_the_session_stops_pointing_to_it()
    {
        // Core 0.7.2 rc2: an admin's rule can take read_result out of the request, and the gateway says so (faden.tool_denied).
        var gateway = new Gateway(contract: ReadContract) { ContextLength = 32_768 };
        gateway.Calls(("c-a", "nc_read_file", """{"path":"a.pdf"}""")).Says("Read a.");
        gateway.Then(Gateway.Custom("faden.tool_denied", new { toolCallName = "read_result", message = "read_result is not allowed here." }),
            Gateway.Text("Noted."), Gateway.Finish("stop"), FakeServer.Done); // the turn the server took it out in
        foreach (var file in new[] { "b", "c", "d" })
        {
            gateway.Calls(($"c-{file}", "nc_read_file", $$"""{"path":"{{file}}.pdf"}""")).Says($"Read {file}.");
        }
        gateway.Says("Fine.");
        using var agent = gateway.Builder().AddTools(new Files()).Build();
        var session = await agent.StartSessionAsync();
        await session.SendAsync("Read a.pdf.");
        await session.SendAsync("Anything else?");
        foreach (var file in new[] { "b", "c", "d" })
        {
            await session.SendAsync($"Read {file}.pdf.");
        }

        await session.SendAsync("What did page 1 of the first say?");

        Assert.Contains("read_result", ToolNamesOf(gateway.ChatRequests[0])); // offered at first
        var last = gateway.ChatRequests[^1];
        Assert.DoesNotContain("read_result", last.Body); // neither offered nor named once the server took it out
        var sent = Messages(last);
        Assert.Contains(sent, m => m.GetProperty("role").GetString() == "tool" && m.GetProperty("content").GetString()!.Contains("call nc_read_file again with a narrower range"));
        // Without previews the reads pass the budget, so the oldest turns go, and part A's marker says so.
        Assert.Contains(sent, m => m.GetProperty("role").GetString() == "system" && m.GetProperty("content").GetString()!.Contains("read the source again or tell the person"));
    }

    [Fact]
    public void The_marker_without_read_back_is_part_As()
    {
        var messages = new List<ChatMessage> { new(ChatRole.System, ContextBuilder.DroppedMarkerReadBack(3)), new(ChatRole.User, "Hi.") };

        var shown = ContextBuilder.WithoutReadBack(messages, out var changed);

        Assert.True(changed);
        Assert.Equal(ContextBuilder.DroppedMarker(3), shown[0].Text);
        var plain = new List<ChatMessage> { new(ChatRole.User, "Hi.") };
        Assert.Same(plain, ContextBuilder.WithoutReadBack(plain, out var unchanged));
        Assert.False(unchanged);
    }

    private static List<string> ToolNamesOf(Recorded request) =>
        request.Json.TryGetProperty("tools", out var tools)
            ? tools.EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString()!).ToList()
            : new List<string>();

    private static List<string> Texts(IEnumerable<ChatMessage> messages) => messages.Select(m => m.Role + ":" + string.Join("|", m.Contents.Select(c => c switch
    {
        TextContent t => t.Text,
        FunctionResultContent r => (string?)r.Result ?? "",
        FunctionCallContent f => f.Name,
        _ => c.GetType().Name,
    }))).ToList();
}
