using Fadenstack.Tools;

namespace Fadenstack.Agents;

/// <summary>A tool call that waits for the user.</summary>
public sealed record ApprovalRequest
{
    /// <summary>
    /// The session (<see cref="ChatSession.Id"/>) the call belongs to. Empty when a caller does not say: a screen that
    /// shows several chats at once uses it to hand the request to the chat that owns it.
    /// </summary>
    public string SessionId { get; init; } = "";

    /// <summary>The turn within that session the call belongs to. Empty when a caller does not say.</summary>
    public string TurnId { get; init; } = "";

    public string CallId { get; init; } = "";

    public string ToolName { get; init; } = "";

    public ToolClass ToolClass { get; init; }

    /// <summary><c>host</c>, <c>mcp</c>, or <c>gateway</c> (a gateway tool the gateway holds for the user).</summary>
    public string Source { get; init; } = "host";

    /// <summary>The MCP server's label, for a tool from a local MCP server (<see cref="AgentTool.Server"/>).</summary>
    public string? Server { get; init; }

    /// <summary>The server's own hint that the tool only reads (<see cref="AgentTool.ReadOnlyHint"/>); null when it gave none.</summary>
    public bool? ReadOnlyHint { get; init; }

    /// <summary>The server's own hint that the tool may delete or overwrite (<see cref="AgentTool.DestructiveHint"/>); null when it gave none.</summary>
    public bool? DestructiveHint { get; init; }

    /// <summary>
    /// The app's own destructive tool says this call can be undone (<see cref="AgentTool.Undoable"/>): the card says it deletes and can
    /// be undone for a while, instead of "Cannot be undone". False for every other tool; never from an MCP server's hint.
    /// </summary>
    public bool Undoable { get; init; }

    /// <summary>Why it asks: the tool mode, or the admin's message for a rule (<see cref="RequiredByRule"/>).</summary>
    public string Reason { get; init; } = "";

    /// <summary>
    /// The call's arguments, for the prompt. For a gateway tool: what the gateway's event carried (core 0.7.1 rc22), the JSON object's
    /// members, or, when the text was cut or is not a JSON object, one member <c>arguments</c> holding the text (see
    /// <see cref="ArgumentsShortened"/>); empty from an older gateway. TS: <c>arguments</c>.
    /// </summary>
    public IReadOnlyDictionary<string, object?> Arguments { get; init; } = new Dictionary<string, object?>();

    /// <summary>
    /// <see cref="Arguments"/> holds the call's text as one read-only value because it was cut (at most 8000 characters from the gateway) or
    /// is not a JSON object: the card says "The arguments are shortened." TS: <c>argumentsShortened</c>.
    /// </summary>
    public bool ArgumentsShortened { get; init; }

    /// <summary>SHA-256 of the arguments' JSON text for the audit log and the server's events; null where the SDK never had the text.</summary>
    internal string? ArgumentsSha256 { get; init; }

    /// <summary>
    /// Whether "Allow for this chat" may be offered. Never for a destructive or unclassified tool, nor for a call an
    /// admin's "Ask first" rule covers: those ask every time.
    /// </summary>
    public bool CanAllowForSession { get; init; }

    /// <summary>Whether "Allow always" may be offered: where "Allow for this chat" may.</summary>
    public bool CanAllowAlways { get; init; }

    /// <summary>
    /// The durations "Allow for…" may offer: a grant for a time, held by the server, for a read or write tool the agent
    /// allows it for (its <c>standing</c> has <c>time</c>), at most its longest grant. Empty: not offered.
    /// </summary>
    public IReadOnlyList<TimeSpan> GrantDurations { get; init; } = Array.Empty<TimeSpan>();

    /// <summary>Whether the card offers "Allow for…" (<see cref="GrantDurations"/>).</summary>
    public bool CanAllowForTime => GrantDurations.Count > 0;

    /// <summary>
    /// The call asks every time, whatever the user allowed before: an admin's "Ask first" rule covers it (<see cref="Reason"/>
    /// is the admin's message), or the agent's contract says <c>always</c> for the tool.
    /// </summary>
    public bool RequiredByRule { get; init; }

    /// <summary>
    /// The tool reaches outside the organisation (a web search, opening a page; <see cref="AgentTool.OpenWorld"/>): what it
    /// is given goes to another site. The card says so instead of what its class means. True when the tool's own mark or the
    /// gateway's says so; below Auto such a call asks, and is offered for this chat at most (no "always", no time grant).
    /// </summary>
    public bool OpenWorld { get; init; }

    /// <summary>
    /// What the call acts on, as the tool describes it (<see cref="AgentTool.Describe"/>; <c>button "Send" on
    /// mail.example.com</c>), one line of at most 300 characters: the card shows it, so the user sees what they allow,
    /// not only the arguments. Null for a tool that does not say.
    /// </summary>
    public string? Target { get; init; }

    /// <summary>
    /// Where the call really acts, when the gateway said a stretch of work covers it but a link, a junction or a mount point
    /// on this device leads out of the grant's places (the second line resolves paths, sdk/38 §6): the card says where it
    /// leads, so the user sees why it asks. Null otherwise.
    /// </summary>
    public string? LeadsOutside { get; init; }
}

/// <summary>What the user decided.</summary>
public sealed record ApprovalDecision
{
    public bool Approved { get; init; }

    /// <summary>
    /// Approve this tool for the rest of this session, in memory: not when the session is opened again. Taken only
    /// where the request offers it (<see cref="ApprovalRequest.CanAllowForSession"/>); otherwise it approves this call only.
    /// </summary>
    public bool ForSession { get; init; }

    /// <summary>
    /// Approve this tool on this device until the approvals are reset (<see cref="FadenstackAgent.ResetApprovalsAsync"/>).
    /// Taken only where the request offers it (<see cref="ApprovalRequest.CanAllowAlways"/>); otherwise it approves
    /// this call only.
    /// </summary>
    public bool Always { get; init; }

    /// <summary>
    /// Approve this call, and the tool for this long on this device, held by the server (a grant for a time). Taken only
    /// for a duration the request offers (<see cref="ApprovalRequest.GrantDurations"/>); when the server does not
    /// confirm the grant, this call alone is approved.
    /// </summary>
    public TimeSpan? ForTime { get; init; }

    public string? Reason { get; init; }

    public static ApprovalDecision Approve() => new() { Approved = true };

    public static ApprovalDecision ApproveForSession() => new() { Approved = true, ForSession = true };

    public static ApprovalDecision ApproveAlways() => new() { Approved = true, Always = true };

    public static ApprovalDecision ApproveFor(TimeSpan duration) => new() { Approved = true, ForTime = duration };

    public static ApprovalDecision Deny(string? reason = null) => new() { Approved = false, Reason = reason };

    /// <summary>The longest reason for declining that reaches the model and the transcript, in characters (sdk/51 F08 §3).</summary>
    public const int MaxReasonChars = 500;

    /// <summary>
    /// The person's reason for declining as the model and the transcript get it: control characters and the characters that hide
    /// text (<see cref="UntrustedContent.IsHidden"/>) out, line breaks kept, trimmed, cut to <see cref="MaxReasonChars"/>; null when
    /// nothing is left.
    /// </summary>
    public static string? CleanReason(string? reason)
    {
        if (reason is null)
        {
            return null;
        }
        var kept = new System.Text.StringBuilder(Math.Min(reason.Length, MaxReasonChars));
        foreach (var c in UntrustedContent.RemoveHidden(reason))
        {
            if (c == '\n' || !char.IsControl(c))
            {
                kept.Append(c);
            }
        }
        var text = kept.ToString().Trim();
        if (text.Length > MaxReasonChars)
        {
            var keep = MaxReasonChars;
            if (char.IsHighSurrogate(text[keep - 1]))
            {
                keep--;
            }
            text = text.Substring(0, keep);
        }
        return text.Length == 0 ? null : text;
    }
}

/// <summary>
/// Whether the agent asks (<see cref="Ask"/>, the default) or runs its sessions in Bypass where the server offers it
/// (<see cref="Bypass"/>). Set in the app's code (<see cref="AgentBuilder.UsePermissionMode"/>), never by a user.
/// </summary>
public enum PermissionMode
{
    /// <summary>Calls the tool mode asks about wait for the user.</summary>
    Ask = 0,

    /// <summary>
    /// Before each turn of a session in Ask or above, the SDK makes the conversation's Bypass grant without a card, where
    /// the server offers Bypass (<see cref="FadenstackAgent.BypassOffered"/>; sdk/40 A3): what the mode would ask about
    /// then runs, destructive and unclassified calls too, and the server records every call as it does for a person's
    /// Bypass (L-58). An admin's "Ask first" rule and a tool that asks every time still ask; Read only and Off stay as
    /// they are. Where the server does not offer it, every call still asks. For development and trusted automation.
    /// </summary>
    Bypass,
}

/// <summary>What let a call that needed approval through: the transcript's and the server's <c>scope</c>.</summary>
public static class ApprovalScopes
{
    /// <summary>The user approved this call.</summary>
    public const string Once = "once";

    /// <summary>The user approved the tool for this chat.</summary>
    public const string Chat = "chat";

    /// <summary>The user approved the tool always, on this device.</summary>
    public const string Always = "always";

    /// <summary>The agent runs in <see cref="PermissionMode.Bypass"/>.</summary>
    public const string Bypass = "bypass";

    /// <summary>A grant the server holds let it through: for a time, or a stretch of work.</summary>
    public const string Grant = "grant";
}

/// <summary>Shows the prompt (a dialog, a card in the chat) and returns what the user decided.</summary>
public interface IApprovalHandler
{
    Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken);
}

/// <summary>Nobody to ask: every call that needs approval is declined. The default.</summary>
public sealed class DenyAllApprovals : IApprovalHandler
{
    public static DenyAllApprovals Instance { get; } = new();

    public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(ApprovalDecision.Deny("Nobody is here to approve it."));
}

internal sealed class DelegateApprovals : IApprovalHandler
{
    private readonly Func<ApprovalRequest, CancellationToken, Task<ApprovalDecision>> _ask;

    public DelegateApprovals(Func<ApprovalRequest, CancellationToken, Task<ApprovalDecision>> ask) => _ask = ask;

    public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
        _ask(request, cancellationToken);
}
