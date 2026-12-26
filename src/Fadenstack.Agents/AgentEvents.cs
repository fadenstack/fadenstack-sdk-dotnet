using Fadenstack.Chat;
using Fadenstack.Governance;
using Fadenstack.Tools;
using Microsoft.Extensions.AI;

namespace Fadenstack.Agents;

/// <summary>
/// What happens during a turn, in order, for a UI to render (AG-UI's vocabulary in our own types). Every event
/// names its turn.
/// </summary>
public abstract record AgentEvent
{
    public string TurnId { get; init; } = "";
}

public sealed record TurnStarted(ToolMode ToolMode) : AgentEvent;

public sealed record TextDelta(string Text) : AgentEvent;

public sealed record ReasoningDelta(string Text) : AgentEvent;

/// <summary>A tool starts: one of the agent's (<c>host</c>, <c>mcp</c>) or one the gateway runs (<c>gateway</c>).</summary>
public sealed record ToolCallStarted(string CallId, string Name, ToolClass Class, string Source,
    IReadOnlyDictionary<string, object?> Arguments) : AgentEvent;

/// <summary>A tool ended: <c>ok</c>, <c>error</c> or <c>denied</c>. A stopped turn throws instead.</summary>
public sealed record ToolCallCompleted(string CallId, string Name, string Source, string Outcome, string? Result,
    TimeSpan Duration) : AgentEvent
{
    /// <summary>The pictures the tool returned (a rendered slide), for the UI to show; sent to the model only if it sees.</summary>
    public IReadOnlyList<DataContent> Pictures { get; init; } = Array.Empty<DataContent>();
}

/// <summary>A call waits for the user; the <see cref="IApprovalHandler"/> is asked right after.</summary>
public sealed record ApprovalRequested(ApprovalRequest Request) : AgentEvent;

public sealed record ApprovalDecided(ApprovalRequest Request, ApprovalDecision Decision) : AgentEvent;

/// <summary>A refusal, a limit, or a model call that ended with nothing (<c>empty_answer</c>), to show on the turn.</summary>
public sealed record NoticeRaised(GovernanceNotice Notice) : AgentEvent;

/// <summary>Every gateway event as it came, also the ones turned into tool or notice events (citations, PII notice,
/// tool mode, and events this SDK does not know yet).</summary>
public sealed record GatewayEvent(FadenstackEventContent Event) : AgentEvent;

/// <summary>
/// The model's requests leave part of the chat out to fit its window, or no longer do (sdk 0.3.1-rc.4, compaction): how many of the
/// oldest turns go (a line tells the model so), how many tool results are cut to their share, and whether the session went down to 75%
/// of its budget after the model refused a request as too long. Counts only, said when they change, never sent to a server; an app can
/// tell the person. TypeScript: the <c>context_trimmed</c> event.
/// </summary>
public sealed record ContextTrimmed(int TurnsDropped, int ResultsCut, bool Retried) : AgentEvent
{
    /// <summary>How many earlier results go as a preview with their id, which the model reads back with <c>read_result</c> (part B).</summary>
    public int ResultsStubbed { get; init; }
}

public sealed record TurnCompleted(AgentResult Result) : AgentEvent;

/// <summary>How a turn ended. A refusal is a result, not an exception.</summary>
public sealed record AgentResult
{
    public string TurnId { get; init; } = "";

    public ChatOutcome Outcome { get; init; }

    /// <summary>The answer's text (what was shown before a refusal, for a refused answer).</summary>
    public string Text { get; init; } = "";

    public IReadOnlyList<GovernanceNotice> Notices { get; init; } = Array.Empty<GovernanceNotice>();

    public UsageDetails? Usage { get; init; }

    /// <summary>
    /// The receipts of the turn's answers, in order: what the server said made them (none from a server that sends
    /// none). The transcript keeps their ids on each answer's entry (<c>receipts</c>).
    /// </summary>
    public IReadOnlyList<ProvenanceReceiptContent> Receipts { get; init; } = Array.Empty<ProvenanceReceiptContent>();

    /// <summary>
    /// The turn ended after a step because the person sent a new message (<see cref="ChatSession.RequestYield"/>, sdk 0.3.7):
    /// its calls ran and their results are kept, and the model was not asked again. The app sends the new message next.
    /// </summary>
    public bool Yielded { get; init; }

    /// <summary>The first notice that decided the outcome, if any.</summary>
    public GovernanceNotice? Notice => Notices.Count == 0 ? null : Notices[0];
}
