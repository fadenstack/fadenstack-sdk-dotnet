using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Fadenstack.Chat;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Fadenstack.Agents.Sessions;

/// <summary>
/// The innermost chat stage (sdk 0.3.1-rc.4, compaction part B; found by the Nextcloud kit): it sees the request after every host stage.
/// When a host stage narrowed the tools so that <c>read_result</c> is gone (a scope policy that keeps only the app's own tools), the
/// history's read-back texts would point the model to a tool it does not have. They are turned into the texts without it (call the
/// tool that gave the result again), and a warning says so once. The SDK never puts the tool back: a host that narrows its tools
/// decides what the model may call.
/// </summary>
internal sealed class ReadBackGuardChatClient : DelegatingChatClient
{
    private readonly ILogger _logger;
    private int _warned;

    public ReadBackGuardChatClient(IChatClient inner, ILogger logger)
        : base(inner)
    {
        _logger = logger;
    }

    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(Guard(messages, options), options, cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(Guard(messages, options), options, cancellationToken);

    private IEnumerable<ChatMessage> Guard(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        if (options?.Tools?.Any(t => t.Name == ReadResult.Name) == true)
        {
            return messages;
        }
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var shown = ContextBuilder.WithoutReadBack(list, out var changed);
        if (changed && Interlocked.Exchange(ref _warned, 1) == 0)
        {
            Log.ReadBackRemovedByStage(_logger);
        }
        return shown;
    }
}

/// <summary>The read-back texts, and the same texts without <c>read_result</c> (<see cref="ReadBackGuardChatClient"/>).</summary>
public sealed partial class ContextBuilder
{
    private static readonly Regex ReadBackFooter = new(
        @"\[Cut at (?<kept>[0-9,]+) of (?<total>[0-9,]+) characters\. For the rest, call read_result with id ""[^""]*"" and offset [0-9]+, or use find\.\]\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex ReadBackMarker = new(
        @"^\[The first (?:turn of this conversation is not included here\. It is kept|(?<n>[0-9]+) turns of this conversation are not included here\. They are kept): search (?:it|them) with read_result \(find\) if the question needs (?:it|them)\. Do not answer from memory\.\]\z",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// The messages with every read-back text turned into its form without <c>read_result</c>: a preview's last sentence names the tool
    /// that gave the result, a cut footer becomes part A's, the marker part A's. The same messages when there was none (<paramref name="changed"/> false).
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
            if (message.Role == ChatRole.System && ReadBackMarker.Match(message.Text ?? "") is { Success: true } marker)
            {
                changed = true;
                shown.Add(new ChatMessage(ChatRole.System, DroppedMarker(marker.Groups["n"].Success ? int.Parse(marker.Groups["n"].Value, CultureInfo.InvariantCulture) : 1)));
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

    private static string WithoutReadBack(string text, string callId, string tool)
    {
        var previewTail = string.Format(CultureInfo.InvariantCulture,
            " To quote or check anything in it, call read_result with id \"{0}\" and an offset and length, or with find; read only the part you need. Do not answer details of it from memory.]",
            callId);
        if (text.StartsWith("[Earlier result, not repeated here: ", StringComparison.Ordinal) && text.EndsWith(previewTail, StringComparison.Ordinal))
        {
            return text.Substring(0, text.Length - previewTail.Length)
                + $" To quote or check anything in it, call {tool} again and read only the part you need. Do not answer details of it from memory.]";
        }
        if (ReadBackFooter.Match(text) is { Success: true } footer)
        {
            return text.Substring(0, footer.Index) + string.Format(CultureInfo.InvariantCulture,
                "[Cut at {0} of {1} characters. For the part you need, call {2} again with a narrower range, or search in the source; do not answer details of the rest from memory.]",
                footer.Groups["kept"].Value, footer.Groups["total"].Value, tool);
        }
        return text;
    }
}
