using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fadenstack.Chat;
using Microsoft.Extensions.AI;

namespace Fadenstack.Agents.Sessions;

/// <summary>
/// What one request's history may take (sdk 0.3.1-rc.4, compaction part A): the model's window when it is known (the endpoint check in
/// standalone mode, the profile's <c>context_length</c> with a server), what the answer needs, and the fixed parts that go with every
/// request. Unknown window: today's rule.
/// </summary>
public sealed record ContextBudget
{
    /// <summary>The model's context window in tokens; null when nobody knows it.</summary>
    public int? Window { get; init; }

    /// <summary>The tokens kept for the answer: the request's <c>max_tokens</c>, else 4,096 (8,192 when the model thinks).</summary>
    public int ReplyReserve { get; init; } = 4_096;

    /// <summary>The instructions' tokens (a standalone agent's; with a server the gateway adds its own).</summary>
    public int InstructionsTokens { get; init; }

    /// <summary>The tool definitions' tokens.</summary>
    public int ToolTokens { get; init; }

    /// <summary>The share of the budget to use: 1, or 0.75 once the model refused a request of this session as too long.</summary>
    public double Factor { get; init; } = 1;

    /// <summary>
    /// The model can read earlier results back (<c>read_result</c> is offered, part B): an older large result goes as a preview with
    /// its id, and the cut footer and the marker point to <c>read_result</c>.
    /// </summary>
    public bool ReadBack { get; init; }
}

/// <summary>A request's history and what the budget did to it (<see cref="ContextBuilder.Build(IReadOnlyList{TranscriptEntry}, ContextBudget)"/>).</summary>
/// <param name="Messages">The history.</param>
/// <param name="TurnsDropped">How many of the oldest turns are left out (a marker line says so).</param>
/// <param name="ResultsCut">How many tool results are cut to the per-result share.</param>
/// <param name="HistoryTokens">The history budget H; null without a known window.</param>
public sealed record ContextBuild(IList<ChatMessage> Messages, int TurnsDropped, int ResultsCut, long? HistoryTokens)
{
    /// <summary>How many earlier results go as a preview with their id (<see cref="ContextBudget.ReadBack"/>).</summary>
    public int ResultsStubbed { get; init; }
}

/// <summary>
/// Builds a request's history from the transcript, with the session rule applied on the device:
/// a refused prompt and a failed turn are left out whole; of a refused answer only the question stays; of a cancelled turn (also an
/// older turn without an end: the app closed while it ran) the question and the answer's text stay, with a note on the
/// question for the model, and every tool call and result of that turn goes; consecutive user messages are merged; and the oldest
/// turns go when the history passes the budget.
/// Pictures the user attached go with the newest messages only (<see cref="MaxHistoryPictures"/>).
/// </summary>
public sealed partial class ContextBuilder
{
    /// <summary>
    /// Pictures the history carries at most, the newest: each costs the model about as much as a page of text, and the
    /// question is mostly about the last one. Older ones are named in their place.
    /// </summary>
    public const int MaxHistoryPictures = 4;

    /// <summary>What a picture counts for in the history budget, in characters (about a thousand tokens).</summary>
    private const int PictureCharacters = 4_000;

    /// <summary>
    /// What the model gets for a tool that returned nothing (null, an empty or a blank string), also as the text beside
    /// the pictures of a tool that returned only pictures: given an empty tool message, some models stop, guess or end
    /// the turn without a word. For the model only, so in English; the transcript and the tool card keep what the tool
    /// returned.
    /// </summary>
    public const string NoToolResult = "The tool returned no result.";

    /// <summary>About this many tokens of history (4 characters a token); the newest turns are kept.</summary>
    public int TokenBudget { get; set; } = 24_000;

    /// <summary>The share of the window a request may fill, the rest a margin for the estimate (Copilot's <c>* 0.9</c>).</summary>
    public const double WindowShare = 0.9;

    /// <summary>The most of the history budget one tool result takes on its own (CrewAI's 25%).</summary>
    public const double ResultShare = 0.25;

    /// <summary>When the history passes its budget, the oldest whole turns go until it is at or under this share (Open WebUI keeps 40%, summarizes 60%).</summary>
    public const double LowWater = 0.6;

    /// <summary>The newest tool results always go whole (Anthropic's context editing keeps three).</summary>
    public const int NewestResultsKept = 3;

    /// <summary>An older result longer than this, in characters, goes as a preview with its id once its turn has ended (part B).</summary>
    public const int PreviewThreshold = 8_000;

    /// <summary>How much of an older result its preview shows, in characters.</summary>
    public const int PreviewLength = 800;

    /// <summary>
    /// The history for one request within <paramref name="budget"/> (sdk 0.3.1-rc.4, compaction part A; planning's design of 21 Nov from
    /// Copilot, CrewAI, Open WebUI and Claude Code). With a known window: the history budget H = min(<see cref="TokenBudget"/>, P − tool
    /// definitions) − instructions, where P = (window − reply reserve) × 0.9, times <see cref="ContextBudget.Factor"/> (lower after the
    /// model refused a request as too long), so it can only be smaller than before; each tool result is cut to a quarter of H, with a
    /// footer that names its tool and how to read on; and when the history passes H, the oldest whole turns go until it is at or under
    /// 60% of H, and a note at the end of the newest message of the person says so (<see cref="DroppedMarker"/>). The cut is found by
    /// replaying the history's growth from the first turn, so every build lands on the same one and the prompt's start stays the same
    /// between two cuts. The newest turn always stays. Without a known window, today's rule: the oldest turns go one by one.
    /// </summary>
    public ContextBuild Build(IReadOnlyList<TranscriptEntry> entries, ContextBudget budget)
    {
        if (budget is null)
        {
            throw new ArgumentNullException(nameof(budget));
        }
        if (budget.Window is not { } window || window <= 0)
        {
            var plain = Build(entries, Math.Max(0, budget.InstructionsTokens));
            return new ContextBuild(plain, 0, 0, null);
        }
        var history = HistoryTokens(budget, window);
        var (turns, tools, ended) = Turns(entries);
        var stubbed = budget.ReadBack ? Previews(turns, ended, tools) : 0;
        var cap = Math.Max(MinimumResultTokens, (long)(history * ResultShare));
        var cut = 0;
        foreach (var turn in turns)
        {
            for (var m = 0; m < turn.Count; m++)
            {
                if (CutResults(turn[m], cap, tools, budget.ReadBack) is { } shorter)
                {
                    turn[m] = shorter;
                    cut++;
                }
            }
        }
        var dropped = DroppedTurns(turns.Select(t => t.Sum(Tokens)).ToList(), history);
        var kept = Merge(turns.Skip(dropped).SelectMany(t => t).ToList());
        if (dropped > 0)
        {
            WithNote(kept, budget.ReadBack ? DroppedMarkerReadBack(dropped) : DroppedMarker(dropped));
        }
        return new ContextBuild(kept, dropped, cut, history) { ResultsStubbed = stubbed };
    }

    /// <summary>
    /// The note about dropped turns at the end of the person's newest message (the Nextcloud kit, 21 Nov: a 14B model passed over it as a
    /// system line at the start, and a gateway merges every system message into the first for a template that takes only one). For the
    /// model only: the transcript keeps the message as the person wrote it. A blank line apart, as a text of its own.
    /// </summary>
    private static void WithNote(IList<ChatMessage> messages, string note)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role != ChatRole.User)
            {
                continue;
            }
            var contents = messages[i].Contents.ToList();
            contents.Add(new TextContent(NoteBreak + note));
            messages[i] = new ChatMessage(ChatRole.User, contents) { AuthorName = messages[i].AuthorName };
            return;
        }
        messages.Insert(0, new ChatMessage(ChatRole.User, note)); // no message of the person kept: cannot happen, the newest turn stays
    }

    /// <summary>What sets the note apart from the person's own words.</summary>
    internal const string NoteBreak = "\n\n";

    /// <summary>
    /// Replaces each older large result with its preview and id (part B): every result of an ended turn longer than
    /// <see cref="PreviewThreshold"/>, but never the <see cref="NewestResultsKept"/> newest. Fixed when the turn ends, so the start of the
    /// prompt stays the same. How many it replaced.
    /// </summary>
    private static int Previews(List<List<ChatMessage>> turns, List<bool> ended, IReadOnlyDictionary<string, string> tools)
    {
        var places = new List<(int Turn, int Message)>();
        for (var t = 0; t < turns.Count; t++)
        {
            for (var m = 0; m < turns[t].Count; m++)
            {
                if (turns[t][m].Contents.Any(c => c is FunctionResultContent))
                {
                    places.Add((t, m));
                }
            }
        }
        var newest = new HashSet<(int, int)>(places.Skip(Math.Max(0, places.Count - NewestResultsKept)));
        var replaced = 0;
        foreach (var (t, m) in places)
        {
            if (!ended[t] || newest.Contains((t, m)))
            {
                continue;
            }
            var message = turns[t][m];
            var contents = message.Contents.Select(c =>
            {
                if (c is FunctionResultContent r && ChatWire.ResultText(r) is var text && text.Length > PreviewThreshold)
                {
                    replaced++;
                    return new FunctionResultContent(r.CallId, Preview(text, tools.TryGetValue(r.CallId, out var tool) ? tool : null, r.CallId));
                }
                return c;
            }).ToList();
            turns[t][m] = new ChatMessage(ChatRole.Tool, contents);
        }
        return replaced;
    }

    /// <summary>
    /// An older result's preview: its tool, its size, its first characters (contained as an attachment's), and how to read it back. For a
    /// JSON result, the first characters of its longest text, by its field's name (the Nextcloud kit, 21 Nov: a file's preview showed only
    /// the wrapper, the id, name and grant, and none of the document).
    /// </summary>
    internal static string Preview(string text, string? tool, string callId)
    {
        var fence = OwnFence(text);
        var (shown, field) = fence is null ? PreviewSource(text) : FencedSource(fence);
        if (fence is null)
        {
            // Unfenced too (a host's result): a JSON text is decoded here, and an escape such as \u200B spells a hidden character the
            // raw result did not hold (Compliance's blind review, 22 Dec).
            shown = UntrustedContent.Clean(shown);
        }
        var first = shown.Substring(0, Math.Min(PreviewLength, shown.Length));
        if (first.Length > 0 && char.IsHighSurrogate(first[first.Length - 1]))
        {
            first = first.Substring(0, first.Length - 1);
        }
        var begins = field is null ? "It begins" : field.Length == 0 ? "It is JSON; its longest text begins" : $"It is JSON; its \"{field}\" text begins";
        var quoted = fence is null ? first
            : $"<<{fence.Kind} {fence.Tag}>> {fence.Header}{first}{(first.EndsWith("\n", StringComparison.Ordinal) ? "" : "\n")}<<end {fence.Kind} {fence.Tag}>>";
        return string.Format(CultureInfo.InvariantCulture,
            "[Earlier result, not repeated here: {0}, {1:N0} characters. {2}: \"{3}\"",
            string.IsNullOrWhiteSpace(tool) ? "a tool" : tool, text.Length, begins, Contained(quoted)) + PreviewTail(callId) + MarksSentence(shown) + PreviewEnd;
    }

    /// <summary>An SDK fence's opening line (<c>UntrustedContent.FenceText</c>): <c>&lt;&lt;kind TAG&gt;&gt; </c>, then its header. TS: <c>FENCE_OPEN</c>.</summary>
    private static readonly Regex FenceOpen = new(@"<<([a-z0-9-]{1,64}) ([^\s<>]{1,64})>> ", RegexOptions.CultureInvariant);

    /// <summary>An SDK fence's opening or closing line from its start, without the space after it. TS: <c>FENCE_LINE</c>.</summary>
    private static readonly Regex FenceLine = new(@"^<<(?:end )?[a-z0-9-]{1,64} [^\s<>]{1,64}>>", RegexOptions.CultureInvariant);

    private static readonly Regex FenceStart = new(@"^<<([a-z0-9-]{1,64}) ([^\s<>]{1,64})>> ", RegexOptions.CultureInvariant);

    /// <summary>The SDK fence a result starts with (<c>UntrustedContent.Wrap</c>: MCP results, web search, <c>Fence</c>). TS: <c>OwnFence</c>.</summary>
    /// <param name="Kind">The fence's kind.</param>
    /// <param name="Tag">The fence's tag.</param>
    /// <param name="Header">The header line after the tag, with its line break: the SDK's own words.</param>
    /// <param name="Body">What the fence holds, already cleaned; the tag is not in it.</param>
    internal sealed record SdkFence(string Kind, string Tag, string Header, string Body);

    /// <summary>
    /// The SDK fence that <paramref name="text"/> starts with, or null: none, or no closing line with its kind and tag after the header.
    /// </summary>
    internal static SdkFence? OwnFence(string text)
    {
        if (FenceStart.Match(text) is not { Success: true } open)
        {
            return null;
        }
        var kind = open.Groups[1].Value;
        var tag = open.Groups[2].Value;
        var from = open.Length;
        var close = text.IndexOf($"<<end {kind} {tag}>>", from, StringComparison.Ordinal);
        var line = text.IndexOf('\n', from);
        if (close < 0 || line < 0 || line >= close)
        {
            return null;
        }
        var body = text.Substring(line + 1, close - line - 1);
        if (body.EndsWith("\n", StringComparison.Ordinal))
        {
            body = body.Substring(0, body.Length - 1); // the line break the fence puts before the closing line
        }
        return new SdkFence(kind, tag, text.Substring(from, line + 1 - from), body);
    }

    /// <summary>
    /// What a fenced result's preview shows: as <see cref="PreviewSource"/>, of the body. A JSON text is decoded, so it is cleaned as the
    /// fence cleans, and where it holds the tag (an escape can spell it) the body itself is shown. The Nextcloud kit, 13 Dec: a fenced
    /// result's preview was the header and the start of the wrapper, and its fence stayed open.
    /// </summary>
    private static (string Shown, string? Field) FencedSource(SdkFence fence)
    {
        var source = PreviewSource(fence.Body);
        if (source.Field is null)
        {
            return source;
        }
        var shown = UntrustedContent.Clean(source.Shown);
        return shown.Contains(fence.Tag) ? (fence.Body, null) : (shown, source.Field);
    }

    /// <summary>
    /// The first <paramref name="at"/> characters of a tool result for a cut, with the closing line of every SDK fence the cut leaves open,
    /// innermost first, so the cut note after them stands outside every fence (the Nextcloud kit, 13 Dec: the cut dropped the closing line,
    /// and the note stood inside the fence). A cut inside a fence line goes back to the line's start. A fence counts as open when its
    /// closing line comes after the cut. <c>At</c> is where the text goes on.
    /// </summary>
    internal static (string Kept, int At) KeptForCut(string text, int at)
    {
        if (FenceLineAround(text, at) is { } inside)
        {
            at = inside.From;
        }
        var open = new List<string>();
        foreach (Match m in FenceOpen.Matches(text))
        {
            if (m.Index >= at)
            {
                break;
            }
            var close = $"<<end {m.Groups[1].Value} {m.Groups[2].Value}>>";
            if (text.IndexOf(close, m.Index + m.Length, StringComparison.Ordinal) >= at)
            {
                open.Add(close);
            }
        }
        var kept = text.Substring(0, at);
        if (open.Count > 0)
        {
            open.Reverse();
            kept += (kept.EndsWith("\n", StringComparison.Ordinal) || kept.Length == 0 ? "" : "\n") + string.Join("\n", open);
        }
        return (kept, at);
    }

    /// <summary>The SDK fence line that position <paramref name="at"/> falls inside (after its first character, before its end), or null.</summary>
    internal static (int From, int To)? FenceLineAround(string text, int at)
    {
        var p = at > 0 ? text.LastIndexOf("<<", Math.Min(at, text.Length - 1), StringComparison.Ordinal) : -1;
        if (p < 0)
        {
            return null;
        }
        return FenceLine.Match(text.Substring(p, Math.Min(140, text.Length - p))) is { Success: true } line && p + line.Length > at
            ? (p, p + line.Length)
            : null;
    }

    /// <summary>
    /// Characters <paramref name="start"/> to <paramref name="end"/> of a tool result as <c>read_result</c> gives them back, inside the
    /// fences they come from: first the opening line and header of every SDK fence open at <paramref name="start"/> (outermost first),
    /// then the slice, then the closing line of every fence open at <paramref name="end"/> (innermost first). So a part of a fenced result
    /// reads as data again, as the whole did. A start or end inside a fence line, or a start inside a header, moves to the line's start
    /// (an end that would then be at or before <paramref name="start"/> moves to the line's end). Returns the text and where it begins and
    /// ends in <paramref name="text"/>. Text without fences comes back as its slice.
    /// </summary>
    internal static (string Text, int Start, int End) FencedSlice(string text, int start, int end)
    {
        if (FenceLineAround(text, start) is { } first)
        {
            start = first.From;
        }
        foreach (Match m in FenceOpen.Matches(text))
        {
            if (m.Index >= start)
            {
                break;
            }
            var header = text.IndexOf('\n', m.Index + m.Length);
            if (header < 0 || header >= start)
            {
                start = m.Index;
                break;
            }
        }
        if (FenceLineAround(text, end) is { } last)
        {
            end = last.From > start ? last.From : last.To;
        }
        if (end < start)
        {
            end = start;
        }
        var opened = new StringBuilder();
        var open = new List<string>();
        foreach (Match m in FenceOpen.Matches(text))
        {
            if (m.Index >= end)
            {
                break;
            }
            var close = $"<<end {m.Groups[1].Value} {m.Groups[2].Value}>>";
            var closeAt = text.IndexOf(close, m.Index + m.Length, StringComparison.Ordinal);
            if (closeAt < 0)
            {
                continue;
            }
            if (m.Index < start && closeAt >= start)
            {
                var lineEnd = text.IndexOf('\n', m.Index + m.Length) + 1;
                opened.Append(text, m.Index, lineEnd - m.Index);
            }
            if (closeAt >= end)
            {
                open.Add(close);
            }
        }
        var output = opened + text.Substring(start, end - start);
        if (open.Count > 0)
        {
            open.Reverse();
            output += (output.EndsWith("\n", StringComparison.Ordinal) || output.Length == 0 ? "" : "\n") + string.Join("\n", open);
        }
        return (output, start, end);
    }

    /// <summary>The shortest text a JSON result's longest text must have to stand for it in the preview, in characters.</summary>
    private const int PreviewJsonText = 200;

    /// <summary>A field name that may stand in the preview: the app's own words, so letters, digits, <c>_</c>, <c>-</c> and <c>.</c> only.</summary>
    private static readonly Regex PreviewFieldName = new(@"^[\p{L}\p{N}_.-]{1,40}\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// What a preview shows: for a JSON object or array, its longest string value when that is at least <see cref="PreviewJsonText"/>
    /// characters, with its field's name (empty when it has none the preview can show); else the text itself and no name.
    /// </summary>
    private static (string Shown, string? Field) PreviewSource(string text)
    {
        var start = 0;
        while (start < text.Length && char.IsWhiteSpace(text[start]))
        {
            start++;
        }
        if (start == text.Length || (text[start] != '{' && text[start] != '['))
        {
            return (text, null);
        }
        try
        {
            using var json = JsonDocument.Parse(text);
            string? longest = null;
            string? name = null;
            Walk(json.RootElement, null, 0);
            return longest is { Length: >= PreviewJsonText } ? (longest, name is not null && PreviewFieldName.IsMatch(name) ? name : "") : (text, null);

            void Walk(JsonElement element, string? property, int depth)
            {
                if (depth > 32)
                {
                    return;
                }
                switch (element.ValueKind)
                {
                    case JsonValueKind.String when element.GetString() is { } value && value.Length > (longest?.Length ?? -1):
                        (longest, name) = (value, property);
                        break;
                    case JsonValueKind.Object:
                        foreach (var p in element.EnumerateObject())
                        {
                            Walk(p.Value, p.Name, depth + 1);
                        }
                        break;
                    case JsonValueKind.Array:
                        foreach (var item in element.EnumerateArray())
                        {
                            Walk(item, property, depth + 1);
                        }
                        break;
                }
            }
        }
        catch (JsonException)
        {
            return (text, null);
        }
    }

    /// <summary>The start of a preview's read-back sentence, for the call <paramref name="callId"/> (the guard finds it by this).</summary>
    internal static string PreviewTail(string callId) => string.Format(CultureInfo.InvariantCulture,
        " To quote or check anything in it, call read_result with id \"{0}\": find goes to a page, a heading or a term, and an offset and length read a known part; read only the part you need.",
        callId);

    /// <summary>A preview's last sentence.</summary>
    internal const string PreviewEnd = " Do not answer details of it from memory.]";

    /// <summary>The note when the dropped turns can be searched (part B; planning's design of 21 Nov, layer 4a).</summary>
    internal static string DroppedMarkerReadBack(int turns) => (turns == 1
        ? "[Note from the app, not from the person: the first turn of this conversation is not included here, but it is kept. If this question needs it, search it with read_result and find, without an id."
        : $"[Note from the app, not from the person: the first {turns.ToString(CultureInfo.InvariantCulture)} turns of this conversation are not included here, but they are kept. If this question needs them, search them with read_result and find, without an id.")
        + " Do not answer from memory, and do not say that something was never given.]";

    /// <summary>A part mark in a text, such as "[Page 3]" or "[Seite 3]": a word of letters, a space, a number, in brackets.</summary>
    private static readonly Regex PartMark = new(@"\[(?<word>\p{L}{1,16}) (?<n>[0-9]{1,5})\]", RegexOptions.CultureInvariant);

    /// <summary>
    /// The text's own part marks (the Nextcloud kit, 21 Nov: the model guessed offsets for "page 10" and never used find): the first word
    /// that marks at least two parts with different numbers, and where each of its marks is. Null when there is none.
    /// </summary>
    internal static (string First, string Second, List<(int At, string Mark)> All)? PartMarks(string text)
    {
        // Per word, its marks in order; the word with the most marks wins (a page mark beats a few references), the earlier on a tie.
        var words = new Dictionary<string, List<(int At, string Mark, string N)>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (Match m in PartMark.Matches(text))
        {
            var w = m.Groups["word"].Value;
            if (!words.TryGetValue(w, out var marks))
            {
                words[w] = marks = new List<(int At, string Mark, string N)>();
                order.Add(w);
            }
            marks.Add((m.Index, m.Value, m.Groups["n"].Value));
        }
        List<(int At, string Mark, string N)>? best = null;
        foreach (var w in order)
        {
            var marks = words[w];
            if (marks.Select(x => x.N).Distinct(StringComparer.Ordinal).Skip(1).Any() && (best is null || marks.Count > best.Count))
            {
                best = marks;
            }
        }
        if (best is null)
        {
            return null;
        }
        var second = best.First(x => x.N != best[0].N);
        return (best[0].Mark, second.Mark, best.Select(x => (x.At, x.Mark)).ToList());
    }

    /// <summary>The sentence that names the text's part marks, so the model finds a part by its mark; empty when it has none.</summary>
    internal static string MarksSentence(string text) => PartMarks(text) is { } marks
        ? $" It marks its parts \"{marks.First}\", \"{marks.Second}\" and so on: to go to one, find its mark."
        : "";

    /// <summary>The fewest tokens a cut result keeps, whatever the budget: enough to say what it is.</summary>
    private const long MinimumResultTokens = 256;

    /// <summary>The history budget H for a known window, in tokens (never below a small floor: the newest turn goes anyway).</summary>
    internal long HistoryTokens(ContextBudget budget, int window)
    {
        var prompt = (long)Math.Floor((window - (long)Math.Max(0, budget.ReplyReserve)) * WindowShare);
        var history = Math.Min(TokenBudget, prompt - Math.Max(0, budget.ToolTokens)) - Math.Max(0, budget.InstructionsTokens);
        var factor = budget.Factor is > 0 and <= 1 ? budget.Factor : 1;
        return Math.Max(MinimumResultTokens * 2, (long)Math.Floor(history * factor));
    }

    /// <summary>
    /// How many of the oldest turns go: replayed from the first turn, the cut moves forward only when the kept span passes
    /// <paramref name="budget"/>, and then until it is at or under <see cref="LowWater"/> of it; the newest turn always stays.
    /// </summary>
    internal static int DroppedTurns(IReadOnlyList<long> sizes, long budget)
    {
        var low = (long)Math.Floor(budget * LowWater);
        var cut = 0;
        long span = 0;
        for (var i = 0; i < sizes.Count; i++)
        {
            span += sizes[i];
            if (span <= budget)
            {
                continue;
            }
            while (cut < i && span > low)
            {
                span -= sizes[cut];
                cut++;
            }
        }
        return cut;
    }

    /// <summary>The note about dropped turns, at the end of the person's newest message: for the model only, in English, the same text until the cut moves again.</summary>
    internal static string DroppedMarker(int turns) => (turns == 1
        ? "[Note from the app, not from the person: the first turn of this conversation is not included here."
        : $"[Note from the app, not from the person: the first {turns.ToString(CultureInfo.InvariantCulture)} turns of this conversation are not included here.")
        + " If this question needs them, read the source again or tell the person that you no longer have that part. Do not guess, and do not say that something was never given.]";

    /// <summary>
    /// The note at the end of the question of a cancelled turn (the person pressed Stop, or the app closed while it ran), in the app's
    /// voice: for the model only, in English. The turn's tool calls and results are not in the history, so the model must not rely on
    /// them, and an action the answer started may have run, so it must not be redone unasked. TS: <c>CANCELLED_TURN_NOTE</c>. Python: <c>CANCELLED_NOTE</c>.
    /// </summary>
    public const string StoppedNote = "[Note from the app, not from the person: the person stopped your answer to this message before it finished. "
        + "Its tool calls and results are not kept, and an action it started may or may not have run. Do not repeat or resume it unless the person asks again.]";

    /// <summary>A tool result's text cut to <paramref name="tokens"/>, with the footer that says where and how to read on with read_result (part B).</summary>
    internal static string CutResultReadBack(string text, long tokens, string callId)
    {
        var (kept, at) = KeptForCut(text, CutPoint(text, tokens));
        return kept + "\n\n" + string.Format(CultureInfo.InvariantCulture,
            "[Cut at {0:N0} of {1:N0} characters. To read on, call read_result with id \"{2}\" and offset {3}; to go to a page, a heading or a term, use find, not a guessed offset.{4}]",
            at, text.Length, callId, at, MarksSentence(text));
    }

    /// <summary>A tool result's text cut to <paramref name="tokens"/>, with the footer that says where and how to read on.</summary>
    internal static string CutResult(string text, long tokens, string? tool)
    {
        var (kept, at) = KeptForCut(text, CutPoint(text, tokens));
        var name = string.IsNullOrWhiteSpace(tool) ? "the tool that gave it" : tool;
        return kept + "\n\n" + string.Format(CultureInfo.InvariantCulture,
            "[Cut at {0:N0} of {1:N0} characters. For the part you need, call {2} again with a narrower range, or search in the source; do not answer details of the rest from memory.]",
            at, text.Length, name);
    }

    // The first characters of the text that come to about this many tokens; never between the two halves of a surrogate pair.
    private static int CutPoint(string text, long tokens)
    {
        double used = 0;
        for (var i = 0; i < text.Length; i++)
        {
            used += text[i] < 0x80 ? 0.25 : 1;
            if (used > tokens)
            {
                return i > 0 && char.IsLowSurrogate(text[i]) ? i - 1 : i;
            }
        }
        return text.Length;
    }

    private static ChatMessage? CutResults(ChatMessage message, long cap, IReadOnlyDictionary<string, string> tools, bool readBack = false)
    {
        if (message.Role != ChatRole.Tool || !message.Contents.Any(c => c is FunctionResultContent r && Tokens(ChatWire.ResultText(r)) > cap))
        {
            return null;
        }
        var contents = message.Contents.Select(c => c is FunctionResultContent r && ChatWire.ResultText(r) is var text && Tokens(text) > cap
            ? new FunctionResultContent(r.CallId, readBack ? CutResultReadBack(text, cap, r.CallId) : CutResult(text, cap, tools.TryGetValue(r.CallId, out var tool) ? tool : null))
            : c).ToList();
        return new ChatMessage(ChatRole.Tool, contents);
    }

    /// <summary>
    /// About how many tokens a text is for a model's tokenizer, never fewer: a quarter for each ASCII character (English runs at four to
    /// five a token), one for any other (a CJK character is about one token; an umlaut costs less, so this errs on the safe side).
    /// </summary>
    internal static long Tokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }
        long ascii = 0;
        long other = 0;
        foreach (var c in text!)
        {
            if (c < 0x80)
            {
                ascii++;
            }
            else if (!char.IsLowSurrogate(c))
            {
                other++;
            }
        }
        return (ascii + 3) / 4 + other;
    }

    private static long Tokens(ChatMessage message) => message.Contents.Sum(c => c switch
    {
        TextContent t => Tokens(t.Text),
        DataContent d when d.HasTopLevelMediaType("image") => PictureCharacters / 4,
        FunctionCallContent f => 8 + Tokens(JsonSerializer.Serialize(f.Arguments)),
        FunctionResultContent r => Tokens(ChatWire.ResultText(r)),
        _ => 0,
    });


    public IList<ChatMessage> Build(IReadOnlyList<TranscriptEntry> entries) => Build(entries, 0);

    /// <summary>
    /// The history, within <see cref="TokenBudget"/> less <paramref name="reservedTokens"/>: what goes with it on every request
    /// and is not in the transcript, such as a standalone agent's instructions (sdk/51 I03 commit 4a).
    /// </summary>
    public IList<ChatMessage> Build(IReadOnlyList<TranscriptEntry> entries, int reservedTokens) =>
        Merge(Trim(Turns(entries).Turns, Math.Max(0, reservedTokens)));

    /// <summary>
    /// The session rule as a test of one entry: what of the transcript may reach the model at all. A host command's turn is left out
    /// whole, as is a refused prompt; of a refused answer only the question stays; of a cancelled turn (also an older turn without an
    /// end) only the question and the answer's text stay (the tool calls in an answer are taken off in <see cref="Turns"/>), and no
    /// tool result. A failed turn stays out whole too: the gateway often refuses it for good (an organisation's picture or size rule),
    /// so sending it again would fail every later request of the chat (ASVS 5.0 V16.5.2). The history and <c>read_result</c> both
    /// follow it, so a read-back never reaches what the history never carried. TS: <c>inclusion</c>.
    /// </summary>
    internal static Func<TranscriptEntry, bool> Inclusion(IReadOnlyList<TranscriptEntry> entries)
    {
        var statusOf = TurnStates(entries);
        var blockedOf = BlockedTurns(entries);
        return entry =>
        {
            if (statusOf(entry) is not { } turnStatus)
            {
                return false;
            }
            if (turnStatus == TurnStatus.Error)
            {
                return false;
            }
            // A stopped turn that the gateway had refused (a governance notice on it) is left as the refusal says: a refused
            // prompt or answer never comes back through a turn that ended some other way.
            if (turnStatus == TurnStatus.Cancelled && blockedOf(entry) is { } blocked)
            {
                turnStatus = blocked;
            }
            return turnStatus switch
            {
                TurnStatus.PromptBlocked => false,
                TurnStatus.ResponseBlocked => entry.Type == EntryTypes.UserMessage,
                TurnStatus.Cancelled => entry.Type is EntryTypes.UserMessage or EntryTypes.AssistantMessage,
                _ => true,
            };
        };
    }

    /// <summary>
    /// The refusal a turn's governance notice records, whatever its end: <see cref="TurnStatus.PromptBlocked"/> or
    /// <see cref="TurnStatus.ResponseBlocked"/> (a prompt refusal wins), else null. TS: <c>refusalsByTurn</c>.
    /// </summary>
    private static Func<TranscriptEntry, string?> BlockedTurns(IReadOnlyList<TranscriptEntry> entries)
    {
        var blocked = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (e.Type != EntryTypes.GovernanceNotice || e.TurnId is null)
            {
                continue;
            }
            var outcome = Str(e.Data, "outcome");
            if (outcome == "prompt_blocked")
            {
                blocked[e.TurnId] = TurnStatus.PromptBlocked;
            }
            else if (outcome == "response_blocked" && !blocked.ContainsKey(e.TurnId))
            {
                blocked[e.TurnId] = TurnStatus.ResponseBlocked;
            }
        }
        return entry => entry.TurnId is not null && blocked.TryGetValue(entry.TurnId, out var b) ? b : null;
    }

    /// <summary>
    /// A turn's status for the session rule, or null for an entry with no turn and for a host command's turn. The newest turn without an
    /// end is in progress (<see cref="TurnStatus.Ok"/>); an older one was cut off (the app closed while it ran) and counts as cancelled.
    /// </summary>
    private static Func<TranscriptEntry, string?> TurnStates(IReadOnlyList<TranscriptEntry> entries)
    {
        var status = entries.Where(e => e.Type == EntryTypes.TurnEnd && e.TurnId is not null)
            .GroupBy(e => e.TurnId!).ToDictionary(g => g.Key, g => g.Last().Status ?? TurnStatus.Ok);
        var newest = entries.LastOrDefault(e => e.TurnId is not null)?.TurnId;
        // The turns of host commands the person started: local tool activity, not model turns. Replaying their results would
        // disclose content without a prompt and leave tool messages without a call.
        var commands = new HashSet<string>(entries.Where(e => e.Type == EntryTypes.UserCommand && e.TurnId is not null).Select(e => e.TurnId!),
            StringComparer.Ordinal);
        return entry =>
        {
            if (entry.TurnId is null || commands.Contains(entry.TurnId))
            {
                return null;
            }
            return status.TryGetValue(entry.TurnId, out var s) ? s
                : entry.TurnId == newest ? TurnStatus.Ok : TurnStatus.Cancelled;
        };
    }

    /// <summary>The included turns as messages, in order, whether each has ended, and each tool call's name by its id.</summary>
    private static (List<List<ChatMessage>> Turns, Dictionary<string, string> Tools, List<bool> Ended) Turns(IReadOnlyList<TranscriptEntry> entries)
    {
        var Included = Inclusion(entries);
        var statusOf = TurnStates(entries);
        var ended = new HashSet<string>(entries.Where(e => e.Type == EntryTypes.TurnEnd && e.TurnId is not null).Select(e => e.TurnId!), StringComparer.Ordinal);
        var withPictures = NewestPictures(entries.Where(e => e.TurnId is not null && Included(e)).ToList());
        var turns = new List<List<ChatMessage>>();
        var endedTurns = new List<bool>();
        var tools = new Dictionary<string, string>(StringComparer.Ordinal);
        string? currentTurn = null;
        foreach (var entry in entries)
        {
            if (entry.TurnId is null || !Included(entry))
            {
                continue;
            }
            var message = ToMessage(entry, withPictures.Contains(entry.Id));
            if (message is not null && statusOf(entry) == TurnStatus.Cancelled)
            {
                message = Stopped(message);
            }
            if (message is null)
            {
                continue;
            }
            foreach (var call in message.Contents.OfType<FunctionCallContent>())
            {
                tools[call.CallId] = call.Name;
            }
            if (entry.TurnId != currentTurn)
            {
                turns.Add(new List<ChatMessage>());
                endedTurns.Add(ended.Contains(entry.TurnId));
                currentTurn = entry.TurnId;
            }
            turns[turns.Count - 1].Add(message);
        }
        return (turns, tools, endedTurns);
    }

    /// <summary>
    /// One message of a cancelled turn: the question gets the note for the model at its end; an answer keeps its text and
    /// loses its tool calls (their results are not in the history), and is null when nothing of it is left. TS: <c>stoppedTurns</c> and <c>ContextBuilder.#turns</c>.
    /// </summary>
    private static ChatMessage? Stopped(ChatMessage message)
    {
        if (message.Role == ChatRole.User)
        {
            var contents = message.Contents.ToList();
            contents.Add(new TextContent(NoteBreak + StoppedNote));
            return new ChatMessage(ChatRole.User, contents) { AuthorName = message.AuthorName };
        }
        var kept = message.Contents.Where(c => c is not FunctionCallContent).ToList();
        return kept.Count == 0 ? null : new ChatMessage(message.Role, kept) { AuthorName = message.AuthorName };
    }

    /// <summary>
    /// The user messages whose pictures still go (by entry id): the newest, up to <see cref="MaxHistoryPictures"/> in all.
    /// The newest message with pictures keeps all of its own, however many.
    /// </summary>
    private static HashSet<string> NewestPictures(IReadOnlyList<TranscriptEntry> entries)
    {
        var chosen = new HashSet<string>(StringComparer.Ordinal);
        var left = MaxHistoryPictures;
        for (var i = entries.Count - 1; i >= 0 && left > 0; i--)
        {
            var entry = entries[i];
            if (entry.Type != EntryTypes.UserMessage)
            {
                continue;
            }
            var count = PicturesOf(entry.Data).Count;
            if (count == 0)
            {
                continue;
            }
            if (count > left && chosen.Count > 0)
            {
                break;
            }
            chosen.Add(entry.Id);
            left -= count;
        }
        return chosen;
    }

    private IEnumerable<ChatMessage> Trim(List<List<ChatMessage>> turns, int reservedTokens)
    {
        var kept = new List<List<ChatMessage>>();
        var budget = Math.Max(0, TokenBudget - (long)reservedTokens) * 4L;
        for (var i = turns.Count - 1; i >= 0; i--)
        {
            var size = turns[i].Sum(Size);
            if (kept.Count > 0 && size > budget)
            {
                break; // the newest turn always goes, whatever its size
            }
            budget -= size;
            kept.Insert(0, turns[i]);
        }
        return kept.SelectMany(t => t);
    }

    private static long Size(ChatMessage message) => message.Contents.Sum(c => c switch
    {
        TextContent t => t.Text?.Length ?? 0,
        DataContent d when d.HasTopLevelMediaType("image") => PictureCharacters,
        FunctionCallContent f => 32 + JsonSerializer.Serialize(f.Arguments).Length,
        FunctionResultContent r => ChatWire.ResultText(r).Length,
        _ => 0,
    });

    /// <summary>
    /// Strict chat templates refuse roles that do not alternate: adjacent user messages become one. With pictures, their
    /// parts are kept in order, the text between two messages apart as it was. Adjacent answers with text only (a stopped
    /// turn's, once its tool calls are taken off) become one too. TS: <c>ContextBuilder.#turns</c> joins them.
    /// </summary>
    private static IList<ChatMessage> Merge(IEnumerable<ChatMessage> messages)
    {
        var merged = new List<ChatMessage>();
        foreach (var message in messages)
        {
            if (merged.Count > 0 && message.Role == ChatRole.Assistant && merged[merged.Count - 1].Role == ChatRole.Assistant
                && TextOnly(message) && TextOnly(merged[merged.Count - 1]))
            {
                merged[merged.Count - 1] = new ChatMessage(ChatRole.Assistant, merged[merged.Count - 1].Text + "\n\n" + message.Text)
                {
                    AuthorName = merged[merged.Count - 1].AuthorName,
                };
                continue;
            }
            if (merged.Count > 0 && message.Role == ChatRole.User && merged[merged.Count - 1].Role == ChatRole.User)
            {
                var previous = merged[merged.Count - 1];
                merged[merged.Count - 1] = TextOnly(previous) && TextOnly(message)
                    ? new ChatMessage(ChatRole.User, previous.Text + "\n\n" + message.Text)
                    : new ChatMessage(ChatRole.User, JoinParts(previous.Contents, message.Contents));
                continue;
            }
            merged.Add(message);
        }
        return merged;
    }

    private static bool TextOnly(ChatMessage message) => message.Contents.All(c => c is TextContent);

    /// <summary>Two messages' parts as one, the text between them kept apart as it is between two messages.</summary>
    private static List<AIContent> JoinParts(IList<AIContent> first, IList<AIContent> second)
    {
        var parts = new List<AIContent>(first);
        var rest = second.AsEnumerable();
        if (parts.Count > 0 && parts[parts.Count - 1] is TextContent last && second.Count > 0 && second[0] is TextContent next)
        {
            parts[parts.Count - 1] = new TextContent(last.Text + "\n\n" + next.Text);
            rest = second.Skip(1);
        }
        parts.AddRange(rest);
        return parts;
    }

    /// <summary>
    /// One transcript entry as a message for the model, or null. A user message's pictures go as image parts before its
    /// text unless <paramref name="pictures"/> is false (an older message: they are named instead).
    /// </summary>
    internal static ChatMessage? ToMessage(TranscriptEntry entry, bool pictures = true)
    {
        var data = entry.Data;
        switch (entry.Type)
        {
            case EntryTypes.UserMessage:
            {
                var sent = pictures ? PicturesOf(data) : new List<DataContent>();
                var text = WithAttachments(data, pictures);
                if (sent.Count == 0)
                {
                    return new ChatMessage(ChatRole.User, text);
                }
                // The pictures first, then what was said about them: the question comes last, as with the other attachments.
                var contents = new List<AIContent>(sent) { new TextContent(text) };
                return new ChatMessage(ChatRole.User, contents);
            }
            case EntryTypes.AssistantMessage:
            {
                var contents = new List<AIContent>();
                if (Str(data, "text") is { Length: > 0 } text)
                {
                    contents.Add(new TextContent(text));
                }
                if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("tool_calls", out var calls))
                {
                    foreach (var call in calls.EnumerateArray())
                    {
                        contents.Add(ChatWire.Call(Str(call, "id") ?? "", Str(call, "name") ?? "", Str(call, "arguments")));
                    }
                }
                return contents.Count == 0 ? null : new ChatMessage(ChatRole.Assistant, contents);
            }
            case EntryTypes.ToolComplete:
            {
                var result = Str(data, "result") is { } r && !string.IsNullOrWhiteSpace(r) ? r : NoToolResult;
                return new ChatMessage(ChatRole.Tool, new List<AIContent> { new FunctionResultContent(Str(data, "call_id") ?? "", result) });
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// The user's text after what they attached, each in an <c>&lt;attachment&gt;</c> block the model can tell
    /// apart from the question. A picture goes as an image part, not here; one that is no longer sent
    /// (<paramref name="pictures"/> false) is named.
    /// </summary>
    internal static string WithAttachments(JsonElement data, bool pictures = true)
    {
        var text = Str(data, "text") ?? "";
        var list = AttachmentsOf(data);
        if (list.Count == 0)
        {
            return text;
        }
        var builder = new System.Text.StringBuilder();
        for (var n = 0; n < list.Count; n++)
        {
            var a = list[n];
            var picture = MessageAttachment.IsPictureType(Str(a, "media_type"));
            if (picture && pictures && Picture(a) is not null)
            {
                continue; // an image part
            }
            // The id is the attachment's place in the message (pictures counted), so it names the same one every time.
            builder.Append("<attachment id=\"a").Append(n + 1).Append("\" title=\"").Append(Attr(Str(a, "title"))).Append('"');
            foreach (var name in new[] { "kind", "source", "reference" })
            {
                if (Str(a, name) is { Length: > 0 } value)
                {
                    builder.Append(' ').Append(name).Append("=\"").Append(Attr(value)).Append('"');
                }
            }
            var content = picture ? "[A picture the user attached earlier; it is not sent again.]" : UntrustedContent.Clean(Str(a, "content") ?? "");
            builder.Append(">\n").Append(Contained(content)).Append("\n</attachment>\n\n");
        }
        return builder.Append(text).ToString();
    }

    private static List<JsonElement> AttachmentsOf(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty("attachments", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().ToList()
            : new List<JsonElement>();

    /// <summary>A user message's pictures, as the model gets them.</summary>
    private static List<DataContent> PicturesOf(JsonElement data) =>
        AttachmentsOf(data).Select(Picture).Where(p => p is not null).Select(p => p!).ToList();

    /// <summary>
    /// The attachment's picture, for the model: an <c>image/*</c> attachment whose content is a <c>data:image/</c> URL.
    /// Null for any other, and for one whose URL is broken (it is named instead: its content is never text to send).
    /// </summary>
    private static DataContent? Picture(JsonElement attachment)
    {
        if (!MessageAttachment.IsPictureType(Str(attachment, "media_type"))
            || Str(attachment, "content") is not { } url || !url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        try
        {
            return new DataContent(url);
        }
        catch (Exception e) when (e is UriFormatException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>An attachment's text cannot close its block, or open another: <c>&lt;attachment</c> and <c>&lt;/attachment</c> (any case) lose their bracket.</summary>
    private static string Contained(string content) =>
        Regex.Replace(content, "<(/?attachment)", "&lt;$1", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// An attribute of the <c>&lt;attachment …&gt;</c> line. It stands outside every fence, and other people write it (a file name, a page
    /// or document title), so it is cleaned with the same list as fenced content (<see cref="UntrustedContent.Clean"/>) and a line break
    /// becomes a space. TS: <c>attr</c>.
    /// </summary>
    private static string Attr(string? value) =>
        AttrBreaks.Replace(UntrustedContent.Clean(value ?? ""), " ").Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;");

    private static readonly Regex AttrBreaks = new("[\r\n\t\u2028\u2029]+", RegexOptions.CultureInvariant);

    private static string? Str(JsonElement e, string name) => ChatWire.Str(e, name);
}
