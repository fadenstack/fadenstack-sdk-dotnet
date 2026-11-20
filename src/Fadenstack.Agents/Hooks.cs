using Fadenstack.Tools;
using Microsoft.Extensions.AI;

namespace Fadenstack.Agents;

/// <summary>How a hooked call ended.</summary>
public enum HookOutcome
{
    /// <summary>The call ran and returned.</summary>
    Ok,

    /// <summary>The call failed.</summary>
    Error,

    /// <summary>The call was refused: by the policy, the user, a hook, or (for a model call) a governance block.</summary>
    Denied,

    /// <summary>The turn was stopped while the call ran.</summary>
    Cancelled,
}

/// <summary>What the agent's policy decided about a tool call, before a hook is asked: the hook can only make it stricter.</summary>
public enum ToolPolicyDecision
{
    /// <summary>The policy runs the call without asking the user (a grant or an earlier "allow" may still apply as before).</summary>
    Runs,

    /// <summary>The policy asks the user first (the approval card).</summary>
    Asks,

    /// <summary>The policy refuses the call. A hook is told, and cannot change it.</summary>
    Refused,
}

/// <summary>
/// The hook API of the agent (sdk/51 F07): code of the app that watches the agent's model calls and tool calls, and may make a tool
/// call stricter. Add hooks with <see cref="AgentBuilder.AddHooks"/>. Derive from <see cref="AgentHooks"/> to override only
/// the points you need.
/// <para>
/// <b>The rule that keeps the floor</b> (OWASP ASVS 5.0 V8, authorization enforced in a trusted layer): <see cref="BeforeToolCallAsync"/> runs
/// after the policy has decided. Its answer, <see cref="ToolHookVerdict"/>, can only be to go on as the policy decided, to
/// ask (the approval card shows for this very call, in every mode, and nothing standing answers it: <see cref="ToolHookVerdict.Ask"/>),
/// or to deny (the call is refused, and the model is told). There is no answer that approves a call the policy asks about or
/// refuses, and nothing in what a hook is given can be set: a hook cannot lower or change a tool's class.
/// </para>
/// <para>
/// Order: before-hooks run in ascending <c>order</c> (then in the order they were added), after-hooks in the reverse order.
/// A hook that throws never breaks the run: the SDK logs it (event 2060: the hook's type name and the exception's type, never
/// its message) and goes on as if the hook had said "go on" (V16 logging: names, never content).
/// </para>
/// </summary>
public interface IAgentHooks
{
    /// <summary>Before each model call of a turn.</summary>
    Task BeforeModelCallAsync(ModelCallContext context, CancellationToken cancellationToken);

    /// <summary>After each model call of a turn, however it ended.</summary>
    Task AfterModelCallAsync(ModelCallResult result, CancellationToken cancellationToken);

    /// <summary>Before a tool call runs, after the policy decided (see <see cref="ToolCallContext.Decision"/>).</summary>
    Task<ToolHookVerdict> BeforeToolCallAsync(ToolCallContext context, CancellationToken cancellationToken);

    /// <summary>After a tool call, however it ended (also when the policy or a hook refused it).</summary>
    Task AfterToolCallAsync(ToolCallResult result, CancellationToken cancellationToken);
}

/// <summary>How the approval card of a call the hooks saw ended (<see cref="ToolApprovalResult.Outcome"/>).</summary>
public enum ApprovalOutcome
{
    /// <summary>The person allowed the call (<see cref="ToolApprovalResult.Scope"/> says how far). Only this lets the call go on.</summary>
    Allowed,

    /// <summary>The person declined the call, or the SDK's own handler did because the app set none (headless).</summary>
    Denied,

    /// <summary>Nobody answered in time.</summary>
    TimedOut,

    /// <summary>The asking ended without an answer: the turn was stopped while the card was open, or the app's approval handler failed.</summary>
    Cancelled,
}

/// <summary>
/// The hook API's points around the approval card (0.3.1): a hook learns when the person is asked about a call the hooks saw, and how
/// they answered, with the call's <see cref="ToolApprovalContext.SessionId"/> and <see cref="ToolApprovalContext.CallId"/>, so it knows
/// which call a card is for (a tool's <see cref="AgentTool.Describe"/> gets the arguments alone). <see cref="AgentHooks"/> implements it
/// (doing nothing); a hook that implements <see cref="IAgentHooks"/> directly adds this interface to be told.
/// <para>
/// <b>Order.</b> A call that asks goes: <see cref="IAgentHooks.BeforeToolCallAsync"/>, the tool's <see cref="AgentTool.Describe"/>,
/// <see cref="ApprovalRequestedAsync"/>, the approval handler (the card), <see cref="ApprovalDecidedAsync"/>, the tool (only when the
/// outcome is <see cref="ApprovalOutcome.Allowed"/>), <see cref="IAgentHooks.AfterToolCallAsync"/>. <see cref="ApprovalRequestedAsync"/>
/// runs in the before-hooks' order, <see cref="ApprovalDecidedAsync"/> in the after-hooks' order. Every
/// <see cref="ApprovalRequestedAsync"/> is followed by exactly one <see cref="ApprovalDecidedAsync"/>; a turn stopped meanwhile ends it
/// <see cref="ApprovalOutcome.Cancelled"/> (the cancellation token is then already cancelled). A hook is told how a card ended only if
/// it was told of the card: a turn stopped while the hooks are being told of it leaves the hooks not yet told without either.
/// </para>
/// <para>
/// <b>When.</b> Only when the person is asked about a call the hooks saw: a call that runs unasked, or that a standing approval or a
/// grant answers, gets neither; a hook's <see cref="ToolHookVerdict.Ask"/> always gets both. A call the gateway holds for the person (a
/// gateway tool) and a person's own command are not hooked.
/// </para>
/// <para>
/// <b>They only watch</b> (OWASP ASVS 5.0 V8). Nothing they return is read. One that throws is logged (event 2060: the hook's type name
/// and the exception's type, never its message) and changes nothing: the person's answer stands, a call they did not allow does not
/// run, and the run goes on.
/// </para>
/// </summary>
public interface IAgentApprovalHooks
{
    /// <summary>The person is about to be asked about a call the hooks saw (after <see cref="AgentTool.Describe"/>, before the approval handler).</summary>
    Task ApprovalRequestedAsync(ToolApprovalContext context, CancellationToken cancellationToken);

    /// <summary>The card of a call the hooks saw was decided, before the tool runs (or does not).</summary>
    Task ApprovalDecidedAsync(ToolApprovalResult result, CancellationToken cancellationToken);
}

/// <summary>An <see cref="IAgentHooks"/> (and <see cref="IAgentApprovalHooks"/>) that does nothing at every point: override what you need.</summary>
public class AgentHooks : IAgentHooks, IAgentApprovalHooks
{
    /// <inheritdoc />
    public virtual Task BeforeModelCallAsync(ModelCallContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public virtual Task AfterModelCallAsync(ModelCallResult result, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public virtual Task<ToolHookVerdict> BeforeToolCallAsync(ToolCallContext context, CancellationToken cancellationToken) =>
        Task.FromResult(ToolHookVerdict.Continue);

    /// <inheritdoc />
    public virtual Task AfterToolCallAsync(ToolCallResult result, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public virtual Task ApprovalRequestedAsync(ToolApprovalContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public virtual Task ApprovalDecidedAsync(ToolApprovalResult result, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>What a hook sees before a model call. No prompt text unless the app offers content logging (<see cref="AgentBuilder.UseHookContent"/>) and the person switched it on for a time (<see cref="FadenstackAgent.StartContentLogging"/>).</summary>
public sealed class ModelCallContext
{
    internal ModelCallContext(string agentName, string sessionId, string turnId, int round, string? model, int messageCount, int toolCount,
        IReadOnlyList<ChatMessage>? messages)
    {
        AgentName = agentName;
        SessionId = sessionId;
        TurnId = turnId;
        Round = round;
        Model = model;
        MessageCount = messageCount;
        ToolCount = toolCount;
        Messages = messages;
    }

    /// <summary>The agent's name (its slug).</summary>
    public string AgentName { get; }

    /// <summary>The session (conversation) the call belongs to.</summary>
    public string SessionId { get; }

    /// <summary>The turn the call belongs to.</summary>
    public string TurnId { get; }

    /// <summary>Which model call of the turn this is, from 1.</summary>
    public int Round { get; }

    /// <summary>The model's name as the agent's profile gives it, or null when the profile does not say.</summary>
    public string? Model { get; }

    /// <summary>How many messages go to the model.</summary>
    public int MessageCount { get; }

    /// <summary>How many tools the model is offered.</summary>
    public int ToolCount { get; }

    /// <summary>The messages, only when the app asked for content; otherwise null.</summary>
    public IReadOnlyList<ChatMessage>? Messages { get; }
}

/// <summary>What a hook sees after a model call. No answer text unless the app offers content logging (<see cref="AgentBuilder.UseHookContent"/>) and the person switched it on for a time (<see cref="FadenstackAgent.StartContentLogging"/>).</summary>
public sealed class ModelCallResult
{
    internal ModelCallResult(string agentName, string sessionId, string turnId, int round, string? model, HookOutcome outcome, TimeSpan duration,
        long? inputTokens, long? outputTokens, int toolCallCount, string? text)
    {
        AgentName = agentName;
        SessionId = sessionId;
        TurnId = turnId;
        Round = round;
        Model = model;
        Outcome = outcome;
        Duration = duration;
        InputTokens = inputTokens;
        OutputTokens = outputTokens;
        ToolCallCount = toolCallCount;
        Text = text;
    }

    /// <summary>The agent's name (its slug).</summary>
    public string AgentName { get; }

    /// <summary>The session the call belongs to.</summary>
    public string SessionId { get; }

    /// <summary>The turn the call belongs to.</summary>
    public string TurnId { get; }

    /// <summary>Which model call of the turn this was, from 1.</summary>
    public int Round { get; }

    /// <summary>The model's name as the agent's profile gives it, or null.</summary>
    public string? Model { get; }

    /// <summary>How the call ended.</summary>
    public HookOutcome Outcome { get; }

    /// <summary>How long the call took.</summary>
    public TimeSpan Duration { get; }

    /// <summary>Tokens sent, when the model said; otherwise null.</summary>
    public long? InputTokens { get; }

    /// <summary>Tokens received, when the model said; otherwise null.</summary>
    public long? OutputTokens { get; }

    /// <summary>How many tool calls the model asked for.</summary>
    public int ToolCallCount { get; }

    /// <summary>The answer text, only when the app asked for content; otherwise null.</summary>
    public string? Text { get; }
}

/// <summary>
/// What a hook sees before a tool call, after the policy decided. Everything here is read-only: a hook cannot change the tool,
/// its class or the policy's decision (V8).
/// </summary>
public sealed class ToolCallContext
{
    internal ToolCallContext(string agentName, string sessionId, string turnId, string toolName, string source, string? server,
        ToolClass toolClass, string callId, IReadOnlyDictionary<string, object?> arguments, string argumentsSha256, ToolPolicyDecision decision)
    {
        AgentName = agentName;
        SessionId = sessionId;
        TurnId = turnId;
        ToolName = toolName;
        Source = source;
        Server = server;
        Class = toolClass;
        CallId = callId;
        Arguments = arguments;
        ArgumentsSha256 = argumentsSha256;
        Decision = decision;
    }

    /// <summary>The agent's name (its slug).</summary>
    public string AgentName { get; }

    /// <summary>The session the call belongs to.</summary>
    public string SessionId { get; }

    /// <summary>The turn the call belongs to.</summary>
    public string TurnId { get; }

    /// <summary>The tool's name.</summary>
    public string ToolName { get; }

    /// <summary>Where the tool comes from: <c>host</c> (the app's own), <c>mcp</c>, <c>gateway</c>, <c>skills</c> and so on.</summary>
    public string Source { get; }

    /// <summary>The server the tool belongs to (a local MCP server's name), or null.</summary>
    public string? Server { get; }

    /// <summary>The tool's class, as the policy sees it (the stricter of the tool's own and the gateway's). A copy: it cannot be set.</summary>
    public ToolClass Class { get; }

    /// <summary>The call's id.</summary>
    public string CallId { get; }

    /// <summary>The arguments the model gave (a copy). For a tool of the app's own (<c>host</c>) they are the app's; others' may hold the person's content.</summary>
    public IReadOnlyDictionary<string, object?> Arguments { get; }

    /// <summary>
    /// The SHA-256 (lower-case hex) of the call's arguments as the model sent them: the same value as the approval card's
    /// <see cref="ApprovalRequest.ArgumentsSha256"/> and the record of tool calls on the device, in the approval card's points (<see cref="ToolApprovalContext.ArgumentsSha256"/>), so a hook can tie what it
    /// looked at to the card and to the record. A hash, not the arguments (0.3.1).
    /// </summary>
    public string ArgumentsSha256 { get; }

    /// <summary>What the policy decided: runs, asks, or refused.</summary>
    public ToolPolicyDecision Decision { get; }
}

/// <summary>What a hook sees after a tool call.</summary>
public sealed class ToolCallResult
{
    internal ToolCallResult(string agentName, string sessionId, string turnId, string toolName, string source, string? server,
        ToolClass toolClass, string callId, ToolPolicyDecision decision, HookOutcome outcome, TimeSpan duration, string? resultText)
    {
        AgentName = agentName;
        SessionId = sessionId;
        TurnId = turnId;
        ToolName = toolName;
        Source = source;
        Server = server;
        Class = toolClass;
        CallId = callId;
        Decision = decision;
        Outcome = outcome;
        Duration = duration;
        ResultText = resultText;
    }

    /// <summary>The agent's name (its slug).</summary>
    public string AgentName { get; }

    /// <summary>The session the call belongs to.</summary>
    public string SessionId { get; }

    /// <summary>The turn the call belongs to.</summary>
    public string TurnId { get; }

    /// <summary>The tool's name.</summary>
    public string ToolName { get; }

    /// <summary>Where the tool comes from (<c>host</c>, <c>mcp</c>, <c>gateway</c>, ...).</summary>
    public string Source { get; }

    /// <summary>The server the tool belongs to, or null.</summary>
    public string? Server { get; }

    /// <summary>The tool's class.</summary>
    public ToolClass Class { get; }

    /// <summary>The call's id.</summary>
    public string CallId { get; }

    /// <summary>What the policy decided before the call.</summary>
    public ToolPolicyDecision Decision { get; }

    /// <summary>How the call ended.</summary>
    public HookOutcome Outcome { get; }

    /// <summary>How long the tool ran, not counting the time the user took to answer an approval card.</summary>
    public TimeSpan Duration { get; }

    /// <summary>The result text, only for the app's own (<c>host</c>) tools; null for every other source.</summary>
    public string? ResultText { get; }
}

/// <summary>
/// What a hook sees when the person is about to be asked about a call the hooks saw (<see cref="IAgentApprovalHooks.ApprovalRequestedAsync"/>):
/// the call's ids, so it knows which call the card is for, and its arguments' hash, but nothing of the call's content (no arguments,
/// no target, no reason).
/// Read-only.
/// </summary>
public class ToolApprovalContext
{
    internal ToolApprovalContext(string agentName, string sessionId, string turnId, string toolName, string source, string? server,
        ToolClass toolClass, string callId, string argumentsSha256, bool askedByHook)
    {
        AgentName = agentName;
        SessionId = sessionId;
        TurnId = turnId;
        ToolName = toolName;
        Source = source;
        Server = server;
        Class = toolClass;
        CallId = callId;
        ArgumentsSha256 = argumentsSha256;
        AskedByHook = askedByHook;
    }

    /// <summary>The agent's name (its slug).</summary>
    public string AgentName { get; }

    /// <summary>The session (conversation) the call belongs to. A call's id is unique only within its session: use both.</summary>
    public string SessionId { get; }

    /// <summary>The turn the call belongs to.</summary>
    public string TurnId { get; }

    /// <summary>The tool's name.</summary>
    public string ToolName { get; }

    /// <summary>Where the tool comes from (<c>host</c>, <c>mcp</c>, <c>skills</c>, ...).</summary>
    public string Source { get; }

    /// <summary>The server the tool belongs to, or null.</summary>
    public string? Server { get; }

    /// <summary>The tool's class, as the card shows it.</summary>
    public ToolClass Class { get; }

    /// <summary>The call's id: the one the hooks saw in <see cref="IAgentHooks.BeforeToolCallAsync"/> (<see cref="ToolCallContext.CallId"/>).</summary>
    public string CallId { get; }

    /// <summary>
    /// The SHA-256 (lower-case hex) of the call's arguments as the model sent them: the same value as the approval card's
    /// <see cref="ApprovalRequest.ArgumentsSha256"/> and the record of tool calls on the device, in <see cref="IAgentHooks.BeforeToolCallAsync"/> (<see cref="ToolCallContext.ArgumentsSha256"/>), so a hook can tie what it
    /// looked at to the card and to the record. A hash, not the arguments (0.3.1).
    /// </summary>
    public string ArgumentsSha256 { get; }

    /// <summary>A hook asked for this card (<see cref="ToolHookVerdict.Ask"/>): it offers allow once and deny only, and carries the hook's reason.</summary>
    public bool AskedByHook { get; }
}

/// <summary>What a hook sees when the card of a call the hooks saw was decided (<see cref="IAgentApprovalHooks.ApprovalDecidedAsync"/>). Read-only.</summary>
public sealed class ToolApprovalResult : ToolApprovalContext
{
    internal ToolApprovalResult(ToolApprovalContext context, ApprovalOutcome outcome, string? scope)
        : base(context.AgentName, context.SessionId, context.TurnId, context.ToolName, context.Source, context.Server, context.Class,
            context.CallId, context.ArgumentsSha256, context.AskedByHook)
    {
        Outcome = outcome;
        Scope = scope;
    }

    /// <summary>How the card ended. Only <see cref="ApprovalOutcome.Allowed"/> lets the call go on.</summary>
    public ApprovalOutcome Outcome { get; }

    /// <summary>
    /// For an allowed call, what the person allowed (<see cref="ApprovalScopes"/>: <c>once</c>, <c>chat</c>, <c>always</c>, <c>grant</c>
    /// for a time); null otherwise. A card a hook asked for allows <c>once</c> only.
    /// </summary>
    public string? Scope { get; }
}

/// <summary>
/// A hook's answer before a tool call. It can only go on, ask, or deny; there is no way to approve (V8: a hook may make a call
/// stricter, never looser). Optionally it carries short notes for the transcript.
/// </summary>
public sealed class ToolHookVerdict
{
    /// <summary>The most characters of a deny reason the model is told.</summary>
    public const int MaxReasonLength = 500;

    /// <summary>The most notes a call keeps (all hooks together).</summary>
    public const int MaxNotes = 8;

    /// <summary>The most characters of a note's key.</summary>
    public const int MaxNoteKeyLength = 64;

    /// <summary>The most characters of a note's value.</summary>
    public const int MaxNoteValueLength = 200;

    internal enum Kinds
    {
        Continue,
        Ask,
        Deny,
    }

    private ToolHookVerdict(Kinds kind, string? reason, IReadOnlyList<KeyValuePair<string, string>> notes)
    {
        Kind = kind;
        Reason = reason;
        Notes = notes;
    }

    internal Kinds Kind { get; }

    internal string? Reason { get; }

    internal IReadOnlyList<KeyValuePair<string, string>> Notes { get; }

    /// <summary>Go on as the policy decided.</summary>
    public static ToolHookVerdict Continue { get; } = new(Kinds.Continue, null, Array.Empty<KeyValuePair<string, string>>());

    /// <summary>
    /// Ask the person about this very call, in every tool mode: the approval card shows with <paramref name="reason"/> (cut to 500
    /// characters) and offers allow once and deny only. Nothing standing answers it: no "allow for this chat", no "always", no grant
    /// for a time, a stretch of work or Bypass, and a delegation's caller is told it asks every time. Without an approval handler
    /// (headless) the call is declined. Since 0.3.1: before, a call the policy already asked about was asked as before, so a
    /// standing approval or a grant could answer it without a card.
    /// </summary>
    public static ToolHookVerdict Ask(string? reason = null) => new(Kinds.Ask, Cut(reason, MaxReasonLength), Array.Empty<KeyValuePair<string, string>>());

    /// <summary>Refuse the call. <paramref name="reason"/> (cut to 500 characters) reaches the model as a declined call.</summary>
    public static ToolHookVerdict Deny(string reason) =>
        new(Kinds.Deny, Cut(string.IsNullOrWhiteSpace(reason) ? "declined by the app" : reason, MaxReasonLength), Array.Empty<KeyValuePair<string, string>>());

    /// <summary>
    /// The same answer with a note added: a short key and value kept in the transcript's entry of this call, never sent to the
    /// server. A call keeps at most <see cref="MaxNotes"/> notes; keys and values are cut to <see cref="MaxNoteKeyLength"/> and <see cref="MaxNoteValueLength"/> characters.
    /// </summary>
    public ToolHookVerdict WithNote(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("A note needs a key.", nameof(key));
        }
        var notes = new List<KeyValuePair<string, string>>(Notes)
        {
            new(Cut(key.Trim(), MaxNoteKeyLength)!, Cut(value ?? "", MaxNoteValueLength)!),
        };
        return new ToolHookVerdict(Kind, Reason, notes);
    }

    internal static string? Cut(string? text, int max)
    {
        if (text is null || text.Length <= max)
        {
            return text;
        }
        var length = max;
        if (char.IsHighSurrogate(text[length - 1]))
        {
            length--; // never half a pair
        }
        return text.Substring(0, length);
    }
}
