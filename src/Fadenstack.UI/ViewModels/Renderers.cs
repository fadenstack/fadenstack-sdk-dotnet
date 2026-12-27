using System.Text.Json;
using Fadenstack.Chat;
using Fadenstack.UI.Parts;

namespace Fadenstack.UI.ViewModels;

/// <summary>
/// Turns a gateway event into parts of the answer. Core renders citations, PII notices and, for an event it
/// does not know, a generic notice (so a UI shows an extension's events sensibly before it knows them). Modules add
/// their own through <see cref="AgentChatOptions.Renderers"/>; the first that handles an event wins.
/// </summary>
public interface IAgentEventRenderer
{
    bool TryRender(FadenstackEventContent gatewayEvent, TurnViewModel turn);
}

internal sealed class CitationsRenderer : IAgentEventRenderer
{
    private const int MaxTitleChars = 200;
    private const int MaxAddressChars = 2000;

    /// <summary>
    /// The page a source came from, read from its <c>url</c> or <c>uri</c>: an absolute <c>http</c> or <c>https</c> address without a user name,
    /// at most 2,000 characters. Anything else is no address: the row shows without a link.
    /// </summary>
    private static Uri? Address(JsonElement source)
    {
        var raw = Json.Str(source, "url") ?? Json.Str(source, "uri");
        if (raw is null)
        {
            return null;
        }
        raw = raw.Trim();
        return raw.Length is > 0 and <= MaxAddressChars && Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            && PanelLinkPolicy.OpensFromAnswer(uri) && uri.UserInfo.Length == 0 && Citation.SiteOf(uri) is not null ? uri : null;
    }

    public bool TryRender(FadenstackEventContent e, TurnViewModel turn)
    {
        if (e.Kind != "faden.citations")
        {
            return false;
        }
        var citations = new List<Citation>();
        if (e.Value.ValueKind == JsonValueKind.Object && e.Value.TryGetProperty("sources", out var sources)
            && sources.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in sources.EnumerateArray())
            {
                if (citations.Count >= CitationsPart.MaxRows)
                {
                    break;
                }
                var address = Address(s);
                // A source with an address is a page: its title first. One without is a document, as it always was.
                var raw = address is null ? Json.Str(s, "source") ?? Json.Str(s, "document_id") ?? Json.Str(s, "title")
                    : Json.Str(s, "title") ?? Json.Str(s, "source") ?? Json.Str(s, "document_id");
                var title = UntrustedText.OneLine(raw, MaxTitleChars) is { Length: > 0 } clean ? clean : address is not null ? Citation.SiteOf(address) ?? turn.Strings.Source : turn.Strings.Source;
                int? chunk = s.TryGetProperty("chunk", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var part) ? part : null;
                double? score = s.TryGetProperty("score", out var sc) && sc.ValueKind == JsonValueKind.Number ? sc.GetDouble() : null;
                citations.Add(new Citation(title, chunk is { } number ? turn.Strings.Part(number) : null, score, address, chunk));
            }
        }
        if (citations.Count == 0)
        {
            return true;
        }
        if (turn.Parts.Count > 0 && turn.Parts[turn.Parts.Count - 1] is CitationsPart last)
        {
            last.Add(citations);
        }
        else
        {
            turn.AddPart(new CitationsPart(citations, turn.Strings));
        }
        return true;
    }
}

internal sealed class PiiRenderer : IAgentEventRenderer
{
    public bool TryRender(FadenstackEventContent e, TurnViewModel turn)
    {
        if (e.Kind != "faden.pii")
        {
            return false;
        }
        if (e.Value.ValueKind == JsonValueKind.Object && e.Value.TryGetProperty("entities", out var entities)
            && entities.ValueKind == JsonValueKind.Object)
        {
            var found = entities.EnumerateObject()
                .Select(p => (Type: p.Name, Count: p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetInt32() : 0))
                .Where(p => p.Count > 0).ToList();
            if (found.Count > 0)
            {
                var total = found.Sum(f => f.Count);
                // Built per language, so the kinds follow the panel's language too.
                string List(UiStrings s) => string.Join(s.PiiListSeparator, found.Select(f => s.PiiItem(s.PiiType(f.Type), f.Count)));
                turn.AddPart(NoticePart.Localized(turn.Strings, NoticeSeverity.Info, s => (s.PiiTitle, s.PiiMessage(total, List(s)), null)));
            }
        }
        return true;
    }
}

/// <summary>
/// <c>faden.pii_pictures_unchecked</c> (core 0.7.2): the personal-data check ran, and the request's pictures went to the model unchecked.
/// One line in the panel's language (compliance's text of 21 Nov), never the gateway's English: the owner's "show that this is a
/// limitation". Once per answer.
/// </summary>
internal sealed class PicturesUncheckedRenderer : IAgentEventRenderer
{
    internal const string EventName = "faden.pii_pictures_unchecked";
    internal const string NoticeKey = "pii_pictures_unchecked";

    public bool TryRender(FadenstackEventContent e, TurnViewModel turn)
    {
        if (e.Kind != EventName)
        {
            return false;
        }
        var count = e.Value.ValueKind == JsonValueKind.Object && e.Value.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number
            && c.TryGetInt32(out var n) ? n : 1;
        if (count > 0 && !turn.Parts.OfType<NoticePart>().Any(p => p.Key == NoticeKey))
        {
            var notice = NoticePart.Localized(turn.Strings, NoticeSeverity.Info, s => (s.PiiTitle, s.PicturesUnchecked(count), null));
            notice.Key = NoticeKey;
            turn.AddPart(notice);
        }
        return true;
    }
}

/// <summary>
/// <c>faden.unmarked</c>: the answer carries no machine-readable AI mark because an administrator allowed that model
/// route to answer unmarked (AI Act Art. 50(2)). Hidden unless the user turned the notice on in the panel's settings;
/// then one quiet notice per answer. Never falls through to the generic notice.
/// </summary>
internal sealed class UnmarkedRenderer : IAgentEventRenderer
{
    internal const string EventName = "faden.unmarked";
    internal const string NoticeKey = "unmarked";

    private readonly Func<bool> _enabled;

    public UnmarkedRenderer(Func<bool> enabled) => _enabled = enabled;

    public bool TryRender(FadenstackEventContent e, TurnViewModel turn)
    {
        if (e.Kind != EventName)
        {
            return false;
        }
        if (_enabled() && !turn.Parts.OfType<NoticePart>().Any(n => n.Key == NoticeKey))
        {
            var notice = NoticePart.Localized(turn.Strings, NoticeSeverity.Info, s => (s.UnmarkedTitle, s.UnmarkedMessage, null));
            notice.Key = NoticeKey;
            turn.AddPart(notice);
        }
        return true;
    }
}

/// <summary>
/// Events the chat shows elsewhere or not at all, and a generic notice for anything else. An answer's receipt
/// (<c>faden.provenance</c>) is kept with the turn by the session; it is no message for the user.
/// </summary>
internal sealed class FallbackRenderer : IAgentEventRenderer
{
    private static readonly HashSet<string> Handled = new(StringComparer.Ordinal)
    {
        "TOOL_CALL_START", "TOOL_CALL_END", "faden.gateway_round", "faden.approval_required", "faden.tool_denied",
        "faden.governance", "faden.tool_mode", "faden.provenance",
    };

    public bool TryRender(FadenstackEventContent e, TurnViewModel turn)
    {
        if (Handled.Contains(e.Kind) || e.Type != "CUSTOM")
        {
            return true;
        }
        // An event without a message is nothing to tell the user: never its raw name.
        if (e.Value.ValueKind != JsonValueKind.Object || Json.Str(e.Value, "message") is not { } message)
        {
            return true;
        }
        turn.AddPart(NoticePart.Localized(turn.Strings, NoticeSeverity.Info, s => (s.NoticeFallback, message, null)));
        return true;
    }
}
