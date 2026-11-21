using System.Globalization;
using System.Text.RegularExpressions;
using Fadenstack.Chat;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Fadenstack.Agents.Sessions;

/// <summary>
/// What one request of a session's turn carried to the transport (<see cref="ReadBackGuardChatClient.Watch"/>): whether the SDK offered
/// <c>read_result</c>, and whether it was still in the tools when the request left the last stage. Null while no request reached the guard.
/// </summary>
internal sealed class ReadBackProbe
{
    public bool Offered { get; init; }

    public bool? Reached { get; set; }
}

/// <summary>
/// The innermost chat stage (sdk 0.3.1-rc.4, compaction part B; found by the Nextcloud kit): it sees the request after every host stage.
/// It tells the session's turn whether <c>read_result</c> reached the transport (<see cref="Watch"/>), and the session shortens earlier
/// results to previews and points to <c>read_result</c> only once its own request carried the tool there (the Nextcloud kit, 21 Nov: with
/// the tool taken out by a stage, a preview made a 14B model answer one file's question from another's). When a host stage takes the tool
/// out after that, the history's read-back texts are turned into the texts without it (call the tool that gave the result again), and a
/// warning says so once. The SDK never puts the tool back: a host that narrows its tools decides what the model may call.
/// </summary>
internal sealed class ReadBackGuardChatClient : DelegatingChatClient
{
    private static readonly AsyncLocal<ReadBackProbe?> Current = new();

    private readonly ILogger _logger;
    private int _warned;

    public ReadBackGuardChatClient(IChatClient inner, ILogger logger)
        : base(inner)
    {
        _logger = logger;
    }

    /// <summary>
    /// Watches the requests the caller makes from now on, in its own flow (the stages run in it), until <see cref="Unwatch"/>. A stage that
    /// sends from another flow leaves the probe unset, and the session then keeps the texts without <c>read_result</c>.
    /// </summary>
    internal static ReadBackProbe Watch(bool offered)
    {
        var probe = new ReadBackProbe { Offered = offered };
        Current.Value = probe;
        return probe;
    }

    internal static void Unwatch() => Current.Value = null;

    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(Guard(messages, options), options, cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(Guard(messages, options), options, cancellationToken);

    private IEnumerable<ChatMessage> Guard(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var present = options?.Tools?.Any(t => t.Name == ReadResult.Name) == true;
        if (Current.Value is { } probe)
        {
            // Any request of the turn's call that carried it (a stage may send a side request of its own besides).
            probe.Reached = probe.Reached == true || present;
            if (probe.Offered && !present && options?.Tools is not null)
            {
                Warn();
            }
        }
        if (present)
        {
            return messages;
        }
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var shown = ContextBuilder.WithoutReadBack(list, out var changed);
        if (changed)
        {
            Warn();
        }
        return shown;
    }

    private void Warn()
    {
        if (Interlocked.Exchange(ref _warned, 1) == 0)
        {
            Log.ReadBackRemovedByStage(_logger);
        }
    }
}

/// <summary>The read-back texts, and the same texts without <c>read_result</c> (<see cref="ReadBackGuardChatClient"/>).</summary>
public sealed partial class ContextBuilder
{
    private static readonly Regex ReadBackFooter = new(
        @"\A\n\n\[Cut at (?<kept>[0-9,]+) of (?<total>[0-9,]+) characters\. To read on, call read_result with id ""[^""]*"" and offset [0-9]+; to go to a page, a heading or a term, use find, not a guessed offset\.(?: It marks its parts [^\n]*)?\]\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex ReadBackNote = new(
        @"\A\n\n\[Note from the app, not from the person: the first (?:turn|(?<n>[0-9]{1,9}) turns) ", RegexOptions.CultureInvariant);

    /// <summary>
    /// The messages with every read-back text turned into its form without <c>read_result</c>: a preview's last sentences name the tool
    /// that gave the result, a cut footer becomes part A's, the note part A's. The same messages when there was none (<paramref name="changed"/> false).
    /// </summary>
    internal static IList<ChatMessage> WithoutReadBack(IList<ChatMessage> messages, out bool changed)
    {
        var shownMessages = WithoutReadBack(messages);
        changed = !ReferenceEquals(shownMessages, messages);
        return shownMessages;
    }

    private static IList<ChatMessage> WithoutReadBack(IList<ChatMessage> messages)
    {
        var changed = false;
        var tools = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var call in messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
        {
            tools[call.CallId] = call.Name;
        }
        var shown = new List<ChatMessage>(messages.Count);
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.User && message.Contents.LastOrDefault(c => c is TextContent) is TextContent last && PlainNote(last.Text) is { } plainNote)
            {
                changed = true;
                var contents = message.Contents.Select(c => ReferenceEquals(c, last) ? new TextContent(plainNote) : c).ToList();
                shown.Add(new ChatMessage(ChatRole.User, contents) { AuthorName = message.AuthorName });
                continue;
            }
            if (message.Role == ChatRole.Tool && message.Contents.Any(c => c is FunctionResultContent r && ChatWire.ResultText(r).Contains("read_result")))
            {
                var contents = message.Contents.Select(c =>
                {
                    if (c is not FunctionResultContent r || ChatWire.ResultText(r) is not { } text || !text.Contains("read_result"))
                    {
                        return c;
                    }
                    var tool = tools.TryGetValue(r.CallId, out var name) ? name : "the tool that gave it";
                    var plain = WithoutReadBack(text, r.CallId, tool);
                    if (plain == text)
                    {
                        return c;
                    }
                    changed = true;
                    return new FunctionResultContent(r.CallId, plain);
                }).ToList();
                shown.Add(new ChatMessage(ChatRole.Tool, contents));
                continue;
            }
            shown.Add(message);
        }
        return changed ? shown : messages;
    }

    /// <summary>Part A's note in place of the read-back note <paramref name="text"/>; null when it is not one.</summary>
    private static string? PlainNote(string? text)
    {
        if (text is null || ReadBackNote.Match(text) is not { Success: true } note)
        {
            return null;
        }
        var turns = note.Groups["n"].Success ? int.Parse(note.Groups["n"].Value, CultureInfo.InvariantCulture) : 1;
        return text == NoteBreak + DroppedMarkerReadBack(turns) ? NoteBreak + DroppedMarker(turns) : null;
    }

    private static string WithoutReadBack(string text, string callId, string tool)
    {
        if (text.StartsWith("[Earlier result, not repeated here: ", StringComparison.Ordinal) && text.EndsWith(PreviewEnd, StringComparison.Ordinal)
            && text.LastIndexOf(PreviewTail(callId), StringComparison.Ordinal) is var tail and >= 0)
        {
            return text.Substring(0, tail)
                + $" To quote or check anything in it, call {tool} again and read only the part you need. Do not answer details of it from memory.]";
        }
        var footerAt = text.LastIndexOf("\n\n[Cut at ", StringComparison.Ordinal);
        if (footerAt >= 0 && ReadBackFooter.Match(text.Substring(footerAt)) is { Success: true } footer)
        {
            return text.Substring(0, footerAt) + "\n\n" + string.Format(CultureInfo.InvariantCulture,
                "[Cut at {0} of {1} characters. For the part you need, call {2} again with a narrower range, or search in the source; do not answer details of the rest from memory.]",
                footer.Groups["kept"].Value, footer.Groups["total"].Value, tool);
        }
        return text;
    }
}
