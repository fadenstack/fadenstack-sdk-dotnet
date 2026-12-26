using System.Text.Json;
using Fadenstack.Agents.Sessions;
using Microsoft.Extensions.AI;
using Xunit;

namespace Fadenstack.Agents.Tests;

/// <summary>The history after a stopped turn: the question and the answer's text stay, the tool calls and results go, the model is told. A failed turn stays out whole.</summary>
public class StoppedTurnHistoryTests
{
    private static JsonElement Json(object value) => JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();

    private static TranscriptEntry User(string turn, string text) =>
        new() { Type = EntryTypes.UserMessage, TurnId = turn, Data = Json(new { text }) };

    private static TranscriptEntry Assistant(string turn, string? text, string? callId = null) =>
        new()
        {
            Type = EntryTypes.AssistantMessage,
            TurnId = turn,
            Data = Json(new
            {
                text,
                tool_calls = callId is null ? Array.Empty<object>() : new object[] { new { id = callId, name = "read_page", arguments = "{}" } },
            }),
        };

    private static TranscriptEntry Result(string turn, string callId, string result) =>
        new() { Type = EntryTypes.ToolComplete, TurnId = turn, Data = Json(new { call_id = callId, result }) };

    private static TranscriptEntry Notice(string turn, string outcome) =>
        new() { Type = EntryTypes.GovernanceNotice, TurnId = turn, Data = Json(new { outcome, stage = "input", message = "refused" }) };

    private static TranscriptEntry End(string turn, string status) =>
        new() { Type = EntryTypes.TurnEnd, TurnId = turn, Status = status, Data = Json(new { }) };

    private static List<(string Role, string Text)> Build(params TranscriptEntry[] entries) =>
        new ContextBuilder().Build(entries).Select(m => (m.Role.Value, m.Text)).ToList();

    [Fact]
    public void A_stop_in_the_middle_of_the_text_keeps_the_question_and_the_text_with_a_note()
    {
        var history = Build(User("t1", "q1"), Assistant("t1", "half of it"), End("t1", TurnStatus.Cancelled), User("t2", "q2"));

        Assert.Equal(new[]
        {
            ("user", "q1\n\n" + ContextBuilder.StoppedNote),
            ("assistant", "half of it"),
            ("user", "q2"),
        }, history);
    }

    [Fact]
    public void A_stop_after_a_call_without_a_result_drops_the_call()
    {
        var history = new ContextBuilder().Build(new[]
        {
            User("t1", "q1"), Assistant("t1", "Let me look.", "c1"), End("t1", TurnStatus.Cancelled), User("t2", "q2"),
        });

        Assert.Equal(new[] { ChatRole.User, ChatRole.Assistant, ChatRole.User }, history.Select(m => m.Role));
        Assert.All(history, m => Assert.DoesNotContain(m.Contents, c => c is FunctionCallContent or FunctionResultContent));
        Assert.Equal("Let me look.", history[1].Text);
    }

    [Fact]
    public void A_stop_after_a_call_with_a_result_keeps_the_result_out_too()
    {
        var history = new ContextBuilder().Build(new[]
        {
            User("t1", "q1"), Assistant("t1", "Reading.", "c1"), Result("t1", "c1", "SECRET PAGE"), Assistant("t1", "Now I see"),
            End("t1", TurnStatus.Cancelled), User("t2", "q2"),
        });

        Assert.DoesNotContain(history, m => m.Role == ChatRole.Tool);
        Assert.All(history, m => Assert.DoesNotContain(m.Contents, c => c is FunctionCallContent or FunctionResultContent));
        Assert.DoesNotContain(history, m => m.Text.Contains("SECRET PAGE"));
        // The two answers of the turn are one message once their calls are off: strict chat templates need alternating roles.
        Assert.Equal(new[] { ChatRole.User, ChatRole.Assistant, ChatRole.User }, history.Select(m => m.Role));
        Assert.Equal("Reading.\n\nNow I see", history[1].Text);
    }

    [Fact]
    public void A_call_only_answer_leaves_no_empty_assistant_message()
    {
        var history = Build(User("t1", "q1"), Assistant("t1", null, "c1"), End("t1", TurnStatus.Cancelled), User("t2", "q2"));

        // No assistant text: the two questions become one user message, the note stays with its own question.
        Assert.Equal(new[] { ("user", "q1\n\n" + ContextBuilder.StoppedNote + "\n\nq2") }, history);
    }

    [Fact]
    public void A_stop_before_any_answer_merges_with_the_next_question_and_keeps_the_note()
    {
        var history = Build(User("t1", "q1"), End("t1", TurnStatus.Cancelled), User("t2", "q2"), Assistant("t2", "a2"), End("t2", TurnStatus.Ok), User("t3", "q3"));

        Assert.Equal(new[]
        {
            ("user", "q1\n\n" + ContextBuilder.StoppedNote + "\n\nq2"),
            ("assistant", "a2"),
            ("user", "q3"),
        }, history);
    }

    [Fact]
    public void An_older_turn_without_an_end_counts_as_stopped()
    {
        var history = Build(User("t1", "q1"), Assistant("t1", "partial"), User("t2", "q2"));

        Assert.Equal(new[] { ("user", "q1\n\n" + ContextBuilder.StoppedNote), ("assistant", "partial"), ("user", "q2") }, history);
    }

    [Fact]
    public void Three_stopped_answers_in_a_row_still_carry_every_question()
    {
        var history = Build(
            User("t1", "q1"), End("t1", TurnStatus.Cancelled),
            User("t2", "q2"), End("t2", TurnStatus.Cancelled),
            User("t3", "q3"), End("t3", TurnStatus.Cancelled),
            User("t4", "q4"));

        var text = Assert.Single(history).Text;
        Assert.Equal("user", history[0].Role);
        foreach (var q in new[] { "q1", "q2", "q3", "q4" })
        {
            Assert.Contains(q, text);
        }
        Assert.Equal(3, text.Split(new[] { ContextBuilder.StoppedNote }, StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void An_error_turn_stays_out_whole()
    {
        var history = new ContextBuilder().Build(new[]
        {
            User("t1", "q1"), Assistant("t1", "so far", "c1"), Result("t1", "c1", "r"), End("t1", TurnStatus.Error), User("t2", "q2"),
        });

        Assert.Equal(new[] { ("user", "q2") }, history.Select(m => (m.Role.Value, m.Text)));
    }

    [Fact]
    public void A_failed_turn_with_a_picture_and_an_answer_stays_out_whole()
    {
        var picture = new TranscriptEntry
        {
            Type = EntryTypes.UserMessage,
            TurnId = "t1",
            Data = Json(new { text = "Look.", attachments = new[] { new { title = "p.png", media_type = "image/png", content = "data:image/png;base64,AAAA" } } }),
        };
        var history = new ContextBuilder().Build(new[] { picture, Assistant("t1", "Looking"), End("t1", TurnStatus.Error), User("t2", "Are you there?") });

        var only = Assert.Single(history);
        Assert.Equal(ChatRole.User, only.Role);
        Assert.Equal("Are you there?", only.Text);
        Assert.DoesNotContain(only.Contents, c => c is DataContent or UriContent);
    }

    [Fact]
    public void The_stop_note_speaks_in_the_apps_voice()
    {
        Assert.StartsWith("[Note from the app, not from the person: ", ContextBuilder.StoppedNote, StringComparison.Ordinal);
        Assert.EndsWith("Do not repeat or resume it unless the person asks again.]", ContextBuilder.StoppedNote, StringComparison.Ordinal);
    }

    [Fact]
    public void The_newest_turn_in_progress_goes_whole_without_a_note()
    {
        var history = new ContextBuilder().Build(new[]
        {
            User("t1", "q1"), Assistant("t1", "Reading.", "c1"), Result("t1", "c1", "page"),
        });

        Assert.Equal(new[] { ChatRole.User, ChatRole.Assistant, ChatRole.Tool }, history.Select(m => m.Role));
        Assert.Equal("q1", history[0].Text);
        Assert.Contains(history[1].Contents, c => c is FunctionCallContent);
    }

    [Fact]
    public void A_prompt_blocked_turn_stays_out_whole()
    {
        var history = Build(User("t1", "blocked"), End("t1", TurnStatus.PromptBlocked), User("t2", "q2"));

        Assert.Equal(new[] { ("user", "q2") }, history);
    }

    [Fact]
    public void A_response_blocked_turn_keeps_only_the_question_without_a_note()
    {
        var history = Build(User("t1", "q1"), Assistant("t1", "refused text"), End("t1", TurnStatus.ResponseBlocked), User("t2", "q2"));

        Assert.Equal(new[] { ("user", "q1\n\nq2") }, history);
    }

    [Fact]
    public void A_host_command_turn_stays_out_whole()
    {
        var command = new TranscriptEntry { Type = EntryTypes.UserCommand, TurnId = "t1", Data = Json(new { text = "/run" }) };
        var history = Build(command, Result("t1", "c1", "output"), End("t1", TurnStatus.Ok), User("t2", "q2"));

        Assert.Equal(new[] { ("user", "q2") }, history);
    }

    [Fact]
    public void Read_result_never_reaches_a_result_of_a_stopped_or_failed_turn()
    {
        var entries = new[]
        {
            User("t1", "q1"), Assistant("t1", "Reading.", "c1"), Result("t1", "c1", "STOPPED RESULT"), End("t1", TurnStatus.Cancelled),
            User("t2", "q2"), Assistant("t2", "Reading.", "c2"), Result("t2", "c2", "FAILED RESULT"), End("t2", TurnStatus.Error),
            User("t3", "q3"), Assistant("t3", "Reading.", "c3"), Result("t3", "c3", "GOOD RESULT"), End("t3", TurnStatus.Ok),
            User("t4", "q4"),
        };

        Assert.DoesNotContain("STOPPED RESULT", ReadResult.Run(entries, "c1", null, null, null));
        Assert.DoesNotContain("FAILED RESULT", ReadResult.Run(entries, "c2", null, null, null));
        Assert.Contains("GOOD RESULT", ReadResult.Run(entries, "c3", null, null, null));
        Assert.DoesNotContain("STOPPED RESULT", ReadResult.Run(entries, null, null, null, "RESULT"));
    }

    [Theory]
    [InlineData(TurnStatus.Cancelled)]
    [InlineData(TurnStatus.Error)]
    public void A_stopped_or_failed_turn_with_a_refused_prompt_stays_out_whole(string status)
    {
        var history = Build(User("t1", "refused question"), Notice("t1", "prompt_blocked"), Assistant("t1", "text"), End("t1", status), User("t2", "q2"));

        Assert.Equal(new[] { ("user", "q2") }, history);
    }

    [Fact]
    public void A_stopped_turn_with_a_refused_answer_keeps_only_the_question_with_the_note()
    {
        var history = Build(User("t1", "q1"), Assistant("t1", "refused text", "c1"), Notice("t1", "response_blocked"), End("t1", TurnStatus.Cancelled), User("t2", "q2"));

        Assert.Equal(new[] { ("user", "q1\n\n" + ContextBuilder.StoppedNote + "\n\nq2") }, history);
    }
}
