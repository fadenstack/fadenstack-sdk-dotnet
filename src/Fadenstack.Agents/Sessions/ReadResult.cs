using System.Globalization;
using System.Text;
using System.Text.Json;
using Fadenstack.Chat;
using Fadenstack.Tools;
using Microsoft.Extensions.AI;

namespace Fadenstack.Agents.Sessions;

/// <summary>
/// The SDK's <c>read_result</c> tool (sdk 0.3.1-rc.4, compaction part B; Copilot's read-file offset and limit, Amp's read_thread): the
/// model reads back an earlier tool result of this conversation, or a part of it, that the history now carries only as a preview or
/// cut, and with <c>find</c> and no id it searches the whole conversation, the turns left out of the history included. It reads only
/// the transcript of the session the call belongs to, and only what the history itself may carry (<see cref="ContextBuilder.Inclusion"/>):
/// never another conversation, a host command's result, a refused turn or the tool results of a stopped or failed turn (OWASP ASVS 5.0 V8, authorization at the object level). A read
/// on the device, with no approval; a Fadenstack gateway takes the name as the SDK's own read tool (core 0.7.2).
/// </summary>
internal static class ReadResult
{
    public const string Name = "read_result";

    /// <summary>What one call returns at most, in characters: about a quarter of a 24,000-token history.</summary>
    public const int MaxLength = 16_000;

    public const int DefaultLength = 6_000;

    /// <summary>The most passages one <c>find</c> returns, and about how long each is.</summary>
    public const int MaxPassages = 3;

    public const int PassageLength = 1_000;

    private const string Description =
        "Reads again an earlier tool result of this conversation, or part of it: the ones the history shows only as a preview or cut. "
        + "Give the earlier call's id with find: a few words get up to three passages around them, and a part's mark such as \"[Page 10]\" "
        + "gets that part whole. Or give the id with an offset and a length in characters, to read on from where a cut or an earlier read "
        + "ended; an offset is not a page number. Without an id, find searches the whole conversation, the turns left out of the history "
        + "included. Read only the part you need.";

    /// <summary>The tool, for an agent whose model's window is known (the history then shortens earlier results).</summary>
    public static AgentTool Tool()
    {
        var function = AIFunctionFactory.Create(
            typeof(ReadResult).GetMethod(nameof(Call), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!, target: null,
            new AIFunctionFactoryOptions { Name = Name, Description = Description });
        return new AgentTool(function, ToolClass.Read, "sdk", openWorld: false) { Declaration = SdkDeclaration.Of(function) };
    }

    // Every argument optional: the model gives an id with an offset and a length, or find with or without an id.
    private static string Call(AIFunctionArguments arguments, string? id = null, int? offset = null, int? length = null, string? find = null) =>
        Run(arguments.Services?.GetService(typeof(ToolInvocation)) as ToolInvocation, id, offset, length, find);

    /// <summary>The answer to one call, from the session the call belongs to.</summary>
    internal static string Run(ToolInvocation? invocation, string? id, int? offset, int? length, string? find)
    {
        if (invocation?.Session is not { } session)
        {
            return "read_result reads only a conversation's own results, and this call has none.";
        }
        return Run(session.Transcript, id, offset, length, find);
    }

    internal static string Run(IReadOnlyList<TranscriptEntry> transcript, string? id, int? offset, int? length, string? find)
    {
        var included = ContextBuilder.Inclusion(transcript);
        var entries = transcript.Where(included).ToList();
        var words = string.IsNullOrWhiteSpace(find) ? null : find!.Trim();
        if (string.IsNullOrWhiteSpace(id))
        {
            return words is null
                ? "Give the id of an earlier tool call with an offset and a length, or find with a few words."
                : SearchConversation(entries, words);
        }
        var call = id!.Trim();
        var result = entries.LastOrDefault(e => e.Type == EntryTypes.ToolComplete && ChatWire.Str(e.Data, "call_id") == call);
        if (result is null || ChatWire.Str(result.Data, "result") is not { } text)
        {
            return $"No earlier result of this conversation has the id \"{Safe(call)}\".";
        }
        // Every slice of a result comes back inside the fences it stands in (FencedSlice): a part of a fenced result is data, as the whole was.
        if (words is not null && Part(text, words) is { } part)
        {
            var s = ContextBuilder.FencedSlice(text, part.Start, part.End);
            return $"[read_result {Safe(call)}: the part \"{Safe(words)}\", characters {s.Start.ToString("N0", CultureInfo.InvariantCulture)} to {s.End.ToString("N0", CultureInfo.InvariantCulture)} of {text.Length.ToString("N0", CultureInfo.InvariantCulture)}]\n"
                + s.Text
                + (part.Whole && s.End == part.End ? "" : $"\n[More from offset {s.End.ToString(CultureInfo.InvariantCulture)}.]");
        }
        if (words is not null)
        {
            var passages = Passages(text, words);
            return passages.Count == 0
                ? $"[read_result {Safe(call)}: \"{Safe(words)}\" is not in its {text.Length.ToString("N0", CultureInfo.InvariantCulture)} characters.]"
                : $"[read_result {Safe(call)}: {passages.Count} passage(s) for \"{Safe(words)}\" in {text.Length.ToString("N0", CultureInfo.InvariantCulture)} characters]\n\n"
                    + string.Join("\n\n", passages.Select(p => $"[characters {p.Start.ToString("N0", CultureInfo.InvariantCulture)} to {p.End.ToString("N0", CultureInfo.InvariantCulture)}]\n{p.Text}"));
        }
        var start = Math.Max(0, Math.Min(offset ?? 0, text.Length));
        var take = Math.Max(1, Math.Min(length ?? DefaultLength, MaxLength));
        var end = Math.Min(text.Length, start + take);
        var slice = ContextBuilder.FencedSlice(text, start, end);
        var builder = new StringBuilder()
            .Append("[read_result ").Append(Safe(call)).Append(": characters ").Append(slice.Start.ToString("N0", CultureInfo.InvariantCulture))
            .Append(" to ").Append(slice.End.ToString("N0", CultureInfo.InvariantCulture)).Append(" of ").Append(text.Length.ToString("N0", CultureInfo.InvariantCulture))
            .Append(Spans(text, slice.Start, slice.End))
            .Append("]\n").Append(slice.Text);
        if (slice.End < text.Length)
        {
            builder.Append("\n[More from offset ").Append(slice.End.ToString(CultureInfo.InvariantCulture)).Append(".]");
        }
        return builder.ToString();
    }

    /// <summary>
    /// The part a mark such as "[Page 10]" starts, when <paramref name="words"/> is one of the text's own part marks
    /// (<see cref="ContextBuilder.PartMarks"/>): from the mark to the next one, at most <see cref="MaxLength"/> characters. Whole when the
    /// next mark, or the text's end, ends it.
    /// </summary>
    private static (int Start, int End, bool Whole)? Part(string text, string words)
    {
        if (ContextBuilder.PartMarks(text) is not { } marks)
        {
            return null;
        }
        // "[Page 10]", but also "page 10" or "Page 10" without the brackets (the Nextcloud kit's .nc3, 21 Nov: the model searched "page 10").
        var asked = MarkAsked.Match(words) is { Success: true } m0 ? "[" + m0.Groups["word"].Value + " " + m0.Groups["n"].Value + "]" : words;
        var at = marks.All.FindIndex(m => string.Equals(m.Mark, asked, StringComparison.OrdinalIgnoreCase));
        if (at < 0)
        {
            return null;
        }
        var start = marks.All[at].At;
        var next = at + 1 < marks.All.Count ? marks.All[at + 1].At : text.Length;
        var end = Math.Min(next, start + MaxLength);
        return (start, end, end == next);
    }

    /// <summary>A part's mark as a model may ask for it: a word and a number, with or without the brackets.</summary>
    private static readonly System.Text.RegularExpressions.Regex MarkAsked = new(
        @"^\[?\s*(?<word>\p{L}{1,16})\s+(?<n>[0-9]{1,5})\s*\]?\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Which of the text's part marks a slice spans, such as <c>, from "[Page 6]" to "[Page 8]"</c>; empty when it has none.</summary>
    private static string Spans(string text, int start, int end)
    {
        if (end <= start || ContextBuilder.PartMarks(text) is not { } marks)
        {
            return "";
        }
        var from = marks.All.LastOrDefault(m => m.At <= start).Mark ?? marks.All.FirstOrDefault(m => m.At < end).Mark;
        var to = marks.All.LastOrDefault(m => m.At < end).Mark;
        if (from is null || to is null)
        {
            return "";
        }
        return from == to ? $", within \"{from}\"" : $", from \"{from}\" to \"{to}\"";
    }

    /// <summary>Up to three passages of the whole conversation around <paramref name="words"/>: the questions, the answers and the tool results.</summary>
    private static string SearchConversation(IReadOnlyList<TranscriptEntry> entries, string words)
    {
        var found = new List<string>();
        var turn = 0;
        string? current = null;
        foreach (var entry in entries)
        {
            if (entry.TurnId != current)
            {
                current = entry.TurnId;
                turn++;
            }
            var (label, text) = entry.Type switch
            {
                EntryTypes.UserMessage => ($"turn {turn}, the person", ChatWire.Str(entry.Data, "text")),
                EntryTypes.AssistantMessage => ($"turn {turn}, the answer", ChatWire.Str(entry.Data, "text")),
                EntryTypes.ToolComplete => ($"turn {turn}, the result with id \"{Safe(ChatWire.Str(entry.Data, "call_id") ?? "")}\"", ChatWire.Str(entry.Data, "result")),
                _ => ("", null),
            };
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }
            foreach (var passage in Passages(text!, words, entry.Type == EntryTypes.ToolComplete))
            {
                found.Add($"[{label}, characters {passage.Start.ToString("N0", CultureInfo.InvariantCulture)} to {passage.End.ToString("N0", CultureInfo.InvariantCulture)}]\n{passage.Text}");
                if (found.Count == MaxPassages)
                {
                    break;
                }
            }
            if (found.Count == MaxPassages)
            {
                break;
            }
        }
        return found.Count == 0
            ? $"[read_result: \"{Safe(words)}\" is nowhere in this conversation.]"
            : $"[read_result: {found.Count} passage(s) for \"{Safe(words)}\" in this conversation]\n\n" + string.Join("\n\n", found);
    }

    /// <summary>Up to three passages around <paramref name="words"/>; a tool result's (<paramref name="fenced"/>) inside the fences they stand in (<see cref="ContextBuilder.FencedSlice"/>).</summary>
    private static List<(int Start, int End, string Text)> Passages(string text, string words, bool fenced = true)
    {
        var passages = new List<(int Start, int End, string Text)>();
        var at = 0;
        while (passages.Count < MaxPassages && at < text.Length)
        {
            var hit = text.IndexOf(words, at, StringComparison.OrdinalIgnoreCase);
            if (hit < 0)
            {
                break;
            }
            var from = Math.Max(0, hit - PassageLength / 2);
            var to = Math.Min(text.Length, from + PassageLength);
            var (shown, start, end) = fenced ? ContextBuilder.FencedSlice(text, from, to) : (text.Substring(from, to - from), from, to);
            passages.Add((start, end, shown));
            at = Math.Max(to, end);
        }
        return passages;
    }

    /// <summary>A model's id or words as they go back into the answer: at most 100 characters, no quotes, no line breaks.</summary>
    private static string Safe(string text)
    {
        var clean = new string(text.Where(c => !char.IsControl(c) && c != '"').Take(100).ToArray());
        return clean;
    }
}
