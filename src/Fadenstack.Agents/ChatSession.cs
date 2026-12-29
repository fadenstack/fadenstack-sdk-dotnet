using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Fadenstack.Agents.Audit;
using Fadenstack.Agents.Sessions;
using Fadenstack.Chat;
using Fadenstack.Governance;
using Fadenstack.Http;
using Fadenstack.Models;
using Fadenstack.Tools;
using Microsoft.Extensions.AI;

namespace Fadenstack.Agents;

/// <summary>
/// One conversation with the agent, kept on this device (06). A turn sends the history the session rule
/// allows, streams the answer, runs the agent's tools under the session's tool mode -- asking the user where
/// the mode says so -- and ends with a typed outcome. Refusals are outcomes; the session goes on.
/// </summary>
public sealed class ChatSession
{
    private readonly FadenstackAgent _agent;
    private readonly List<TranscriptEntry> _entries;
    // What the person allowed for this chat, by the tool's name, source and server (sdk/51 F08 §4): a new MCP server bringing a
    // tool of the same name is asked about on its own.
    private readonly HashSet<(string Tool, string Source, string? Server)> _approvedForSession = new();
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly ContextBuilder _context;

    /// <summary>The share of the history budget this session uses: 1, or 0.75 once the model refused a request as too long (rc.4).</summary>
    internal double _contextFactor = 1;

    /// <summary>The server's governance took <c>read_result</c> out of a request of this session (<c>faden.tool_denied</c>): no read-back texts from then on.</summary>
    internal bool _readBackDenied;

    /// <summary>
    /// Tools the server's governance took out of this session's offer (a <c>faden.tool_denied</c> with no call): the person hears of
    /// each once per session, not in every round.
    /// </summary>
    internal readonly HashSet<string> _screenedTools = new(StringComparer.Ordinal);

    /// <summary>
    /// The last request of this session that reached the transport carried <c>read_result</c> past every stage (rc.4, the Nextcloud kit's
    /// finding): only then does the history shorten earlier results to previews and point to it. False until one did.
    /// </summary>
    internal bool _readBackReached;

    // What the history last left out (said once per change), and whether the fixed parts' size was warned about.
    private (int Dropped, int Cut, int Stubbed, bool Retried) _trimmed;
    private bool _fixedPartsWarned;

    /// <summary>
    /// Tells the app what a request's history left out, when that changed (<see cref="ContextTrimmed"/>: counts only), and logs once
    /// when the instructions and tool definitions take more than 30% of the window: then little is left for the chat.
    /// </summary>
    internal void Trimmed(ContextBuild built, ContextBudget budget, string turnId, Action<AgentEvent> emit)
    {
        if (budget.Window is { } window && !_fixedPartsWarned && budget.InstructionsTokens + (long)budget.ToolTokens > window * 0.3)
        {
            _fixedPartsWarned = true;
            Log.FixedPartsLarge(Agent.Logger, budget.InstructionsTokens + budget.ToolTokens, window);
        }
        var now = (built.TurnsDropped, built.ResultsCut, built.ResultsStubbed, budget.Factor < 1);
        if (now == _trimmed)
        {
            return;
        }
        _trimmed = now;
        emit(new ContextTrimmed(built.TurnsDropped, built.ResultsCut, now.Item4) { ResultsStubbed = built.ResultsStubbed });
    }
    private ReasoningLevel? _reasoning;

    internal ChatSession(FadenstackAgent agent, string id, List<TranscriptEntry> entries, ToolMode toolMode)
    {
        _agent = agent;
        Id = id;
        _entries = entries;
        ToolMode = toolMode;
        _context = new ContextBuilder { TokenBudget = agent.Settings.HistoryTokens };
        _removalsAtOpen = _removalsSeen = Removals();
    }

    public string Id { get; }

    /// <summary>The agent the session belongs to.</summary>
    internal FadenstackAgent Agent => _agent;

    /// <summary>The mode the user picked for this session. New sessions start in Ask.</summary>
    public ToolMode ToolMode { get; set; }

    /// <summary>
    /// How long the model thinks on the next message. Until it is set, the agent's level (<see cref="FadenstackAgent.Reasoning"/>:
    /// the person's pick, the profile's default, the app's) -- so a new conversation starts from the person's pick. A turn
    /// that already started keeps the level it started with.
    /// </summary>
    public ReasoningLevel Reasoning
    {
        get => _reasoning is { } level && level != ReasoningLevel.Auto ? ReasoningLevels.FromEffort(_agent.EffortFor(level)) : _reasoning ?? _agent.Reasoning;
        set => _reasoning = value;
    }

    /// <summary>What a turn started now would send: the session's level, or -- while it follows the agent -- the agent's own effort.</summary>
    internal ReasoningEffort? RequestEffort => _reasoning is { } level ? _agent.EffortFor(level) : _agent.RequestEffort;

    /// <summary>
    /// Who is asked about this session's calls that need approval, instead of the agent's own handler
    /// (<see cref="AgentBuilder.UseApprovals(IApprovalHandler)"/>); null: the agent's. A session that someone else's person
    /// supervises sets it, such as a task delegated by another agent (<c>Fadenstack.Agents.Delegation.DelegationHost</c>).
    /// </summary>
    public IApprovalHandler? Approvals { get; set; }

    /// <summary>
    /// The mode turns run in: the user's pick, narrowed by the ceiling the server sets, if any. Bypass only while the
    /// server holds the conversation's Bypass grant (<see cref="StartBypassAsync"/>): no grant, no Bypass -- it is Auto
    /// (sdk/09 L-59).
    /// </summary>
    public ToolMode EffectiveToolMode
    {
        get
        {
            var mode = ToolModes.Narrowest(ToolMode, _agent.Ceiling);
            return mode == ToolMode.Bypass && (Bypass is null || Delegated) ? ToolMode.Auto : mode;
        }
    }

    /// <summary>The conversation's live Bypass grant (the marker shows its time left); null when it is not in Bypass.</summary>
    public AgentGrant? Bypass => _agent.Grants.BypassFor(Id);

    /// <summary>
    /// A task another agent handed over (<c>Fadenstack.Agents.Delegation.DelegationHost</c>): it never runs in Bypass -- not
    /// by the app's <see cref="PermissionMode.Bypass"/>, not by its host's mode, and nobody switches it on for it -- so it
    /// never makes a Bypass grant nor sends the level (sdk/09 L-58: a delegated or receiving agent does not inherit it).
    /// </summary>
    internal bool Delegated { get; set; }

    // The mode before Bypass, to go back to when it ends.
    private ToolMode? _beforeBypass;

    /// <summary>The transcript, as kept on this device.</summary>
    public IReadOnlyList<TranscriptEntry> Transcript => _entries;

    /// <summary>What the next request would carry as history.</summary>
    public IList<ChatMessage> History => _context.Build(_entries);

    /// <summary>
    /// Tools the user allowed for this chat. Kept in memory only: a session opened again asks again.
    /// </summary>
    public IReadOnlyCollection<string> ApprovedForSession
    {
        get
        {
            lock (_approvedForSession)
            {
                return _approvedForSession.Select(k => k.Tool).Distinct(StringComparer.Ordinal).ToList();
            }
        }
    }

    /// <summary>
    /// Forgets what the user allowed for this chat: every tool, or <paramref name="tool"/> only. (What they allowed
    /// always: <see cref="FadenstackAgent.ResetApprovalsAsync"/>.)
    /// </summary>
    public void ResetApprovals(string? tool = null)
    {
        lock (_approvedForSession)
        {
            if (tool is null)
            {
                _approvedForSession.Clear();
            }
            else
            {
                _approvedForSession.RemoveWhere(k => k.Tool == tool);
            }
        }
    }

    /// <summary>
    /// How many tools the person allowed for this chat (what <see cref="ResetApprovals"/> forgets), and forgets them: for "Stop everything"
    /// (<see cref="FadenstackAgent.StopAllAsync(CancellationToken)"/>). What the person allowed always stays.
    /// </summary>
    internal int EndChatApprovals()
    {
        lock (_approvedForSession)
        {
            var count = _approvedForSession.Count;
            _approvedForSession.Clear();
            return count;
        }
    }

    // The running turn's stop (the linked source of its stream), while one runs; set under _stopGate.
    private readonly object _stopGate = new();
    private CancellationTokenSource? _running;
    private volatile bool _stopRequested;

    /// <summary>Whether a turn (or a command) runs in this session now.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_stopGate)
            {
                return _running is not null;
            }
        }
    }

    /// <summary>Whether the running turn was stopped by <see cref="Stop"/> (not by the app's own token): its pending approval is answered no.</summary>
    internal bool StopRequested => _stopRequested;

    private volatile bool _stoppedForOff;

    /// <summary>Whether the running turn was stopped because the organisation turned the agent off: it ends with that sentence, not as stopped.</summary>
    internal bool StoppedForOff => _stoppedForOff;

    /// <summary>The off-switch stops the running turn: <see cref="Stop"/>, and the turn ends as <see cref="Governance.ChatOutcome.AgentDisabled"/>.</summary>
    internal bool StopForOff()
    {
        _stoppedForOff = true;
        return Stop();
    }

    /// <summary>
    /// Stops the running turn the way the chat's own Stop button does: the turn ends as stopped (its stream throws
    /// <see cref="OperationCanceledException"/>, the transcript says <c>cancelled</c>), a tool call waiting for the person's answer is
    /// answered no, and no further tool call of the turn runs. Returns whether a turn was running. TypeScript: <c>stop()</c>.
    /// </summary>
    public bool Stop()
    {
        lock (_stopGate)
        {
            if (_running is not { } running)
            {
                return false;
            }
            _stopRequested = true;
            try
            {
                running.Cancel();
            }
            catch (ObjectDisposedException)
            {
                return false; // it ended just now
            }
            return true;
        }
    }

    private volatile bool _yieldRequested;

    /// <summary>Whether the running turn was asked to end after its current step (<see cref="RequestYield"/>).</summary>
    public bool YieldRequested => _yieldRequested;

    /// <summary>
    /// Steering (sdk 0.3.7, after VS Code Copilot's "Steer with message"): asks the running turn to end after its current
    /// step, so that the person's new message can follow at once as the next turn. The model's answer and every tool call it
    /// made finish first. Nothing is cancelled, and an approval the turn waits for still needs its answer. Then the turn ends
    /// instead of asking the model again (<see cref="AgentResult.Yielded"/>). It keeps its calls and results, so the model sees
    /// what was done before the new message. A turn whose answer was already final ends as it would have. Returns false when no
    /// turn runs: send the message now. The SDK's chat view model does this for its "Steer" choice and then sends the message.
    /// </summary>
    public bool RequestYield()
    {
        lock (_stopGate)
        {
            if (_running is null)
            {
                return false;
            }
            _yieldRequested = true;
            return true;
        }
    }

    private void Running(CancellationTokenSource stop)
    {
        lock (_stopGate)
        {
            _stopRequested = false;
            _stoppedForOff = false;
            _yieldRequested = false;
            _running = stop;
        }
    }

    private void NotRunning()
    {
        lock (_stopGate)
        {
            _running = null;
            _yieldRequested = false; // a steer belongs to the turn it was asked for
        }
    }

    /// <summary>
    /// Asks the person to let the agent work alongside them in this chat (desktop 37 §5.3): read and write in
    /// <paramref name="places"/>, for a while, without asking -- never for anything destructive, unclassified, or an
    /// admin's "Ask first" rule. The card is drawn by the app's grant handler (<see cref="IGrantHandler"/>); the person
    /// may remove places and picks the time. Returns the grant the server confirmed, or null: declined, not offered
    /// (no grants on the server, the agent does not offer them, no handler), or no place left. A refusal by the server
    /// is thrown (<see cref="FadenstackApiException"/>): no answer, no grant (L-59).
    /// </summary>
    public async Task<AgentGrant?> OfferWorkAsync(IReadOnlyList<GrantPlace> places, string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var grants = _agent.Grants;
        if (_agent.Settings.Grants is not { } handler || !grants.Offers("grant") || places.Count == 0 || grants.Choices.Count == 0)
        {
            return null;
        }
        var answer = await handler.RequestGrantAsync(new GrantOffer
        {
            Places = places, Classes = grants.Settings!.GrantClasses, Durations = grants.Choices,
            Preselected = grants.Choices.Contains(AgentGrants.Preselected) ? AgentGrants.Preselected : grants.Choices.Last(),
            Reason = reason, ConversationId = Id,
        }, cancellationToken).ConfigureAwait(false);
        var kept = answer.Places.Where(p => places.Contains(p)).ToList();
        if (!answer.Allowed || kept.Count == 0)
        {
            return null;
        }
        return await grants.GrantWorkAsync(kept, Within(answer.Duration, grants.Choices), Id, answer.ShownText, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the person to extend a running grant -- <paramref name="more"/> time, and for a stretch of work the new
    /// <paramref name="places"/> -- on the same card, showing only the difference (desktop 37 §5.3). The server keeps the
    /// grant within the agent's longest grant from when it was made; past that it refuses, and a new grant needs the full
    /// card. A Bypass grant is never extended: it runs for the time its confirmation said, and more time is a new Bypass
    /// with the confirmation again (L-58). Returns the extended grant, or null when the person said no or nothing is offered.
    /// </summary>
    public async Task<AgentGrant?> OfferExtensionAsync(AgentGrant grant, TimeSpan more, IReadOnlyList<GrantPlace>? places = null,
        string? reason = null, CancellationToken cancellationToken = default)
    {
        var grants = _agent.Grants;
        if (_agent.Settings.Grants is not { } handler || !grants.Available || grant.Kind == GrantKinds.Bypass)
        {
            return null;
        }
        var added = places ?? Array.Empty<GrantPlace>();
        var answer = await handler.RequestGrantAsync(new GrantOffer
        {
            Places = added, Classes = grant.Scope.Classes ?? new List<string>(), Durations = new[] { more },
            Preselected = more, Reason = reason, Extending = grant, ConversationId = Id,
        }, cancellationToken).ConfigureAwait(false);
        if (!answer.Allowed)
        {
            return null;
        }
        var kept = answer.Places.Where(p => added.Contains(p)).ToList();
        var time = answer.Duration > TimeSpan.Zero ? (answer.Duration < more ? answer.Duration : more) : TimeSpan.Zero;
        if (time == TimeSpan.Zero && kept.Count == 0)
        {
            return null;
        }
        return await grants.ExtendAsync(grant.Id, time, kept, answer.ShownText, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the person to switch approvals off in this conversation for a while (sdk/09 §3.12, L-58): the app's grant
    /// handler draws the confirmation (<see cref="GrantOffer.Bypass"/>), which says what will no longer be asked, what
    /// still asks and what the server records, and the person picks the time -- the shortest is preselected (sdk/40
    /// A3.3) -- and may say why. Only once the server confirmed the grant does the conversation run in Bypass
    /// (<see cref="ToolMode.Bypass"/>, L-59); a refusal is thrown (<see cref="FadenstackApiException"/>). An app set to
    /// <see cref="PermissionMode.Bypass"/> chose it in its own code: no card, the longest time, recorded the same way.
    /// <paramref name="reason"/> is recorded when the person gave none on the card. Returns the grant, or null: not
    /// offered (the organisation or the agent does not allow it), no handler, or declined. Never on the model's word: no
    /// tool and no other agent can call this (L-58).
    /// </summary>
    public async Task<AgentGrant?> StartBypassAsync(string? reason = null, CancellationToken cancellationToken = default)
    {
        var grants = _agent.Grants;
        var choices = grants.BypassChoices;
        if (Delegated || !_agent.BypassOffered || choices.Count == 0)
        {
            return null;
        }
        var duration = choices[choices.Count - 1];
        string? shown = null;
        if (_agent.PermissionMode != PermissionMode.Bypass)
        {
            if (_agent.Settings.Grants is not { } handler)
            {
                return null;
            }
            var answer = await handler.RequestGrantAsync(new GrantOffer
            {
                // 30 min first, as the work card (owner, 2026-11-09); where it is not offered, the longest that is.
                Bypass = true, Durations = choices, Reason = reason,
                Preselected = choices.Contains(AgentGrants.Preselected) ? AgentGrants.Preselected : choices[choices.Count - 1],
                Evidence = grants.Settings?.Bypass?.Evidence, ConversationId = Id,
            }, cancellationToken).ConfigureAwait(false);
            if (!answer.Allowed)
            {
                return null;
            }
            (duration, shown) = (Within(answer.Duration, choices), answer.ShownText);
            if (answer.Reason?.Trim() is { Length: > 0 } own)
            {
                reason = GrantAnswer.Cut(own);
            }
        }
        else if (_agent.Settings.StepUp is null)
        {
            // Set in the app's code, but nobody can sign in again for it: no Bypass, the session runs in Auto (sdk/41).
            Trace.TraceWarning("Bypass was not switched on: the app opens no second sign-in (AgentBuilder.UseStepUpHandler).");
            RunInAutoInstead();
            return null;
        }
        // The second sign-in comes after the card's Allow, never before and never on the model's word (sdk/41).
        var grant = await grants.GrantBypassAsync(duration, Id, reason, shown, cancellationToken).ConfigureAwait(false);
        if (ToolMode != ToolMode.Bypass)
        {
            (_beforeBypass, ToolMode) = (ToolMode, ToolMode.Bypass);
        }
        return grant;
    }

    /// <summary>
    /// Ends Bypass in this conversation: its grant ends from the next call on (a call already running finishes), and the
    /// conversation goes back to the mode it had before. The marker's Stop.
    /// </summary>
    public async Task StopBypassAsync(CancellationToken cancellationToken = default)
    {
        await EndBypassGrantsAsync(cancellationToken).ConfigureAwait(false);
        if (ToolMode == ToolMode.Bypass)
        {
            ToolMode = _beforeBypass ?? ToolMode.Auto;
        }
        _beforeBypass = null;
    }

    private async Task EndBypassGrantsAsync(CancellationToken cancellationToken)
    {
        foreach (var grant in _agent.Grants.Live.Where(g => g.Kind == GrantKinds.Bypass && g.ConversationId == Id).ToList())
        {
            await _agent.Grants.RevokeAsync(grant.Id, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Before a turn: a conversation that left Bypass ends its grant (leaving Bypass ends it, L-63); an app set to
    /// <see cref="PermissionMode.Bypass"/> starts it where the server offers it, never from Read only or Off -- Bypass
    /// skips questions, it does not show what the mode hides.
    /// </summary>
    private async Task SettleBypassAsync(CancellationToken cancellationToken)
    {
        if (ToolMode != ToolMode.Bypass && Bypass is not null)
        {
            await EndBypassGrantsAsync(cancellationToken).ConfigureAwait(false);
        }
        if (!Delegated && _agent.PermissionMode == PermissionMode.Bypass && ToolMode >= ToolMode.Ask && Bypass is null && _agent.BypassOffered)
        {
            try
            {
                await StartBypassAsync("PermissionMode.Bypass", cancellationToken).ConfigureAwait(false);
            }
            catch (BypassSignInException e)
            {
                // No second sign-in, no Bypass (sdk/41): the turn runs in Auto.
                Trace.TraceWarning($"Bypass was not switched on, the turn runs in Auto: {e.Message}");
                RunInAutoInstead();
            }
        }
    }

    /// <summary>
    /// An app set to <see cref="PermissionMode.Bypass"/> that gets no Bypass (no second sign-in): its session runs in Auto
    /// instead (owner, 2026-11-09), never above the ceiling and never more than the app's own mode allows.
    /// </summary>
    private void RunInAutoInstead()
    {
        if (ToolMode is ToolMode.Ask)
        {
            ToolMode = ToolModes.Narrowest(ToolMode.Auto, _agent.Settings.DefaultMode);
        }
    }

    /// <summary>
    /// After a turn in Bypass: the calls the device ran under its grant go to the gateway, which compares them with its
    /// own records (L-61). A report that does not arrive is logged; the gateway's record stands on its own.
    /// </summary>
    private async Task ReportBypassAsync(Turn turn)
    {
        if (turn.BypassGrant is not { } grantId)
        {
            return;
        }
        try
        {
            await _agent.Grants.ReportAsync(grantId, turn.BypassRan, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Trace.TraceWarning($"The calls of a turn in Bypass could not be reported to the server: {e.Message}");
        }
    }

    /// <summary>The longest of <paramref name="choices"/> not above <paramref name="picked"/>: a card cannot widen the offer.</summary>
    private static TimeSpan Within(TimeSpan picked, IReadOnlyList<TimeSpan> choices) =>
        choices.Where(c => c <= picked).DefaultIfEmpty(choices[0]).Max();

    /// <summary>Sends a message and waits for the turn to end.</summary>
    public Task<AgentResult> SendAsync(string message, CancellationToken cancellationToken = default) =>
        SendAsync(message, Array.Empty<MessageAttachment>(), cancellationToken);

    /// <summary>Sends a message with attached context and waits for the turn to end.</summary>
    public Task<AgentResult> SendAsync(string message, IReadOnlyList<MessageAttachment> attachments,
        CancellationToken cancellationToken = default) =>
        SendAsync(message, new SendOptions { Attachments = attachments ?? Array.Empty<MessageAttachment>() }, cancellationToken);

    /// <summary>Sends a message with what goes with it (attachments, picked skills) and waits for the turn to end.</summary>
    public async Task<AgentResult> SendAsync(string message, SendOptions options, CancellationToken cancellationToken = default)
    {
        AgentResult? result = null;
        await foreach (var e in StreamAsync(message, options, cancellationToken).ConfigureAwait(false))
        {
            if (e is TurnCompleted completed)
            {
                result = completed.Result;
            }
        }
        return result!;
    }

    /// <summary>Sends a message and streams what happens. Leaving the stream early cancels the turn.</summary>
    public IAsyncEnumerable<AgentEvent> StreamAsync(string message, CancellationToken cancellationToken = default) =>
        StreamAsync(message, new SendOptions(), cancellationToken);

    /// <summary>Sends a message with attached context and streams what happens.</summary>
    public IAsyncEnumerable<AgentEvent> StreamAsync(string message, IReadOnlyList<MessageAttachment> attachments,
        CancellationToken cancellationToken = default) =>
        StreamAsync(message, new SendOptions { Attachments = attachments ?? Array.Empty<MessageAttachment>() }, cancellationToken);

    /// <summary>Sends a message with what goes with it (attachments, picked skills) and streams what happens.</summary>
    public async IAsyncEnumerable<AgentEvent> StreamAsync(string message, SendOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!await _turn.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("A turn is already running in this session.");
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Running(stop);
        var channel = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true });
        var run = RunAsync(message, options ?? new SendOptions(), channel.Writer, stop.Token);
        try
        {
            while (await channel.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (channel.Reader.TryRead(out var e))
                {
                    yield return e;
                }
            }
            await run.ConfigureAwait(false); // rethrows what ended the turn
        }
        finally
        {
            if (!run.IsCompleted)
            {
                stop.Cancel();
                try
                {
                    await run.ConfigureAwait(false);
                }
                catch
                {
                    // the reader left; the turn is recorded as cancelled
                }
            }
            NotRunning();
            _turn.Release();
        }
    }

    /// <summary>
    /// One host tool the person started (a button, a view of a module), with its result; no model request. The server checks it
    /// first (<see cref="HostToolPhase.Prepare"/>) and asks the person through the approval handler where it says so --
    /// always for this call alone, never for the chat or for good -- then checks it again right before it runs
    /// (<see cref="HostToolPhase.Dispatch"/>), and anything that changed in between stops it. A refusal, a decline or a
    /// failure is the result's <see cref="HostCommandResult.Outcome"/>; a stopped command throws. The transcript gets a
    /// <c>user.command</c> entry, which the model never sees (<see cref="Sessions.EntryTypes.UserCommand"/>). Needs a server
    /// with the route (<c>POST tools/check</c>); an older one makes the command fail, never run unchecked.
    /// </summary>
    public async Task<HostCommandResult> InvokeToolAsync(string name, IReadOnlyDictionary<string, object?>? arguments,
        HostCommandOptions? options = null, CancellationToken cancellationToken = default)
    {
        HostCommandResult? result = null;
        await foreach (var e in StreamToolAsync(name, arguments, options, cancellationToken).ConfigureAwait(false))
        {
            if (e is ToolCallCompleted completed)
            {
                result = new HostCommandResult(completed.TurnId, completed.CallId, completed.Outcome, completed.Result);
            }
        }
        return result ?? throw new InvalidOperationException("The host command did not finish.");
    }

    /// <summary>The same, streaming the events a turn has; leaving the stream early, or cancelling, also cancels a pending approval.</summary>
    public async IAsyncEnumerable<AgentEvent> StreamToolAsync(string name, IReadOnlyDictionary<string, object?>? arguments,
        HostCommandOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        options ??= new HostCommandOptions();
        HostCommands.CheckName(name);
        // A copy taken now, as strict JSON: what the person reviews is what runs, whatever the caller does with its own after.
        var copy = ParseArguments(CommandJson.Of(arguments ?? new Dictionary<string, object?>()));
        if (options.Origin == HostToolOrigin.ModelTool)
        {
            throw new ArgumentException("Invalid command origin.", nameof(options));
        }
        var label = HostCommandOptions.CheckLabel(options.Label);
        if (!await _turn.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("A turn is already running in this session.");
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Running(stop);
        var channel = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true });
        var run = RunCommandAsync(name, copy, options.Origin, label, channel.Writer, stop.Token);
        try
        {
            while (await channel.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (channel.Reader.TryRead(out var e))
                {
                    yield return e;
                }
            }
            await run.ConfigureAwait(false); // rethrows what ended the command
        }
        finally
        {
            if (!run.IsCompleted)
            {
                stop.Cancel();
                try
                {
                    await run.ConfigureAwait(false);
                }
                catch
                {
                    // the reader left; the command is recorded as cancelled
                }
            }
            NotRunning();
            _turn.Release();
        }
    }

    private static Dictionary<string, object?> ParseArguments(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
    }

    private async Task RunCommandAsync(string name, Dictionary<string, object?> arguments, HostToolOrigin origin, string? label,
        ChannelWriter<AgentEvent> writer, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Yield(); // the caller gets the stream before the first check goes out
            StartOverAfterRemoval();
            var turn = new Turn(this, Guid.NewGuid().ToString("N"), writer);
            await turn.RunCommandAsync(name, arguments, origin, label, cancellationToken).ConfigureAwait(false);
            writer.TryComplete();
        }
        catch (Exception e)
        {
            writer.TryComplete(e);
            throw;
        }
        finally
        {
            await _agent.Reporter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Reports the session's counts (never content) and sends what is left to report.</summary>
    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        _agent.Reporter.Add(new SessionStatsEvent
        {
            ConversationId = Id,
            Turns = _entries.Count(e => e.Type == EntryTypes.TurnEnd),
            Compactions = _entries.Count(e => e.Type == EntryTypes.Compaction),
        });
        await _agent.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal Task WriteStartAsync(CancellationToken cancellationToken) =>
        AppendAsync(EntryTypes.SessionStart, null, new
        {
            agent = _agent.Slug,
            agent_version = _agent.Profile.Version,
            tool_mode = ToolMode.ToWire(),
        });

    /// <summary>
    /// The mode a session's transcript last ran in, never Bypass -- a switch-on never comes back from the transcript (sdk/09
    /// L-58): the mode it had before Bypass, else none. A conversation whose Bypass grant still lives opens in Bypass all the
    /// same (<see cref="FadenstackAgent.OpenSessionAsync"/>; owner, 2026-11-09: parallel chats never break).
    /// </summary>
    internal static ToolMode? LastMode(IReadOnlyList<TranscriptEntry> entries)
    {
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i].Type is EntryTypes.TurnStart or EntryTypes.SessionStart
                && ToolModes.ParseMode(ChatWire.Str(entries[i].Data, "tool_mode")) is { } mode && mode != ToolMode.Bypass)
            {
                return mode;
            }
        }
        return null;
    }

    /// <summary>A session opened again in Bypass (its grant lives): the mode to go back to when it ends.</summary>
    internal void Reopened(ToolMode? before)
    {
        if (ToolMode == ToolMode.Bypass)
        {
            _beforeBypass = before;
        }
    }

    /// <summary>
    /// The note the round after the last is asked with (sdk 0.3.1, doc 55 S-A): no tools, a short account. It asks for no claim that the
    /// results above do not show.
    /// </summary>
    internal static string RoundLimitNote(int rounds) =>
        $"[Note from the app, not from the person: this turn has reached its limit of {rounds} rounds of tool calls, and no more tools can be called. "
        + "Tell the person briefly what you did, what worked, what failed and what is left to do. Say that something was done only where a tool result above shows it.]";

    /// <summary>
    /// The line a failed call's result gets once the same tool has failed with the same arguments twice or more in the turn (sdk 0.3.1,
    /// doc 55 S-B): the model sent the identical failing call up to seven times.
    /// </summary>
    internal static string RepeatedFailureNote(int failures) =>
        $"[Note from the app: this call has now failed {failures} times with the same arguments. Change the arguments or the approach; do not send it again unchanged.]";

    /// <summary>
    /// What the model is told in the first request after a Bypass of its conversation ended (owner, 2026-11-09): it may say
    /// so; it can never switch Bypass on -- only the person can, in the app (sdk/09 L-58).
    /// </summary>
    internal const string BypassEndedNote =
        "Bypass has ended in this conversation: tools ask for the person's approval again, as the conversation's mode says. " +
        "You cannot switch Bypass on, and no tool does; only the person can, in the app.";

    /// <summary>Whether the last turn of the transcript ran in Bypass (its <c>effective_tool_mode</c>).</summary>
    private bool LastTurnRanInBypass()
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Type == EntryTypes.TurnStart)
            {
                return ToolModes.ParseMode(ChatWire.Str(_entries[i].Data, "effective_tool_mode")) == ToolMode.Bypass;
            }
        }
        return false;
    }

    private async Task RunAsync(string message, SendOptions options, ChannelWriter<AgentEvent> writer,
        CancellationToken cancellationToken)
    {
        Turn? turn = null;
        try
        {
            await Task.Yield(); // the caller gets the stream before the first request goes out
            await SettleBypassAsync(cancellationToken).ConfigureAwait(false);
            StartOverAfterRemoval();
            turn = new Turn(this, Guid.NewGuid().ToString("N"), writer);
            await turn.RunAsync(message, options.Attachments ?? Array.Empty<MessageAttachment>(), options.Skills ?? Array.Empty<PickedSkill>(),
                cancellationToken).ConfigureAwait(false);
            writer.TryComplete();
        }
        catch (Exception e)
        {
            writer.TryComplete(e);
            throw;
        }
        finally
        {
            if (turn is not null)
            {
                await ReportBypassAsync(turn).ConfigureAwait(false);
            }
            await _agent.Reporter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>An entry a module writes outside a turn's own flow (the mark on a copy): into the transcript, in the turn it names.</summary>
    internal Task RecordAsync(string type, string? turnId, object data) => AppendAsync(type, turnId, data);

    // How often the person's chats had been removed when this chat was opened, when it last started over, and when each turn since then began
    // (ChatRemovals).
    private readonly int _removalsAtOpen;
    private int _removalsSeen;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _removalsAtTurn = new(StringComparer.Ordinal);

    private int Removals() => ChatRemovals.Count(_agent.ChatsFolder, _agent.Slug);

    /// <summary>
    /// After "Remove my data" took the chat, its next turn starts it over: what was removed does not go to the model again, "for this chat" is
    /// forgotten, and what is kept from here on is a chat of its own (GDPR Art. 17).
    /// </summary>
    private void StartOverAfterRemoval()
    {
        var removals = Removals();
        if (removals == _removalsSeen)
        {
            return;
        }
        _removalsSeen = removals;
        _entries.Clear();
        lock (_approvedForSession)
        {
            _approvedForSession.Clear();
        }
    }

    private async Task AppendAsync(string type, string? turnId, object data, string? status = null)
    {
        var entry = new TranscriptEntry
        {
            ParentId = _entries.Count == 0 ? null : _entries[_entries.Count - 1].Id,
            Type = type,
            TurnId = turnId,
            Status = status,
            Data = JsonSerializer.SerializeToElement(data, FadenstackJson.Options),
        };
        // Never cancelled: a turn that was stopped is still recorded as stopped. A turn that began before "Remove my data" took the chats is
        // not recorded any more: its question and answer belong to what the person removed. Nor is an entry without a turn until the chat has
        // started over, or one for a turn from before it was opened.
        var began = turnId is null ? _removalsSeen : _removalsAtTurn.TryGetValue(turnId, out var removals) ? removals : _removalsAtOpen;
        await ChatRemovals.WriteAsync(_agent.ChatsFolder, _agent.Slug, began,
            () => _agent.SessionStore.AppendAsync(_agent.Slug, Id, entry, CancellationToken.None)).ConfigureAwait(false);
        _entries.Add(entry);
    }

    private bool ApprovedForChat(string tool, string source, string? server)
    {
        lock (_approvedForSession)
        {
            return _approvedForSession.Contains((tool, source, server));
        }
    }

    private void ApproveForChat(string tool, string source, string? server)
    {
        lock (_approvedForSession)
        {
            _approvedForSession.Add((tool, source, server));
        }
    }

    /// <summary>An admin's "Ask first" rule, unless the gateway says exactly <c>false</c>: an older gateway says nothing.</summary>
    private static bool Rule(JsonElement value) =>
        !(value.ValueKind == JsonValueKind.Object && value.TryGetProperty("rule", out var r) && r.ValueKind == JsonValueKind.False);

    /// <summary>The stricter of two classes; unclassified when either is.</summary>
    private static ToolClass Stricter(ToolClass own, ToolClass? other)
    {
        if (other is not { } o || o == own)
        {
            return own;
        }
        if (own == ToolClass.Unknown || o == ToolClass.Unknown)
        {
            return ToolClass.Unknown;
        }
        return o > own ? o : own; // Read < Write < Destructive
    }

    /// <summary>
    /// Destructive and unclassified tools ask every time: never for the chat, never always. The one exception is a kept approval of the
    /// app's own destructive tool for a call it says can be undone (<see cref="KeptDestructiveApprovals"/>), never offered on a card.
    /// </summary>
    private static bool AsksEveryTime(ToolClass toolClass) => toolClass is ToolClass.Destructive or ToolClass.Unknown;

    /// <summary>
    /// A call of the agent's own tool the gateway marked (<c>faden.approval_required</c> without an approvalId): an
    /// admin's "Ask first" rule, or the class the gateway holds for the tool, never taken looser than the tool's own; and
    /// whether the gateway holds it open-world (taken with the tool's own mark: either makes it open-world).
    /// </summary>
    private sealed record GatewayMark(bool Rule, ToolClass? ToolClass, string Message, bool OpenWorld = false);

    /// <summary>
    /// Which call of a round a word of the gateway (<c>faden.tool_denied</c>, <c>faden.approval_required</c>) is about: the
    /// call's index in the stream when the gateway gives one, else its id, else (no id) the tool's name.
    /// </summary>
    private sealed record Aim(string CallId, string ToolName, int? Index)
    {
        public static Aim From(JsonElement value) => new(ChatWire.Str(value, "toolCallId") ?? "", ChatWire.Str(value, "toolCallName") ?? "",
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty("toolCallIndex", out var i)
                && i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out var n) ? n : null);
    }

    /// <summary>A call as the model made it, with its place in the stream: the gateway may name either.</summary>
    private sealed record RoundCall(FunctionCallContent Call, string ModelId, int Index);

    /// <summary>A call of a round ready to run: under an id of its own, with what the gateway said of it.</summary>
    private sealed record PlannedCall(FunctionCallContent Call, bool Denied, bool Hidden, GatewayMark? Mark);

    /// <summary>
    /// How a call that needed approval was settled; the user's reason when they declined, and what let an approved
    /// call through (<see cref="ApprovalScopes"/>).
    /// </summary>
    // CoveredBy: the server's grant that settled the call without asking; it is read again as the call goes out.
    private sealed record Settled(bool Approved, bool TimedOut, string? Reason, string? Scope = null, string? GrantId = null,
        string? CoveredBy = null);

    /// <summary>The server's answer to a host call's first check, what the person reviewed, and the limits they were reviewed under.</summary>
    private sealed record PreparedHostPolicy(HostToolDecision Decision, string InputJson, string Controls);

    /// <summary>A command the server or the person refused: the tool's outcome is <c>denied</c> with this text.</summary>
    private sealed class CommandDenied : Exception
    {
        public CommandDenied(string message) : base(message)
        {
        }
    }

    /// <summary>One turn: the loop of model calls and tool runs, and its record.</summary>
    private sealed class Turn
    {
        // A host command the person started (null: a turn of model calls), the arguments reviewed for it, and the time they took.
        private HostToolOrigin? _command;
        private string? _commandJson;
        private TimeSpan _commandWaited;

        // What the audit log will say about the call that is running now (calls run one after the other): who or what let it run, or
        // stopped it. Set where the decision is made (ApproveAsync, DecideAndRunAsync), written once at the end of the call (AuditAsync).
        private ToolAudit _audit = new();

        private readonly ChatSession _session;
        private readonly string _id;
        private readonly ChannelWriter<AgentEvent> _writer;
        private readonly List<GovernanceNotice> _notices = new();
        // What the gateway said of this round's calls (cleared as a round starts), and the tools it hides for the turn.
        private readonly List<Aim> _denials = new();

        /// <summary>The turn's failed calls by tool and arguments hash, for the repeated-failure line (S-B): how many rounds failed, and the last.</summary>
        private readonly Dictionary<string, (int Failures, int Round)> _failures = new(StringComparer.Ordinal);
        private readonly List<(Aim Aim, GatewayMark Mark)> _marks = new();
        private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);

        // Calls of the agent's own tools the gateway said a grant covers (faden.grant_used): call id -> grant id and tool.
        // Cleared as a round starts too: a model that reuses an id in a later round never inherits an earlier call's grant.
        // A mark counts once, for that call and tool: it is taken out when read, so a repeated id never spends it twice.
        private readonly Dictionary<string, (string GrantId, string Tool)> _covered = new();
        // Where the device's copy of grants stood when this round's request went out: its faden.grants keeps what came later.
        private long _grantsSince;
        private readonly StringBuilder _text = new();

        // The conversation's Bypass ended since its last turn: the model is told (BypassEndedNote).
        private bool _bypassEnded;
        private readonly List<ProvenanceReceiptContent> _receipts = new();
        private UsageDetails? _usage;
        private GovernanceNotice? _blocked;
        private bool _toolDenied;
        private bool _yielded; // ended after a step for the person's new message (RequestYield)
        private ToolMode _mode;
        private ReasoningEffort? _effort;
        private IReadOnlyList<string> _skills = Array.Empty<string>();

        // The turn's span and clock, and the model requests it made: what its end reports.
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private Activity? _activity;
        private int _rounds;

        /// <summary>What let a call that needed approval through, when an admin's rule made it ask (the scope says the rest).</summary>
        private const string RuleKind = "rule";

        // In Bypass: the conversation's grant as the turn began, and the calls of the app's tools it ran (L-61).
        private readonly List<string> _bypassRan = new();

        /// <summary>The Bypass grant the turn ran under; null when it did not run in Bypass.</summary>
        public string? BypassGrant { get; private set; }

        /// <summary>The calls of the app's own tools the turn ran in Bypass without the person's answer.</summary>
        public IReadOnlyList<string> BypassRan => _bypassRan;

        // Pictures the turn's tools returned, by call; only the newest goes back to the model.
        private readonly Dictionary<string, IReadOnlyList<DataContent>> _pictures = new();
        private string? _newestPicture;

        public Turn(ChatSession session, string id, ChannelWriter<AgentEvent> writer)
        {
            _session = session;
            _id = id;
            _writer = writer;
            session._removalsAtTurn[id] = session.Removals();
        }

        private FadenstackAgent Agent => _session._agent;

        /// <summary>One host tool the person started: its own turn, without a model request (<see cref="InvokeToolAsync"/>).</summary>
        public async Task RunCommandAsync(string name, Dictionary<string, object?> arguments, HostToolOrigin origin, string? label,
            CancellationToken cancellationToken)
        {
            _mode = _session.EffectiveToolMode;
            _command = origin;
            _commandJson = CommandJson.Of(arguments);
            using var scope = Log.TurnScope(Agent.Logger, _session.Id, _id);
            await _session.AppendAsync(EntryTypes.UserCommand, _id, new { name, origin = HostCommands.Wire(origin), label }).ConfigureAwait(false);
            await _session.AppendAsync(EntryTypes.TurnStart, _id, new
            {
                tool_mode = _session.ToolMode.ToWire(),
                effective_tool_mode = _mode.ToWire(),
                origin = HostCommands.Wire(origin),
            }).ConfigureAwait(false);
            Emit(new TurnStarted(_mode));
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tool = Agent.Find(name);
                if (tool is not null && tool.Source != "host")
                {
                    throw new InvalidOperationException("Explicit commands are available for host tools only.");
                }
                var call = new FunctionCallContent(Guid.NewGuid().ToString("N"), name, arguments);
                await RunToolAsync(new PlannedCall(call, false, false, null), cancellationToken).ConfigureAwait(false);
                await EndAsync(TurnStatus.Ok, _toolDenied ? ChatOutcome.ToolDenied : ChatOutcome.Completed).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await EndAsync(TurnStatus.Cancelled, null).ConfigureAwait(false);
                throw;
            }
            catch (Exception e) when (cancellationToken.IsCancellationRequested)
            {
                // A stop the person chose: the transport's own error after it (an IOException "aborted because of either a thread exit or
                // an application request") is the cancel, not a failure.
                await EndAsync(TurnStatus.Cancelled, null).ConfigureAwait(false);
                throw new OperationCanceledException(e.Message, e, cancellationToken);
            }
            catch
            {
                await EndAsync(TurnStatus.Error, null).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>A check of a host call for the server: this turn's, with the session's level as it is now.</summary>
        private HostToolCheck CheckOf(AgentTool tool, string argumentsJson, HostToolOrigin origin, string? callId, HostToolPhase phase,
            HostToolDecision? prepared)
        {
            using var document = JsonDocument.Parse(argumentsJson);
            return new HostToolCheck
            {
                Name = tool.Name, Arguments = document.RootElement.Clone(), ToolMode = ToolModes.Narrowest(_mode, _session.EffectiveToolMode),
                Origin = origin, CallId = callId, Phase = phase, SchemaSha256 = CommandJson.SchemaHash(tool.Function.JsonSchema),
                Prepared = prepared, ConversationId = _session.Id, TurnId = _id,
            };
        }

        private static JsonElement ArgumentsElement(IEnumerable<KeyValuePair<string, object?>> arguments) =>
            JsonSerializer.SerializeToElement(arguments.ToDictionary(a => a.Key, a => a.Value), FadenstackJson.Options);

        private static string? CheckArguments(JsonElement schema, JsonElement arguments) => HostCommands.CheckArguments(schema, arguments);

        /// <summary>
        /// A model's host call, right before the tool runs: the arguments are the ones the person reviewed (a stage that
        /// changed them -- local PII unmasking -- would send raw values to a new cloud endpoint, so it stops the call), the
        /// approval limits are the same, and the server says the same again.
        /// </summary>
        private async Task CheckHostDispatchAsync(ToolInvocation invocation, PreparedHostPolicy policy, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CommandJson.Of(ArgumentsElement(invocation.Arguments)) != policy.InputJson)
            {
                throw new InvalidOperationException(
                    "Host arguments changed after policy review. Transformed host arguments require a reviewed disclosure contract.");
            }
            await Agent.RefreshPolicyAsync(cancellationToken).ConfigureAwait(false);
            if (Agent.ApprovalControls != policy.Controls)
            {
                throw new InvalidOperationException("Approval limits changed. Review a new host call.");
            }
            var checkedAgain = await Agent.Backend.CheckHostToolAsync(
                CheckOf(invocation.Tool, policy.InputJson, HostToolOrigin.ModelTool, invocation.Call.CallId, HostToolPhase.Dispatch, policy.Decision),
                cancellationToken).ConfigureAwait(false);
            if (HostCommands.Drifted(policy.Decision, checkedAgain, Agent.Profile.Principal))
            {
                throw new InvalidOperationException("The host call's identity or central policy changed. Review it again.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (CommandJson.Of(ArgumentsElement(invocation.Arguments)) != policy.InputJson)
            {
                throw new InvalidOperationException("Host arguments changed after approval.");
            }
        }

        /// <summary>
        /// The person's command, with the final stage arguments: checked by the server, approved where it says so, checked
        /// again immediately before the tool runs. Arguments a stage transformed are refused for the same reason as above.
        /// </summary>
        private async Task<object?> InvokeCommandAsync(ToolInvocation invocation, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var serialized = CommandJson.Of(ArgumentsElement(invocation.Arguments));
            if (serialized != _commandJson)
            {
                throw new InvalidOperationException(
                    "Transformed direct-command arguments are not supported. Use the normal governed conversation.");
            }
            var tool = invocation.Tool;
            using var document = JsonDocument.Parse(serialized);
            var arguments = document.RootElement.Clone();
            if (HostCommands.CheckArguments(tool.Function.JsonSchema, arguments) is { } invalid)
            {
                throw new InvalidOperationException(invalid);
            }
            var origin = _command!.Value;
            var checks = Agent.Backend;
            var prepared = await checks.CheckHostToolAsync(
                CheckOf(tool, serialized, origin, null, HostToolPhase.Prepare, null), cancellationToken).ConfigureAwait(false);
            if (Agent.Profile.Principal is not { } principal || prepared.Principal != principal)
            {
                throw new InvalidOperationException("The command's authenticated identity does not match the active agent profile.");
            }
            var toolClass = Stricter(invocation.Class, prepared.ToolClass);
            var mode = ToolModes.Narrowest(_mode, prepared.EffectiveToolMode);
            var local = ToolModes.Decide(mode, toolClass, tool.OpenWorld);
            if (prepared.Decision == HostToolVerdict.Deny || local == ToolModeDecision.Hidden)
            {
                _toolDenied = true;
                _audit.Decision = local == ToolModeDecision.Hidden && prepared.Decision != HostToolVerdict.Deny ? AuditDecisions.Hidden : AuditDecisions.RuleDenied;
                await NoticeAsync(new GovernanceNotice { Outcome = "tool_denied", Stage = "tool", Message = prepared.Message }).ConfigureAwait(false);
                throw new CommandDenied(prepared.Message);
            }
            if (prepared.Decision == HostToolVerdict.Ask || local == ToolModeDecision.Ask)
            {
                var asking = Stopwatch.StartNew();
                var copy = ParseArguments(serialized);
                var settled = await ApproveAsync(new ApprovalRequest
                {
                    SessionId = _session.Id,
                    TurnId = _id,
                    CallId = invocation.Call.CallId,
                    ToolName = tool.Name,
                    ToolClass = toolClass,
                    Source = "host",
                    ReadOnlyHint = tool.ReadOnlyHint,
                    DestructiveHint = tool.DestructiveHint,
                    Reason = prepared.Message,
                    Arguments = copy,
                    OpenWorld = tool.OpenWorld == true,
                    ArgumentsSha256 = AuditChain.ArgumentsSha256(serialized),
                }, prepared.RequiredByRule, gatewayWait: false, null, cancellationToken,
                    tool.Describe is null ? null : () => DescribeTargetAsync(tool, copy, cancellationToken), individual: true,
                    undoable: UndoableOf(tool, toolClass, copy, cancellationToken)).ConfigureAwait(false);
                _commandWaited += asking.Elapsed;
                if (!settled.Approved)
                {
                    _toolDenied = true;
                    throw new CommandDenied($"The user declined to run '{tool.Name}'.");
                }
            }
            if (CommandJson.Of(ArgumentsElement(invocation.Arguments)) != serialized)
            {
                throw new InvalidOperationException("The command changed after review.");
            }
            if (_audit.Decision == AuditDecisions.None)
            {
                _audit.Decision = prepared.Decision == HostToolVerdict.Run ? AuditDecisions.RuleAllowed : AuditDecisions.Mode;
            }
            var dispatched = await checks.CheckHostToolAsync(
                CheckOf(tool, serialized, origin, null, HostToolPhase.Dispatch, prepared), cancellationToken).ConfigureAwait(false);
            if (HostCommands.Drifted(prepared, dispatched, principal))
            {
                throw new InvalidOperationException("The command's identity or policy changed. Review it again.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (CommandJson.Of(ArgumentsElement(invocation.Arguments)) != serialized)
            {
                throw new InvalidOperationException("The command changed after review.");
            }
            return await tool.Function.InvokeAsync(invocation.Arguments, cancellationToken).ConfigureAwait(false);
        }

        public async Task RunAsync(string message, IReadOnlyList<MessageAttachment> attachments, IReadOnlyList<PickedSkill> skills,
            CancellationToken cancellationToken)
        {
            _mode = _session.EffectiveToolMode;
            _effort = _session.RequestEffort;
            using var scope = Log.TurnScope(Agent.Logger, _session.Id, _id);
            using var activity = AgentTelemetry.Source.StartActivity("invoke_agent " + Agent.Slug);
            _activity = activity;
            activity?.SetTag("gen_ai.operation.name", "invoke_agent");
            activity?.SetTag("gen_ai.agent.name", Agent.Slug);
            activity?.SetTag("gen_ai.conversation.id", _session.Id);
            activity?.SetTag("fadenstack.turn.id", _id);
            activity?.SetTag("fadenstack.tool_mode", _mode.ToWire());
            activity?.SetTag("fadenstack.reasoning_effort", ReasoningLevels.Record(_effort));
            Log.TurnStarted(Agent.Logger, _session.Id, _id, _mode.ToWire(), attachments.Count);
            BypassGrant = _mode == ToolMode.Bypass ? _session.Bypass?.Id : null;
            // The last turn ran in Bypass and this one does not: the model hears it ended (from the transcript, so an
            // app started again tells it too).
            _bypassEnded = _mode != ToolMode.Bypass && _session.LastTurnRanInBypass();
            var picked = skills.Where(s => !string.IsNullOrEmpty(s?.Slug)).GroupBy(s => s.Slug, StringComparer.Ordinal).Select(g => g.First()).ToList();
            _skills = picked.Select(s => s.Slug).ToList();
            var user = new Dictionary<string, object?> { ["text"] = message };
            if (attachments.Count > 0)
            {
                user["attachments"] = attachments.Select(a => new
                {
                    title = a.Title, content = a.Content, source = a.Source, kind = a.Kind, reference = a.Reference, media_type = a.MediaType,
                }).ToList();
            }
            if (picked.Count > 0)
            {
                // The name too: a chat opened again shows the skill as it was called then.
                user["skills"] = picked.Select(s => new { slug = s.Slug, name = string.IsNullOrEmpty(s.Name) ? s.Slug : s.Name }).ToList();
            }
            await _session.AppendAsync(EntryTypes.UserMessage, _id, user).ConfigureAwait(false);
            await _session.AppendAsync(EntryTypes.TurnStart, _id, new
            {
                tool_mode = _session.ToolMode.ToWire(),
                effective_tool_mode = _mode.ToWire(),
                reasoning_effort = ReasoningLevels.Record(_effort),
            }).ConfigureAwait(false);
            Emit(new TurnStarted(_mode));
            try
            {
                ThrowIfOff(); // an agent the organisation turned off: no request at all
                await Agent.RefreshToolsAsync(cancellationToken).ConfigureAwait(false); // tools that changed since the last turn, never inside one
                for (var round = 0; ; round++)
                {
                    ThrowIfOff();
                    if (round > 0)
                    {
                        // A stop during the step ends the turn here: the model is not asked again (and the stop wins over a steer).
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    if (round > 0 && _session.YieldRequested)
                    {
                        // Steering: the step before is complete (the model's answer and all its calls). The turn ends here,
                        // before the model is asked again or for a closing account, and the person's new message goes next.
                        _yielded = true;
                        break;
                    }
                    if (round == Agent.Settings.MaxRounds)
                    {
                        if (round > 0 && _blocked is null)
                        {
                            // An honest end (sdk 0.3.1, doc 55 S-A): asked once more, without tools, for a short account of what it did, so the
                            // person or the agent that handed the task over gets an answer instead of silence.
                            Log.RoundLimitAccount(Agent.Logger, _id, round);
                            await RequestAsync(round, cancellationToken, RoundLimitNote(round)).ConfigureAwait(false);
                        }
                        await NoticeAsync(new GovernanceNotice
                        {
                            Outcome = "round_limit", Stage = "tool",
                            Message = $"Stopped after {round} rounds of tool calls.",
                        }).ConfigureAwait(false);
                        break;
                    }
                    var calls = await RequestAsync(round, cancellationToken).ConfigureAwait(false);
                    if (_blocked is not null || calls.Count == 0)
                    {
                        break;
                    }
                    foreach (var call in calls)
                    {
                        ThrowIfOff(); // one call refused as off or signed out ends the turn: the calls after it never run
                        await RunToolAsync(call, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception e) when (IsAgentOff(e) || ((e is OperationCanceledException || cancellationToken.IsCancellationRequested) && _session.StoppedForOff))
            {
                // The organisation turned the agent off (agent_disabled, in force at the next request): the turn ends at once, with the
                // fixed sentence and no more requests. A grant the person had is already ended (MarkTurnedOff).
                Agent.MarkTurnedOff();
                await NoticeAsync(new GovernanceNotice
                {
                    Outcome = "agent_disabled", Stage = "agent", Message = FadenstackAgent.TurnedOffText, Code = ErrorCodes.AgentDisabled,
                }).ConfigureAwait(false);
                await EndAsync(TurnStatus.Error, ChatOutcome.AgentDisabled).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                await EndAsync(TurnStatus.Cancelled, null).ConfigureAwait(false);
                throw;
            }
            catch (Exception e) when (cancellationToken.IsCancellationRequested)
            {
                // A stop the person chose: the transport's own error after it (an IOException "aborted because of either a thread exit or
                // an application request") is the cancel, not a failure. TS: the turn's `signal.aborted` check.
                await EndAsync(TurnStatus.Cancelled, null).ConfigureAwait(false);
                throw new OperationCanceledException(e.Message, e, cancellationToken);
            }
            catch (FadenstackRateLimitedException e)
            {
                var notice = new GovernanceNotice
                {
                    // The code only as a plain token: it goes into the history and to the app (TS: the same).
                    Outcome = "rate_limited", Message = e.Message, RetryAfter = e.RetryAfter, Code = Fadenstack.Endpoints.EndpointTransport.SafeCode(e.Code),
                };
                await NoticeAsync(notice).ConfigureAwait(false);
                await EndAsync(TurnStatus.Error, ChatOutcome.RateLimited).ConfigureAwait(false);
                return;
            }
            catch
            {
                await EndAsync(TurnStatus.Error, null).ConfigureAwait(false);
                throw;
            }
            var status = _blocked?.Outcome switch
            {
                "prompt_blocked" => TurnStatus.PromptBlocked,
                null => TurnStatus.Ok,
                _ => TurnStatus.ResponseBlocked,
            };
            var outcome = status switch
            {
                TurnStatus.PromptBlocked => ChatOutcome.PromptBlocked,
                TurnStatus.ResponseBlocked => ChatOutcome.ResponseBlocked,
                _ => _toolDenied ? ChatOutcome.ToolDenied : ChatOutcome.Completed,
            };
            await EndAsync(status, outcome).ConfigureAwait(false);
        }

        /// <summary>The turn ends because the agent is off (<see cref="FadenstackAgent.TurnedOff"/>): thrown before a request or a tool call.</summary>
        private void ThrowIfOff()
        {
            if (Agent.TurnedOff)
            {
                throw new AgentTurnedOffException();
            }
        }

        private sealed class AgentTurnedOffException : Exception
        {
            public AgentTurnedOffException() : base(FadenstackAgent.TurnedOffText)
            {
            }
        }

        /// <summary>Whether <paramref name="e"/>, or what it wraps, is the server's <c>agent_disabled</c> (or ours, once the agent is off).</summary>
        private static bool IsAgentOff(Exception e)
        {
            for (var inner = e; inner is not null; inner = inner.InnerException)
            {
                if (inner is AgentTurnedOffException or FadenstackApiException { IsAgentDisabled: true })
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Whether <paramref name="e"/> must end the turn instead of becoming a tool's error result: the agent is off, or the sign-in is
        /// gone (a refresh the server refused: signed out, device signed out, grant gone). Nothing of the turn runs after either (ASVS 5.0
        /// V7, session ending).
        /// </summary>
        private static bool EndsTurn(Exception e)
        {
            for (var inner = e; inner is not null; inner = inner.InnerException)
            {
                if (inner is FadenstackSignInRequiredException)
                {
                    return true;
                }
            }
            return IsAgentOff(e);
        }

        /// <summary>The share of the history budget after the model refused a request as too long: once, then for the session (Roo Code's 25% cut).</summary>
        internal const double ContextRetryShare = 0.75;

        /// <summary>The note a round is asked again with when it ended with nothing after tool results (rc.4; Cline's and Roo's nudge).</summary>
        internal const string NudgeNote = "[Note from the app, not from the person: write your answer to the person now, from the results above.]";

        /// <summary>
        /// Whether to ask a round again (planning, 21 Nov): after tool results only (not the turn's first round), and only when it ended with a
        /// normal stop and nothing of an answer came (no text, no tool call, no receipt). A round that used up its length or was stopped is not.
        /// </summary>
        internal static bool Nudges(int round, StringBuilder text, List<FunctionCallContent> calls, int receipts, ChatFinishReason? finish) =>
            round > 0 && calls.Count == 0 && receipts == 0 && string.IsNullOrWhiteSpace(text.ToString())
            && finish != ChatFinishReason.Length && finish != ChatFinishReason.ContentFilter;

        /// <summary>The first character of the text that is not white space; null when there is none yet.</summary>
        private static char? FirstVisible(StringBuilder text)
        {
            for (var i = 0; i < text.Length; i++)
            {
                if (!char.IsWhiteSpace(text[i]))
                {
                    return text[i];
                }
            }
            return null;
        }

        /// <summary>
        /// This request's history within its budget (rc.4, compaction part A): the model's window from the profile, the answer's reserve,
        /// the instructions and the tool definitions, and the session's share after a refusal. Says what it left out (<see cref="ContextTrimmed"/>)
        /// when that changed, and warns once when the fixed parts take more than 30% of the window.
        /// </summary>
        private IList<ChatMessage> BuildHistory(ChatOptions options)
        {
            // A reasoning effort set, or a model that reasons even when told not to (the endpoint check's ThinksWhenOff, gpt-oss).
            var thinks = (_effort is { } effort && effort != ReasoningEffort.None) || Agent.Profile.ThinksWhenOff == true;
            var budget = new ContextBudget
            {
                Window = Agent.Profile.ContextLength is > 0 ? Agent.Profile.ContextLength : null,
                ReplyReserve = options.MaxOutputTokens ?? (thinks ? 8_192 : 4_096),
                InstructionsTokens = Agent.Settings.InstructionsTokens,
                ToolTokens = ToolTokens(options.Tools),
                Factor = _session._contextFactor,
                // Offered in this request (not denied, not hidden by the tool mode) and carried past the stages before.
                ReadBack = _session._readBackReached && options.Tools?.Any(t => t.Name == Sessions.ReadResult.Name) == true,
            };
            var built = _session._context.Build(_session._entries, budget);
            _session.Trimmed(built, budget, _id, Emit);
            var history = built.Messages;
            if (_bypassEnded)
            {
                // Before the person's newest message, every round of this turn: what the model may and may not do now.
                var newest = history.Select((m, i) => (m, i)).LastOrDefault(x => x.m.Role == ChatRole.User).i;
                history.Insert(Math.Max(0, newest), new ChatMessage(ChatRole.System, BypassEndedNote));
            }
            AttachNewestPicture(history);
            return history;
        }

        /// <summary>About how many tokens the tool definitions take: each one's name, description and parameters' schema.</summary>
        private static int ToolTokens(IList<AITool>? tools)
        {
            if (tools is null)
            {
                return 0;
            }
            long tokens = 0;
            foreach (var tool in tools)
            {
                tokens += 8 + ContextBuilder.Tokens(tool.Name) + ContextBuilder.Tokens(tool.Description)
                    + (tool is AIFunction function ? ContextBuilder.Tokens(function.JsonSchema.GetRawText()) : 0);
            }
            return (int)Math.Min(int.MaxValue, tokens);
        }

        /// <summary>
        /// The model refused the request as longer than its window: the endpoint's own error (<see cref="Endpoints.EndpointContextLengthException"/>),
        /// or a server's or a stream's <c>context_length_exceeded</c> (core 0.7.2), by its code, never its text.
        /// </summary>
        private static bool IsContextOverflow(Exception e)
        {
            var inner = e;
            for (var depth = 0; inner is not null && depth < 8; inner = inner.InnerException, depth++)
            {
                switch (inner)
                {
                    case Endpoints.EndpointContextLengthException:
                    case FadenstackApiException { Code: ErrorCodes.ContextLengthExceeded }:
                    case FadenstackStreamException { Code: ErrorCodes.ContextLengthExceeded }:
                        return true;
                }
            }
            return false;
        }

        /// <summary>One model call; returns the calls of the agent's own tools to run.</summary>
        /// <summary>
        /// One model call of the turn and what it answered. With <paramref name="closing"/> (the round after the last, S-A) it is asked with that
        /// note, without tools and in the Off mode, so the gateway offers none either; a call it makes anyway is never run.
        /// </summary>
        private async Task<List<PlannedCall>> RequestAsync(int round, CancellationToken cancellationToken, string? closing = null)
        {
            _denials.Clear();
            // What the gateway said about calls holds for this round's calls only: a model may give a later round's
            // call an id it used before, and an earlier "a grant covers it" must never let that one run unasked.
            _marks.Clear();
            _covered.Clear();
            _rounds++;
            using var activity = AgentTelemetry.Source.StartActivity("chat" + (Agent.Profile.Model is { } model ? " " + model : ""));
            activity?.SetTag("gen_ai.operation.name", "chat");
            activity?.SetTag("gen_ai.request.model", Agent.Profile.Model);
            activity?.SetTag("gen_ai.conversation.id", _session.Id);
            activity?.SetTag("fadenstack.round", round);
            var requested = Stopwatch.StartNew();
            var options = new ChatOptions { Tools = closing is null ? Agent.Offer(_mode, _session) : null }
                .WithConversation(_session.Id, _id)
                .WithToolMode(closing is null ? _mode : ToolMode.Off);
            if (_effort is { } effort)
            {
                options.Reasoning = new ReasoningOptions { Effort = effort };
            }
            if (options.Tools is { Count: 0 })
            {
                options.Tools = null;
            }
            // On every call of the turn, not the first only: the gateway gives a request the skills it names.
            options.WithSkills(_skills);
            // A standalone agent's instructions (its definition's, then the person's own, D7): set here, above the chat stages,
            // so the stages see them and the history budget counts them (review R2). With a server the gateway adds the agent's.
            var instructions = Agent.Settings.Instructions;
            if (!string.IsNullOrEmpty(instructions))
            {
                options.Instructions = instructions;
            }
            var text = new StringBuilder();
            var calls = new List<FunctionCallContent>();
            var receipts = new List<ProvenanceReceiptContent>();
            Endpoints.EndpointMarking? marking = null;
            ChatFinishReason? finish = null;
            _grantsSince = Agent.Grants.Generation;
            var callUsage = new UsageDetails();
            var hooks = Agent.Hooks;
            var modelCall = Stopwatch.StartNew();
            var toolCount = options.Tools?.Count ?? 0;
            // At most two tries: when the model refuses the request as longer than its window before it said anything, the history is
            // built again at 75% of its budget, once, and the session keeps that share (rc.4; Cline's and Roo's cut and retry). And once,
            // when a round after tool results ends with a normal stop and nothing written, it is asked again with a note (Nudged).
            // A reply that is a tool's arguments written as text is no answer either: it is held back while it streams, and asked again once
            // with what it wrote and a note of its own (TextCall; the .lb3 demo, gpt-oss).
            // The closing request goes out with its note as a nudge would, and is never asked again.
            var nudged = closing is not null;
            bool? holding = null; // the round's text: held back (it begins with "{"), streamed, or not decided yet
            string? textCall = null; // the tool whose arguments the round wrote as text, "" when unsure
            string? nudgeText = null, nudgeNote = closing;
            for (var attempt = 0; ; attempt++)
            {
                var history = BuildHistory(options);
                if (nudged)
                {
                    if (nudgeText is not null)
                    {
                        history.Add(new ChatMessage(ChatRole.Assistant, nudgeText)); // what it wrote, so the note speaks of it
                    }
                    history.Add(new ChatMessage(ChatRole.User, nudgeNote ?? NudgeNote));
                }
                holding = null;
                textCall = null;
                modelCall.Restart();
                await hooks.BeforeModelAsync(new ModelCallContext(Agent.Slug, _session.Id, _id, round + 1, Agent.Profile.Model, history.Count, toolCount,
                    hooks.Content ? history.ToList() : null), cancellationToken).ConfigureAwait(false);
                var probe = Sessions.ReadBackGuardChatClient.Watch(options.Tools?.Any(t => t.Name == Sessions.ReadResult.Name) == true);
                try
                {
                    await foreach (var update in Agent.Settings.Chat.GetStreamingResponseAsync(history, options, cancellationToken)
                        .ConfigureAwait(false))
                    {
                        finish = update.FinishReason ?? finish;
                        if (update.AdditionalProperties?.TryGetValue(FadenstackChatOptions.EndpointMarking, out var m) == true
                            && m is Endpoints.EndpointMarking endpointMarking)
                        {
                            marking = endpointMarking; // a person's own endpoint says what it did about its watermark (F10)
                        }
                        foreach (var content in update.Contents)
                        {
                            switch (content)
                            {
                                case ProvenanceReceiptContent p:
                                    receipts.Add(p);
                                    break;
                                case TextContent t when !string.IsNullOrEmpty(t.Text):
                                    text.Append(t.Text);
                                    // A reply that begins with "{" is held back until it ends: it may be a tool's arguments written as text.
                                    if (holding is null && FirstVisible(text) is { } first)
                                    {
                                        holding = first == '{';
                                        if (holding == false)
                                        {
                                            Emit(new TextDelta(text.ToString()));
                                        }
                                    }
                                    else if (holding == false)
                                    {
                                        Emit(new TextDelta(t.Text));
                                    }
                                    break;
                                case TextReasoningContent r when !string.IsNullOrEmpty(r.Text):
                                    Emit(new ReasoningDelta(r.Text));
                                    break;
                                case FunctionCallContent f when !f.InformationalOnly:
                                    calls.Add(f);
                                    break;
                                case UsageContent u:
                                    AddUsage(u.Details);
                                    callUsage.Add(u.Details);
                                    break;
                                case GovernanceNoticeContent g:
                                    _blocked = g.Notice;
                                    break;
                                case FadenstackEventContent e:
                                    await OnGatewayEventAsync(e, cancellationToken).ConfigureAwait(false);
                                    break;
                            }
                        }
                        if (update.FinishReason == ChatFinishReason.ContentFilter && _blocked is null)
                        {
                            _blocked = new GovernanceNotice { Outcome = "response_blocked", Stage = "output", Message = "The answer was stopped." };
                        }
                    }
                    if (holding == true)
                    {
                        // A held reply: a tool's arguments written as text (no real call came), or an answer that begins with JSON, shown now.
                        textCall = calls.Count == 0 && _blocked is null ? Sessions.TextCalls.Find(text.ToString(), options.Tools) : null;
                        if (textCall is null)
                        {
                            Emit(new TextDelta(text.ToString()));
                        }
                    }
                    if (!nudged && _blocked is null && !cancellationToken.IsCancellationRequested
                        && (textCall is not null || Nudges(round, text, calls, receipts.Count, finish)))
                    {
                        // The demo of 21 Nov (gpt-oss in Ollama): after a tool result the model stopped with nothing, though it had room; or it
                        // wrote its next call's arguments as its answer.
                        await hooks.AfterModelAsync(new ModelCallResult(Agent.Slug, _session.Id, _id, round + 1, Agent.Profile.Model, HookOutcome.Ok,
                            modelCall.Elapsed, callUsage.InputTokenCount, callUsage.OutputTokenCount, 0, hooks.Content ? "" : null), cancellationToken).ConfigureAwait(false);
                        nudged = true;
                        finish = null;
                        if (textCall is not null)
                        {
                            nudgeText = text.ToString().Trim();
                            nudgeNote = Sessions.TextCalls.Note(textCall);
                            Log.TextCall(Agent.Logger, _id, round);
                        }
                        else
                        {
                            Log.Nudged(Agent.Logger, _id, round);
                        }
                        text.Clear();
                        receipts.Clear(); // what marked the discarded reply
                        continue;
                    }
                    break;
                }
                catch (Exception e) when (attempt == 0 && text.Length == 0 && calls.Count == 0 && receipts.Count == 0
                    && !cancellationToken.IsCancellationRequested && IsContextOverflow(e))
                {
                    await hooks.AfterModelAsync(new ModelCallResult(Agent.Slug, _session.Id, _id, round + 1, Agent.Profile.Model, HookOutcome.Error,
                        modelCall.Elapsed, callUsage.InputTokenCount, callUsage.OutputTokenCount, 0, null), cancellationToken).ConfigureAwait(false);
                    _session._contextFactor = ContextRetryShare;
                    Log.ContextRetried(Agent.Logger, _id, round);
                }
                catch (Exception e)
                {
                    await hooks.AfterModelAsync(new ModelCallResult(Agent.Slug, _session.Id, _id, round + 1, Agent.Profile.Model,
                        e is OperationCanceledException && cancellationToken.IsCancellationRequested ? HookOutcome.Cancelled : HookOutcome.Error,
                        modelCall.Elapsed, callUsage.InputTokenCount, callUsage.OutputTokenCount, calls.Count, null), cancellationToken).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    Sessions.ReadBackGuardChatClient.Unwatch();
                    if (probe.Reached is { } reached)
                    {
                        _session._readBackReached = reached; // what the next request may point to
                    }
                }
            }
            await hooks.AfterModelAsync(new ModelCallResult(Agent.Slug, _session.Id, _id, round + 1, Agent.Profile.Model,
                _blocked is null ? HookOutcome.Ok : HookOutcome.Denied, modelCall.Elapsed, callUsage.InputTokenCount, callUsage.OutputTokenCount,
                calls.Count, hooks.Content ? text.ToString() : null), cancellationToken).ConfigureAwait(false);
            if (_blocked is not null || closing is not null)
            {
                calls.Clear(); // a refused answer's tool calls never run, nor those of the closing request (it was offered none)
            }
            if (textCall is not null)
            {
                text.Clear(); // asked again and a call written as text again: no answer, never kept as one
                receipts.Clear();
            }
            var planned = Plan(calls, round);
            _text.Append(text);
            _receipts.AddRange(receipts);
            if (text.Length > 0 || calls.Count > 0)
            {
                await _session.AppendAsync(EntryTypes.AssistantMessage, _id, new
                {
                    text = text.ToString(),
                    tool_calls = planned.Select(p => new { id = p.Call.CallId, name = p.Call.Name, arguments = Json(p.Call.Arguments) }).ToList(),
                    origin = "model",
                    // What made the answer, by the receipts' ids: never more of them than that.
                    receipts = receipts.Count == 0 ? null : receipts.Select(ReceiptData).ToList(),
                    // Without a server: the endpoint's text watermark for this answer, as far as anyone can tell (F10): the
                    // connection's status, whether the request asked for it, the server's word, and deterministic sampling.
                    endpoint_marking = marking is null ? null : new
                    {
                        status = Agent.EndpointWatermark?.Status.ToString(),
                        requested = marking.Requested,
                        confirmed = marking.Confirmed,
                        deterministic = marking.Deterministic,
                    },
                }).ConfigureAwait(false);
            }
            if (_blocked is not null)
            {
                await NoticeAsync(_blocked).ConfigureAwait(false);
            }
            else if (calls.Count == 0 && string.IsNullOrWhiteSpace(text.ToString()) && !cancellationToken.IsCancellationRequested)
            {
                // A model that thought and then wrote nothing would leave the user with nothing at all on screen. Counts only in the log.
                Log.EmptyAnswer(Agent.Logger, _id, round, textCall is not null ? "text_call" : finish?.Value ?? "none",
                    callUsage.InputTokenCount ?? 0, callUsage.OutputTokenCount ?? 0, nudged);
                // The closing request (S-A) gets no notice of its own: the round_limit notice after it says how the turn ended.
                if (closing is null)
                {
                    await NoticeAsync(textCall is not null
                        ? new GovernanceNotice { Outcome = "empty_answer", Stage = "output", Category = "text_call", Message = "The model wrote a tool's arguments as text instead of an answer." }
                        : EmptyAnswer(finish)).ConfigureAwait(false);
                }
            }
            activity?.SetTag("fadenstack.tool_calls", planned.Count);
            Log.ModelRequest(Agent.Logger, _id, round, planned.Count, requested.ElapsedMilliseconds);
            return planned;
        }

        /// <summary>
        /// The round's calls, each under an id of its own and with the gateway's word on it. A call with no id, or an id
        /// another call of the round has, gets <c>fs-{turn}-{round}-{index}</c>. A word that cannot tell calls apart (no id,
        /// or one id on several calls) covers every call of its tool: a refusal is never lost, and a mark asks.
        /// </summary>
        private List<PlannedCall> Plan(List<FunctionCallContent> calls, int round)
        {
            var model = calls.Select((c, i) => new RoundCall(c, c.CallId,
                c.AdditionalProperties?.TryGetValue(FadenstackChatOptions.CallIndex, out var index) == true && index is int n ? n : i)).ToList();
            var denied = new bool[model.Count];
            var marks = new GatewayMark?[model.Count];
            foreach (var aim in _denials)
            {
                foreach (var i in Aimed(aim, model, out _))
                {
                    denied[i] = true;
                    _toolDenied = true; // a call of this round is refused
                }
            }
            foreach (var (aim, mark) in _marks)
            {
                foreach (var i in Aimed(aim, model, out var byName))
                {
                    var word = byName ? mark with { Rule = true } : mark;
                    marks[i] = marks[i] is { } earlier ? Merge(earlier, word) : word;
                }
            }
            return model.Select((c, i) =>
            {
                var shared = c.ModelId.Length == 0 || model.Count(o => o.ModelId == c.ModelId) > 1;
                var call = shared
                    ? new FunctionCallContent($"fs-{_id}-{round}-{c.Index}", c.Call.Name, c.Call.Arguments)
                    {
                        Exception = c.Call.Exception, AdditionalProperties = c.Call.AdditionalProperties,
                    }
                    : c.Call;
                var hidden = _hidden.Contains(c.Call.Name);
                return new PlannedCall(call, denied[i] || hidden, hidden, marks[i]);
            }).ToList();
        }

        /// <summary>The places in the round a word of the gateway covers; <paramref name="byName"/> when it could only go by the tool's name.</summary>
        private static List<int> Aimed(Aim aim, IReadOnlyList<RoundCall> round, out bool byName)
        {
            byName = false;
            if (aim.Index is { } index)
            {
                return Where(round, c => c.Index == index);
            }
            if (aim.CallId.Length > 0)
            {
                var same = Where(round, c => c.ModelId == aim.CallId);
                if (same.Count <= 1)
                {
                    return same;
                }
            }
            byName = true;
            return Where(round, c => aim.ToolName.Length == 0 || c.Call.Name == aim.ToolName);
        }

        private static List<int> Where(IReadOnlyList<RoundCall> round, Func<RoundCall, bool> match) =>
            Enumerable.Range(0, round.Count).Where(i => match(round[i])).ToList();

        /// <summary>Two marks on one call: a rule wins, the stricter class wins, open-world wins.</summary>
        private static GatewayMark Merge(GatewayMark a, GatewayMark b) => new(a.Rule || b.Rule,
            a.ToolClass is { } own ? Stricter(own, b.ToolClass) : b.ToolClass, b.Rule && !a.Rule ? b.Message : a.Message,
            a.OpenWorld || b.OpenWorld);

        /// <summary>
        /// The notice for a model call that ended with no text and no tool call (<c>empty_answer</c>); <c>length</c> when
        /// the model ran out of tokens first, often while thinking. The UI says it in the user's language and offers to try again.
        /// </summary>
        private static GovernanceNotice EmptyAnswer(ChatFinishReason? finish) => finish == ChatFinishReason.Length
            ? new GovernanceNotice
            {
                Outcome = "empty_answer", Stage = "output", Category = "length", Message = "The model used up its length before it wrote an answer.",
            }
            : new GovernanceNotice { Outcome = "empty_answer", Stage = "output", Message = "The model ended without an answer." };

        private async Task OnGatewayEventAsync(FadenstackEventContent e, CancellationToken cancellationToken)
        {
            var value = e.Value;
            switch (e.Kind)
            {
                case "faden.gateway_round":
                    await KeepRoundAsync(value).ConfigureAwait(false);
                    break;
                case "faden.approval_required":
                    // With an approvalId the gateway runs the tool and waits for the answer; without, the call is one of
                    // the agent's own tools, which the session asks about as the gateway says.
                    if (string.IsNullOrEmpty(ChatWire.Str(value, "approvalId")))
                    {
                        Mark(value);
                    }
                    else
                    {
                        await AnswerGatewayApprovalAsync(value, cancellationToken).ConfigureAwait(false);
                    }
                    break;
                case "faden.grant_used":
                    // The gateway checked the call against the device's grants and counted it: the first line. The
                    // copy is the second (ApproveAsync).
                    if (ChatWire.Str(value, "toolCallId") is { Length: > 0 } covered && ChatWire.Str(value, "grantId") is { Length: > 0 } grant
                        && ChatWire.Str(value, "toolCallName") is { Length: > 0 } coveredTool)
                    {
                        _covered[covered] = (grant, coveredTool);
                    }
                    break;
                case "faden.grants":
                    Agent.Grants.Replace(value, _grantsSince);
                    break;
                case "faden.tool_denied":
                    if (ChatWire.Str(value, "toolCallName") == Sessions.ReadResult.Name)
                    {
                        // The server's governance took read_result out of the request (core 0.7.2: an admin's rule, a class rule): from
                        // the next request on, the history does not point the model to it (rc.4).
                        _session._readBackDenied = true;
                    }
                    var aim = Aim.From(value);
                    _denials.Add(aim); // with no call named, every call of that tool in this round is refused (Plan)
                    if (aim.CallId.Length == 0 && aim.Index is null)
                    {
                        // No call: the server took a tool out of what this request offers (core 0.7.5 screens an app's tools that a
                        // rule denies, on every request). The turn ends as ToolDenied only if the model calls it anyway (Plan), and the
                        // person hears of each tool once per session, not in every round.
                        if (!_session._screenedTools.Add(aim.ToolName))
                        {
                            break;
                        }
                    }
                    else
                    {
                        _toolDenied = true;
                    }
                    await NoticeAsync(new GovernanceNotice
                    {
                        Outcome = "tool_denied", Stage = "tool",
                        Message = ChatWire.Str(value, "message") ?? $"'{ChatWire.Str(value, "toolCallName")}' is not allowed here.",
                        DecisionId = ChatWire.Str(value, "decisionId"),
                    }).ConfigureAwait(false);
                    break;
                case "faden.governance":
                    // A refusal arrives as GovernanceNoticeContent in the same update; any other outcome only informs.
                    if (value.ValueKind == JsonValueKind.Object && !ChatWire.IsRefusal(ChatWire.Str(value, "outcome")))
                    {
                        await NoticeAsync(ChatWire.Notice(value)).ConfigureAwait(false);
                    }
                    break;
                case "faden.tool_mode":
                    FollowToolMode(value);
                    break;
                case "TOOL_CALL_START":
                    Emit(new ToolCallStarted(ChatWire.Str(e.Event, "toolCallId") ?? "", ChatWire.Str(e.Event, "toolCallName") ?? "",
                        ToolClass.Read, "gateway", new Dictionary<string, object?>()));
                    break;
                case "TOOL_CALL_END":
                    var failed = e.Event.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.True;
                    var ms = e.Event.TryGetProperty("durationMs", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
                    Emit(new ToolCallCompleted(ChatWire.Str(e.Event, "toolCallId") ?? "", ChatWire.Str(e.Event, "toolCallName") ?? "",
                        "gateway", failed ? "error" : "ok", null, TimeSpan.FromMilliseconds(ms)));
                    break;
            }
            Emit(new GatewayEvent(e));
        }

        /// <summary>The gateway's own tool round, kept so the model still knows what it searched.</summary>
        private async Task KeepRoundAsync(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("messages", out var messages)
                || messages.ValueKind != JsonValueKind.Array)
            {
                return;
            }
            var names = new Dictionary<string, string>();
            foreach (var m in messages.EnumerateArray())
            {
                switch (ChatWire.Str(m, "role"))
                {
                    case "assistant":
                        var calls = new List<object>();
                        if (m.TryGetProperty("tool_calls", out var tc) && tc.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var c in tc.EnumerateArray())
                            {
                                var f = c.TryGetProperty("function", out var fn) ? fn : default;
                                var id = ChatWire.Str(c, "id") ?? "";
                                names[id] = ChatWire.Str(f, "name") ?? "";
                                calls.Add(new { id, name = names[id], arguments = ChatWire.Str(f, "arguments") ?? "{}" });
                            }
                        }
                        await _session.AppendAsync(EntryTypes.AssistantMessage, _id, new
                        {
                            text = ChatWire.Str(m, "content") ?? "",
                            tool_calls = calls,
                            origin = "gateway",
                        }).ConfigureAwait(false);
                        break;
                    case "tool":
                        var callId = ChatWire.Str(m, "tool_call_id") ?? "";
                        await _session.AppendAsync(EntryTypes.ToolComplete, _id, new
                        {
                            call_id = callId,
                            name = names.TryGetValue(callId, out var n) ? n : null,
                            source = "gateway",
                            result = ChatWire.Str(m, "content") ?? "",
                            origin = "gateway",
                        }).ConfigureAwait(false);
                        break;
                }
            }
        }

        /// <summary>
        /// A gateway tool held for the user: ask, and answer the gateway while it waits, saying what the approval covers.
        /// Bypass mode never answers here: the gateway runs the tool, and only the server may skip its question.
        /// </summary>
        private async Task AnswerGatewayApprovalAsync(JsonElement value, CancellationToken cancellationToken)
        {
            var approvalId = ChatWire.Str(value, "approvalId")!;
            var request = new ApprovalRequest
            {
                SessionId = _session.Id,
                TurnId = _id,
                CallId = ChatWire.Str(value, "toolCallId") ?? "",
                ToolName = ChatWire.Str(value, "toolCallName") ?? "",
                ToolClass = ToolModes.ParseClass(ChatWire.Str(value, "toolClass")),
                Source = "gateway",
                Reason = ChatWire.Str(value, "message") ?? "",
                OpenWorld = OpenWorld(value),
            };
            var (shown, shortened) = GatewayArguments(value);
            request = request with { Arguments = shown, ArgumentsShortened = shortened };
            var timeout = value.TryGetProperty("timeoutS", out var t) && t.ValueKind == JsonValueKind.Number
                ? TimeSpan.FromSeconds(t.GetDouble()) : TimeSpan.FromMinutes(5);
            var audit = _audit = new ToolAudit { Removals = RecordRemovals() };
            // From core 0.7.1 rc22 the event of a call the gateway holds carries `arguments` (the text, cut at 8000 characters), `argumentsTruncated`
            // (only when it was cut) and `argumentsSha256` (of the whole text). The entry takes the gateway's hash; else the hash of the text when it
            // was not cut; else none (a cut text without a hash, or an older gateway). The answer carries no hash: the server records its own.
            var sha = GatewayArgumentsHash(value);
            request = request with { ArgumentsSha256 = sha };
            Settled settled;
            try
            {
                settled = await ApproveAsync(request, Rule(value), gatewayWait: true, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_session.StopRequested)
            {
                await DeclineStoppedAsync(approvalId).ConfigureAwait(false);
                throw;
            }
            // The gateway runs the tool: an approved call is recorded as released to it, a refused or unanswered one as it stands.
            audit.NotRun = settled.TimedOut;
            await AuditAsync(request.ToolName, request.ToolClass, "gateway", null, sha, settled.Approved ? "ok" : "denied", audit).ConfigureAwait(false);
            if (settled.TimedOut)
            {
                return; // the gateway expires it on its own
            }
            // The gateway's own wait takes once, chat or always: an answer that also made a grant approves this call once.
            var scope = settled.Scope == ApprovalScopes.Grant ? ApprovalScopes.Once : settled.Scope;
            await AnswerGatewayAsync(approvalId, settled.Approved, scope, null, cancellationToken).ConfigureAwait(false);
            if (!settled.Approved)
            {
                _toolDenied = true;
            }
        }

        /// <summary>A stop while the gateway holds a call for the person: it is told no, once, best effort (it expires the call on its own otherwise).</summary>
        private async Task DeclineStoppedAsync(string approvalId)
        {
            if (Agent.TurnedOff)
            {
                return; // the server ended it with the switch
            }
            try
            {
                using var wait = new CancellationTokenSource(Agent.ApprovalAnswerTimeout);
                await Agent.Backend.AnswerApprovalAsync(approvalId, false, ApprovalScopes.Once, null, wait.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is FadenstackException or HttpRequestException or OperationCanceledException)
            {
                // the gateway expires it on its own
            }
        }

        /// <summary>
        /// The arguments a held call's card shows, from the event's <c>arguments</c> text (core 0.7.1 rc22; capped at 8000 characters there and
        /// here): the members of the JSON object when the text is complete, else the text as one read-only value, with the flag that the card says
        /// it is shortened. Nothing from an older gateway or an empty text. TS: <c>gatewayArguments</c>.
        /// </summary>
        internal static (IReadOnlyDictionary<string, object?> Arguments, bool Shortened) GatewayArguments(JsonElement value)
        {
            var none = (new Dictionary<string, object?>() as IReadOnlyDictionary<string, object?>, false);
            if (ChatWire.Str(value, "arguments") is not { Length: > 0 } text)
            {
                return none;
            }
            var cut = value.TryGetProperty("argumentsTruncated", out var t) && t.ValueKind == JsonValueKind.True;
            if (text.Length > MaxGatewayArgumentsText)
            {
                text = text.Substring(0, MaxGatewayArgumentsText);
                cut = true;
            }
            if (!cut)
            {
                try
                {
                    using var document = JsonDocument.Parse(text);
                    if (document.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var members = new Dictionary<string, object?>();
                        foreach (var member in document.RootElement.EnumerateObject())
                        {
                            members[member.Name] = member.Value.Clone();
                        }
                        return (members, false);
                    }
                }
                catch (JsonException)
                {
                    // not JSON: shown as the text it is
                }
            }
            return (new Dictionary<string, object?> { ["arguments"] = text }, true);
        }

        private const int MaxGatewayArgumentsText = 8000;

        /// <summary>The hash of a held call's arguments, from what the gateway's event says (see the comment at the call).</summary>
        private static string? GatewayArgumentsHash(JsonElement value)
        {
            if (ChatWire.Str(value, "argumentsSha256") is { Length: 64 } given && given.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                return given;
            }
            var cut = value.ValueKind == JsonValueKind.Object && value.TryGetProperty("argumentsTruncated", out var t) && t.ValueKind == JsonValueKind.True;
            return !cut && ChatWire.Str(value, "arguments") is { } text ? AuditChain.ArgumentsSha256(text) : null;
        }

        /// <summary>
        /// Sends the person's answer to a call the gateway holds: a short wait for it, then once more with the same body when
        /// nothing came back (no answer in time, the server unreachable, a proxy's 502, 503 or 504), since an answer lost on the
        /// way leaves the call waiting until the gateway's own timeout (the lost decline, release gate of 14 Nov). A gateway
        /// with <c>approvals.idempotent</c> takes a repeated answer once (core 0.7.1 rc17); an older one answers the repeat of a
        /// taken answer 404, which counts as taken: the stream says which. Any other refusal (409 and the rest) is not retried.
        /// </summary>
        private async Task AnswerGatewayAsync(string approvalId, bool approved, string? scope, string? argumentsSha256, CancellationToken cancellationToken)
        {
            for (var attempt = 0; ; attempt++)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(Agent.ApprovalAnswerTimeout);
                try
                {
                    await Agent.Backend.AnswerApprovalAsync(approvalId, approved, scope, argumentsSha256, wait.Token).ConfigureAwait(false);
                    return;
                }
                catch (Exception e) when (attempt == 0 && !cancellationToken.IsCancellationRequested && Unanswered(e))
                {
                    Log.ApprovalAnswerRetried(Agent.Logger, e.GetType().Name);
                }
                catch (FadenstackApiException e) when (attempt == 1 && (int)e.Status == 404
                    && !Agent.Profile.Features.Contains(IdempotentApprovals))
                {
                    return; // an older gateway: the first try was most likely taken
                }
            }
        }

        /// <summary>The server's feature: a repeated approval answer is taken once (core 0.7.1 rc17).</summary>
        internal const string IdempotentApprovals = "approvals.idempotent";

        /// <summary>No word came back: the answer may or may not have been taken.</summary>
        private static bool Unanswered(Exception e) => e switch
        {
            OperationCanceledException => true, // our short wait
            FadenstackApiException api => (int)api.Status is 502 or 503 or 504,
            FadenstackException => true, // unreachable, or no answer within the transport's time
            _ => false,
        };

        /// <summary>The gateway's word on a call of the agent's own tool, kept until the round's calls are planned.</summary>
        private void Mark(JsonElement value)
        {
            var toolClass = ChatWire.Str(value, "toolClass");
            _marks.Add((Aim.From(value), new GatewayMark(Rule(value), toolClass is null ? null : ToolModes.ParseClass(toolClass),
                ChatWire.Str(value, "message") ?? "", OpenWorld(value))));
        }

        /// <summary>Whether the gateway's word says it holds the tool open-world (<c>openWorld: true</c>; from 0.7.1).</summary>
        private static bool OpenWorld(JsonElement value) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty("openWorld", out var o) && o.ValueKind == JsonValueKind.True;

        /// <summary>
        /// The gateway's tool mode for this turn: the turn's mode is never widened by it, an unknown mode is ignored, and the
        /// tools it hides are refused here too.
        /// </summary>
        private void FollowToolMode(JsonElement value)
        {
            if (ToolModes.ParseMode(ChatWire.Str(value, "effective_tool_mode")) is { } effective)
            {
                _mode = ToolModes.Narrowest(_mode, effective);
            }
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.Array)
            {
                foreach (var name in hidden.EnumerateArray().Where(h => h.ValueKind == JsonValueKind.String))
                {
                    _hidden.Add(name.GetString()!);
                }
            }
        }

        private async Task RunToolAsync(PlannedCall planned, CancellationToken cancellationToken)
        {
            var (call, mark) = (planned.Call, planned.Mark);
            var audit = _audit = new ToolAudit { Removals = RecordRemovals() };
            var tool = Agent.Find(call.Name);
            var source = tool?.Source ?? "host";
            var toolClass = tool is null ? ToolClass.Unknown : Stricter(tool.Class, mark?.ToolClass);
            var arguments = call.Arguments is null
                ? new Dictionary<string, object?>()
                : new Dictionary<string, object?>(call.Arguments);
            // A name the model made up is its words, not ours: only the agent's own tools are named in logs and traces.
            var loggedName = tool?.Name ?? "(unknown)";
            using var activity = AgentTelemetry.Source.StartActivity("execute_tool " + loggedName);
            activity?.SetTag("gen_ai.operation.name", "execute_tool");
            activity?.SetTag("gen_ai.tool.name", loggedName);
            activity?.SetTag("gen_ai.tool.call.id", call.CallId);
            activity?.SetTag("gen_ai.conversation.id", _session.Id);
            await _session.AppendAsync(EntryTypes.ToolStart, _id, new
            {
                call_id = call.CallId, name = call.Name, source, tool_class = toolClass.ToWire(),
            }).ConfigureAwait(false);
            Emit(new ToolCallStarted(call.CallId, call.Name, toolClass, source, arguments));
            var watch = Stopwatch.StartNew();
            string result;
            string outcome;
            string? approval = null;
            var waited = TimeSpan.Zero;
            IReadOnlyList<DataContent> pictures = Array.Empty<DataContent>();
            var hookState = new ToolHookState();
            if (tool is null)
            {
                audit.NotRun = true;
                (result, outcome) = (Agent.IsRefusedPictureTool(call.Name) ? ImagesDisabledResult
                    : Agent.IsGone(call.Name) ? $"{call.Name} is no longer available." : $"Tool '{call.Name}' does not exist here.", "error");
            }
            else if (planned.Denied)
            {
                // The gateway refused the call: the hooks are told, and cannot change it.
                // The mode hides it (the gateway says so, or the mode does): hidden; any other refusal of the gateway is a rule's.
                audit.Decision = planned.Hidden || ToolModes.Decide(_mode, toolClass, tool.OpenWorld == true) == ToolModeDecision.Hidden
                    ? AuditDecisions.Hidden : AuditDecisions.RuleDenied;
                await BeforeToolHooksAsync(hookState, tool, toolClass, call, arguments, ToolPolicyDecision.Refused, cancellationToken).ConfigureAwait(false);
                if (planned.Hidden)
                {
                    _toolDenied = true;
                    await NoticeAsync(new GovernanceNotice
                    {
                        Outcome = "tool_denied", Stage = "tool", Category = "mode", Message = $"'{call.Name}' is not allowed: the gateway hides it in this tool mode.",
                    }).ConfigureAwait(false);
                }
                (result, outcome) = ($"Tool '{call.Name}' is not allowed here.", "denied");
            }
            else if (call.Exception is not null)
            {
                audit.NotRun = true;
                (result, outcome) = ($"Error: the arguments are not valid JSON ({call.Exception.Message}).", "error");
            }
            else if (tool.Scope?.BeforeCall(tool, _session) is { } answered)
            {
                audit.NotRun = true;
                (result, outcome) = (answered, "ok"); // a tool outside the conversation's scope, now switched on
            }
            else
            {
                try
                {
                    (result, outcome, waited, pictures, approval) = await DecideAndRunAsync(tool, toolClass, mark, call, arguments, hookState, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await AuditAsync(tool.Name, toolClass, source, tool.Server, ArgumentsHash(call), "error", audit, cancelled: true)
                        .ConfigureAwait(false);
                    await AfterToolHooksAsync(hookState, tool, call, HookOutcome.Cancelled, watch.Elapsed, null, cancellationToken).ConfigureAwait(false);
                    throw;
                }
            }
            if (pictures.Count > 0)
            {
                if (Agent.SeesPictures)
                {
                    _pictures[call.CallId] = pictures;
                    _newestPicture = call.CallId;
                }
                else
                {
                    result += (result.Length > 0 ? "\n" : "") + "(The model cannot see pictures: the picture was not sent.)";
                }
            }
            watch.Stop();
            // The tool's own time: the user's time on the approval card is reported apart (ApprovalDecidedEvent).
            var ran = watch.Elapsed > waited ? watch.Elapsed - waited : TimeSpan.Zero;
            if (tool is not null)
            {
                await AfterToolHooksAsync(hookState, tool, call, outcome switch { "ok" => HookOutcome.Ok, "denied" => HookOutcome.Denied, _ => HookOutcome.Error },
                    ran, result, cancellationToken).ConfigureAwait(false);
            }
            var argumentsSha256 = ArgumentsHash(call);
            if (outcome == "error")
            {
                // The same call failing again (S-B): from the second failure on, its result says to change the arguments or the approach. The
                // same call twice in one round counts once: the model had not seen the first failure when it made the second.
                var key = call.Name + "\n" + argumentsSha256;
                var (failures, last) = _failures.TryGetValue(key, out var before) ? before : (0, -1);
                if (last != _rounds)
                {
                    failures++;
                    _failures[key] = (failures, _rounds);
                    if (failures >= 2)
                    {
                        result += (result.Length > 0 ? "\n" : "") + RepeatedFailureNote(failures);
                        Log.RepeatedFailure(Agent.Logger, _id, loggedName, failures);
                    }
                }
            }
            await _session.AppendAsync(EntryTypes.ToolComplete, _id, new
            {
                call_id = call.CallId, name = call.Name, source, result, outcome,
                duration_ms = (long)ran.TotalMilliseconds, origin = "client", pictures = pictures.Count,
                // A hook's notes (short, bounded), kept here in the device's own transcript and never sent to the server.
                notes = hookState.Notes.Count == 0 ? null : hookState.NotesByKey(),
            }).ConfigureAwait(false);
            Emit(new ToolCallCompleted(call.CallId, call.Name, source, outcome, result, ran) { Pictures = pictures });
            RecordToolCall(activity, loggedName, toolClass.ToWire(), source, outcome, approval ?? "none", ran, waited);
            await AuditAsync(loggedName, toolClass, source, tool?.Server, argumentsSha256, outcome, audit).ConfigureAwait(false);
            if (tool is not null)
            {
                Agent.Reporter.Add(new ToolExecutedEvent
                {
                    ConversationId = _session.Id, Tool = call.Name, Source = source, Server = tool.Server,
                    DurationMs = (long)ran.TotalMilliseconds, Outcome = outcome,
                    ArgumentsSha256 = Agent.SendsArgumentsHash ? argumentsSha256 : null,
                });
            }
        }

        /// <summary>What a finished tool call leaves: its span's tags, the metrics, and a log line (names, class, outcome, times).</summary>
        private void RecordToolCall(Activity? activity, string tool, string toolClass, string source, string outcome, string approval,
            TimeSpan ran, TimeSpan waited)
        {
            activity?.SetTag("fadenstack.tool.class", toolClass);
            activity?.SetTag("fadenstack.tool.source", source);
            activity?.SetTag("fadenstack.tool.outcome", outcome);
            activity?.SetTag("fadenstack.approval", approval);
            activity?.SetTag("fadenstack.approval.wait_ms", (long)waited.TotalMilliseconds);
            if (outcome == "error")
            {
                activity?.SetStatus(ActivityStatusCode.Error);
            }
            var (classTag, outcomeTag) = (new KeyValuePair<string, object?>("class", toolClass), new KeyValuePair<string, object?>("outcome", outcome));
            AgentTelemetry.ToolCalls.Add(1, classTag, outcomeTag);
            AgentTelemetry.ToolDuration.Record(ran.TotalMilliseconds, classTag, outcomeTag);
            Log.ToolCall(Agent.Logger, tool, toolClass, source, outcome, approval, (long)ran.TotalMilliseconds);
        }

        /// <summary>
        /// Asks if the mode, an admin's rule or the agent's contract says so, then runs the tool; also returns how long the
        /// asking took and what let the call through (null: nothing needed approval, or it was declined).
        /// <paramref name="toolClass"/> is the stricter of the tool's own and the gateway's, and so is the open-world mark (either
        /// makes the call open-world, which asks below Auto: <see cref="ToolModes.Decide"/>). The contract's
        /// <see cref="AgentTool.Approval"/> goes on top of the mode, as the gateway puts it: <c>always</c> asks every time,
        /// like a rule; <c>ask</c> asks where the mode would run; <c>never</c> runs a read or write tool the mode would ask
        /// about, unless a rule asks. None of them shows a tool the mode hides.
        /// </summary>
        private async Task<(string Result, string Outcome, TimeSpan Waited, IReadOnlyList<DataContent> Pictures, string? Approval)> DecideAndRunAsync(
            AgentTool tool, ToolClass toolClass, GatewayMark? mark, FunctionCallContent call, Dictionary<string, object?> arguments,
            ToolHookState hookState, CancellationToken cancellationToken)
        {
            var asking = Stopwatch.StartNew();
            PreparedHostPolicy? policy = null;
            if (_command is null && tool.Source == "host" && Agent.HostToolPolicyChecks)
            {
                // The server's word on this call, fresh, before the person is asked (host_tools.dispatch_check). Anything but a
                // clear answer stops the call: nothing falls back to the policy cached in the profile.
                try
                {
                    await Agent.RefreshPolicyAsync(cancellationToken).ConfigureAwait(false);
                    var inputJson = CommandJson.Of(arguments);
                    var prepared = await Agent.Backend.CheckHostToolAsync(
                        CheckOf(tool, inputJson, HostToolOrigin.ModelTool, call.CallId, HostToolPhase.Prepare, null), cancellationToken).ConfigureAwait(false);
                    if (Agent.Profile.Principal is not { } principal || prepared.Principal != principal)
                    {
                        throw new FadenstackException("The host call's authenticated identity changed.");
                    }
                    if (prepared.Decision == HostToolVerdict.Deny)
                    {
                        _toolDenied = true;
                        _audit.Decision = AuditDecisions.RuleDenied;
                        await BeforeToolHooksAsync(hookState, tool, toolClass, call, arguments, ToolPolicyDecision.Refused, cancellationToken).ConfigureAwait(false);
                        await NoticeAsync(new GovernanceNotice { Outcome = "tool_denied", Stage = "tool", Message = prepared.Message }).ConfigureAwait(false);
                        return (prepared.Message, "denied", TimeSpan.Zero, Array.Empty<DataContent>(), null);
                    }
                    policy = new PreparedHostPolicy(prepared, inputJson, Agent.ApprovalControls);
                    toolClass = Stricter(toolClass, prepared.ToolClass);
                    _mode = ToolModes.Narrowest(ToolModes.Narrowest(_mode, _session.EffectiveToolMode), prepared.EffectiveToolMode);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e) when (EndsTurn(e))
                {
                    throw; // the sign-in ended or the agent is off: not "an error result" the loop goes on after
                }
                catch (Exception e)
                {
                    _audit.NotRun = true; // the server's word could not be had: the call did not go on
                    return ($"Error: {e.Message}", "error", TimeSpan.Zero, Array.Empty<DataContent>(), null);
                }
            }
            var openWorld = tool.OpenWorld == true || mark is { OpenWorld: true };
            var decided = ToolModes.Decide(_mode, toolClass, openWorld);
            if (decided == ToolModeDecision.Hidden)
            {
                _toolDenied = true;
                _audit.Decision = AuditDecisions.Hidden;
                await BeforeToolHooksAsync(hookState, tool, toolClass, call, arguments, ToolPolicyDecision.Refused, cancellationToken).ConfigureAwait(false);
                var why = $"the tool mode is {_mode.ToWire()}";
                await NoticeAsync(new GovernanceNotice { Outcome = "tool_denied", Stage = "tool", Category = "mode", Message = $"'{tool.Name}' is not allowed: {why}." }).ConfigureAwait(false);
                return ($"Tool '{tool.Name}' is not allowed here: {why}.", "denied", TimeSpan.Zero, Array.Empty<DataContent>(), null);
            }
            if (_command is not null && CheckArguments(tool.Function.JsonSchema, ArgumentsElement(arguments)) is { } invalid)
            {
                return ($"Error: {invalid}", "error", TimeSpan.Zero, Array.Empty<DataContent>(), null);
            }
            var always = tool.Approval == "always";
            var centralRule = policy?.Decision.RequiredByRule == true;
            var rule = mark is { Rule: true } || always || centralRule;
            if (tool.Approval == "ask")
            {
                decided = ToolModeDecision.Ask;
            }
            else if (tool.Approval == "never" && toolClass is ToolClass.Read or ToolClass.Write)
            {
                decided = ToolModeDecision.Run;
            }
            string? approval = null;
            // In Bypass the device reports what ran without the person's answer, as the gateway records it (L-61): what the
            // mode ran, and what the turn's own Bypass grant settled. A call the person answered is recorded as an answer
            // (L-60); one a time or work grant settled belongs to that grant.
            var unanswered = true;
            (string GrantId, ApprovalRequest Request)? coveredBy = null;
            var centralAsks = policy?.Decision.Decision == HostToolVerdict.Ask;
            // The hooks speak last, after the policy: a hook can make the call stricter (ask, deny) and nothing else. Its answer is never
            // read as an approval: `rule` only ever goes from false to true here, and a deny returns before the call can run (ASVS 5.0 V8).
            // A hook's Ask is a rule of its own whatever the policy said (0.3.1): the person is asked about this very call, and nothing
            // standing answers it (no "for this chat", no "always", no grant; a delegation's caller is told it asks every time).
            var hookAsks = false;
            string? hookReason = null;
            var policySays = rule || decided == ToolModeDecision.Ask || centralAsks ? ToolPolicyDecision.Asks : ToolPolicyDecision.Runs;
            if (_command is null)
            {
                var hooked = await BeforeToolHooksAsync(hookState, tool, toolClass, call, arguments, policySays, cancellationToken).ConfigureAwait(false);
                if (hooked.Deny)
                {
                    _toolDenied = true;
                    _audit.Decision = AuditDecisions.RuleDenied;
                    return ($"'{tool.Name}' was declined by the app ({hooked.Reason ?? "declined by the app"}).", "denied", TimeSpan.Zero,
                        Array.Empty<DataContent>(), null);
                }
                if (hooked.Ask)
                {
                    (rule, hookAsks, hookReason) = (true, true, hooked.Reason);
                }
            }
            // A command asks inside its own check (InvokeCommandAsync), once the server has said whether it must.
            if (_command is null && (rule || decided == ToolModeDecision.Ask || centralAsks))
            {
                var asked = new ApprovalRequest
                {
                    SessionId = _session.Id,
                    TurnId = _id,
                    CallId = call.CallId,
                    ToolName = tool.Name,
                    ToolClass = toolClass,
                    Source = tool.Source,
                    Server = tool.Server,
                    ReadOnlyHint = tool.ReadOnlyHint,
                    DestructiveHint = tool.DestructiveHint,
                    Reason = hookAsks ? hookReason ?? $"The app asks before it uses '{tool.Name}'."
                        : mark is { Rule: true } ? mark.Message
                        : centralRule || (centralAsks && decided != ToolModeDecision.Ask) ? policy!.Decision.Message
                        : always ? $"This agent asks every time before it uses '{tool.Name}'."
                        : tool.Approval == "ask" ? $"This agent asks before it uses '{tool.Name}'."
                        : toolClass == ToolClass.Unknown ? "Nobody has said what this tool does."
                        : openWorld && ToolModes.Decide(_mode, toolClass) == ToolModeDecision.Run
                            ? $"What '{tool.Name}' is given leaves the organisation; the tool mode is {_mode.ToWire()}."
                        : $"'{tool.Name}' is {toolClass.ToWire()}; the tool mode is {_mode.ToWire()}.",
                    Arguments = arguments,
                    OpenWorld = openWorld,
                    ArgumentsSha256 = ArgumentsHash(call),
                };
                var settled = await ApproveAsync(asked, rule, gatewayWait: false, null, cancellationToken,
                    tool.Describe is null ? null : () => DescribeTargetAsync(tool, arguments, cancellationToken), hooked: (hookState, hookAsks),
                    undoable: UndoableOf(tool, toolClass, arguments, cancellationToken), own: tool).ConfigureAwait(false);
                if (!settled.Approved)
                {
                    _toolDenied = true;
                    // The reason is the person's own text (sdk/51 F08 §3): not fenced as untrusted data, but cut and cleaned.
                    var reason = ApprovalDecision.CleanReason(settled.Reason) is { } r ? $" Their reason: {r}" : "";
                    // Scoped to this one call and binding (owner, 21 Nov 2026, after the lanes' runs: "The user declined to run 'x'." read
                    // as "the tool is off" and ended the task); LangChain's proven form. Model-facing, English, byte-stable.
                    return (Declined(tool.Name) + reason, "denied", asking.Elapsed, Array.Empty<DataContent>(), null);
                }
                approval = KindOf(settled.Scope, rule);
                unanswered = settled.Scope == ApprovalScopes.Grant && settled.GrantId == BypassGrant;
                coveredBy = settled.CoveredBy is { } grant ? (grant, asked) : null;
            }
            if (_audit.Decision == AuditDecisions.None)
            {
                // Nothing asked and nothing stood in the way: the server's rule said run, or the tool mode did.
                _audit.Decision = policy?.Decision.Decision == HostToolVerdict.Run ? AuditDecisions.RuleAllowed : AuditDecisions.Mode;
            }
            var askedFor = asking.Elapsed;
            using var services = new ToolServices(Agent.Settings.ToolServices);
            try
            {
                var invocation = new ToolInvocation(tool, call, new AIFunctionArguments(arguments) { Services = services }, _session.Id, _id,
                    Agent, (type, data) => _session.AppendAsync(type, _id, data), NoticeAsync, _session, ArgumentsHash(call));
                services.Bind(invocation);
                if (BypassGrant is not null && unanswered)
                {
                    _bypassRan.Add(call.CallId); // it runs: the device reports it, whatever it returns
                }
                var value = await Invoker(policy, coveredBy)(invocation, cancellationToken).ConfigureAwait(false);
                var (text, pictures) = ToolResults.Split(call.CallId, value);
                return (text, "ok", askedFor + _commandWaited, pictures, approval);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (EndsTurn(e))
            {
                throw; // as at the check above
            }
            catch (CommandDenied e)
            {
                return (e.Message, "denied", askedFor + _commandWaited, Array.Empty<DataContent>(), approval);
            }
            catch (Exception e) when (ImagesDisabledIn(e))
            {
                // The server turned image generation off (core 0.7.1): the model is told in English and not to retry, the person
                // gets the owner's note once per turn (the panel words it in their language), and the picture tools go from the next round.
                Agent.MarkImagesRefused();
                if (!_imagesNoticed)
                {
                    _imagesNoticed = true;
                    await NoticeAsync(new GovernanceNotice
                    {
                        Outcome = "images_disabled", Stage = "tool", Category = "images", Message = ImagesDisabledNote,
                    }).ConfigureAwait(false);
                }
                return (ImagesDisabledResult, "error", askedFor + _commandWaited, Array.Empty<DataContent>(), approval);
            }
            catch (Exception e)
            {
                return ($"Error: {e.Message}", "error", askedFor + _commandWaited, Array.Empty<DataContent>(), approval);
            }
        }

        private bool _imagesNoticed;

        /// <summary>What the model reads when a tool's picture was refused with <c>images_disabled</c>.</summary>
        internal const string ImagesDisabledResult = "Image generation is turned off in this version (EU AI Act, Article 5). Do not try again.";

        /// <summary>The owner's note, in English: for a host that shows <see cref="GovernanceNotice.Message"/> as it is (the panel words it in the person's language).</summary>
        internal const string ImagesDisabledNote = "Image generation is turned off in this version. From 2 December 2026 the EU AI Act (Article 5) requires safeguards against generating harmful images, and this version does not have them yet. Image generation will return in a later version, with those safeguards.";

        private static bool ImagesDisabledIn(Exception e)
        {
            for (var inner = e; inner is not null; inner = inner.InnerException)
            {
                if (inner is FadenstackApiException { IsImagesDisabled: true })
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// The newest picture a tool returned in this turn goes back with that tool's result; older ones are left out,
        /// their text stays. Pictures are never in the transcript, so later turns carry none.
        /// </summary>
        private void AttachNewestPicture(IList<ChatMessage> history)
        {
            if (_newestPicture is null || !_pictures.TryGetValue(_newestPicture, out var pictures))
            {
                return;
            }
            for (var i = history.Count - 1; i >= 0; i--)
            {
                var message = history[i];
                if (message.Role == ChatRole.Tool && message.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == _newestPicture))
                {
                    foreach (var picture in pictures)
                    {
                        message.Contents.Add(picture);
                    }
                    return;
                }
            }
        }

        /// <summary>What the audit log says of the call being run: the decision, its scope, and whether the call never got as far as running.</summary>
        private sealed class ToolAudit
        {
            internal string Decision { get; set; } = AuditDecisions.None;

            internal string? Scope { get; set; }

            internal bool NotRun { get; set; }

            /// <summary>How often the record had been removed when the call began, or when the person answered for it (<see cref="ChatRemovals"/>).</summary>
            internal int Removals { get; set; }
        }

        private int RecordRemovals() => ChatRemovals.Count(Agent.AuditFolder, null);

        /// <summary>
        /// Writes the call's entry in the person's audit log (sdk/51 8.10): the decision, the scope, the outcome, and the hash of the
        /// arguments' text -- never the arguments, the result or any text. Never breaks the turn: a log that cannot be written is
        /// logged by its kind, the call goes on, and the next verify reports the gap (ASVS 5.0 V16). A call that was running when the person
        /// removed the record is not written into the new one; a call the person allowed after that is.
        /// </summary>
        private async Task AuditAsync(string tool, ToolClass toolClass, string source, string? server, string? argumentsSha256, string outcome,
            ToolAudit audit, bool cancelled = false)
        {
            try
            {
                var record = new AuditRecord
                {
                    App = Agent.AppName, Agent = Agent.Slug, Chat = _session.Id, Turn = _id, Tool = tool, Class = toolClass.ToWire(),
                    Source = source, Server = server, Decision = audit.Decision, Scope = audit.Scope, ArgumentsSha256 = argumentsSha256,
                    Outcome = cancelled ? AuditOutcomes.Cancelled
                        : audit.NotRun || (outcome == "error" && audit.Decision == AuditDecisions.None) ? AuditOutcomes.NotRun
                        : outcome switch
                        {
                            "ok" => AuditOutcomes.Ran,
                            "denied" => AuditOutcomes.Refused,
                            _ => AuditOutcomes.Failed,
                        },
                };
                await ChatRemovals.WriteAsync(Agent.AuditFolder, null, audit.Removals, async () =>
                {
                    await Agent.PruneAuditIfDueAsync().ConfigureAwait(false);
                    await Agent.Audit.AppendAsync(record, CancellationToken.None).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.AuditNotWritten(Agent.Logger, e.GetType().Name);
            }
        }

        /// <summary>
        /// The hash of a call's arguments text for the audit log and the events: for a call of the model, its <c>function.arguments</c>
        /// string as the stream carried it (or, from a provider that hands over parsed arguments only, the JSON this SDK writes back); for
        /// a person's own command, the canonical command JSON the server's check also sees.
        /// </summary>
        private string ArgumentsHash(FunctionCallContent call) => AuditChain.ArgumentsSha256(_commandJson ?? ChatWire.ArgumentsText(call));

        /// <summary>What the model is told when the person said no to one call (sdk 0.3.1-rc.4); the person's reason follows it.</summary>
        internal static string Declined(string tool) =>
            $"The person declined this call of '{tool}' and it was not run. Do not retry this call unless the person asks for it.";

        /// <summary>The audit scope of an approval's scope: <c>grant</c> is a grant for a time; a work or Bypass grant has none.</summary>
        private string? AuditScopeOf(string? scope, string? grantId) => scope switch
        {
            ApprovalScopes.Once => AuditScopes.Once,
            ApprovalScopes.Chat => AuditScopes.Chat,
            ApprovalScopes.Always => AuditScopes.Always,
            ApprovalScopes.Grant => grantId is not null && Agent.Grants.Find(grantId) is { Kind: GrantKinds.Time } ? AuditScopes.Time : null,
            _ => null,
        };

        /// <summary>What the hooks saw of one tool call, so the after-hooks match the before-hooks.</summary>
        private sealed class ToolHookState
        {
            internal bool Called { get; set; }

            internal ToolPolicyDecision Decision { get; set; }

            internal ToolClass Class { get; set; }

            internal List<KeyValuePair<string, string>> Notes { get; } = new();

            internal Dictionary<string, string> NotesByKey()
            {
                var notes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var note in Notes)
                {
                    notes[note.Key] = note.Value;
                }
                return notes;
            }
        }

        /// <summary>
        /// Tells the before-tool hooks about a call, after the policy decided. For a call the policy refused the hooks only watch: their
        /// answers are dropped (<see cref="HookRunner.BeforeToolAsync"/>). A person's own command is not hooked.
        /// </summary>
        private async Task<ToolHookAnswer> BeforeToolHooksAsync(ToolHookState state, AgentTool tool, ToolClass toolClass, FunctionCallContent call,
            Dictionary<string, object?> arguments, ToolPolicyDecision decision, CancellationToken cancellationToken)
        {
            var hooks = Agent.Hooks;
            if (!hooks.Any || _command is not null)
            {
                return ToolHookAnswer.GoOn;
            }
            (state.Called, state.Decision, state.Class) = (true, decision, toolClass);
            var answer = await hooks.BeforeToolAsync(new ToolCallContext(Agent.Slug, _session.Id, _id, tool.Name, tool.Source, tool.Server, toolClass,
                call.CallId, new Dictionary<string, object?>(arguments), ArgumentsHash(call), decision), decision != ToolPolicyDecision.Refused, cancellationToken)
                .ConfigureAwait(false);
            state.Notes.AddRange(answer.Notes);
            return answer;
        }

        private async Task AfterToolHooksAsync(ToolHookState state, AgentTool tool, FunctionCallContent call, HookOutcome outcome, TimeSpan ran,
            string? result, CancellationToken cancellationToken)
        {
            if (!state.Called)
            {
                return;
            }
            await Agent.Hooks.AfterToolAsync(new ToolCallResult(Agent.Slug, _session.Id, _id, tool.Name, tool.Source, tool.Server, state.Class,
                call.CallId, state.Decision, outcome, ran, tool.Source == "host" ? result : null), cancellationToken).ConfigureAwait(false);
        }

        /// <summary>How long a tool may take to say what a call acts on before the card is shown without it.</summary>
        private static readonly TimeSpan DescribeTimeout = TimeSpan.FromSeconds(3);

        /// <summary>What the card shows of a target at most.</summary>
        private const int MaxTargetChars = 300;

        /// <summary>
        /// What the call acts on, as the tool says (one line, clipped), or null: a tool that fails or takes too long only
        /// leaves the card with the arguments. A stopped turn stops here too.
        /// </summary>
        private static async Task<string?> DescribeTargetAsync(AgentTool tool, Dictionary<string, object?> arguments, CancellationToken cancellationToken)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(DescribeTimeout);
            string? text;
            try
            {
                var describing = tool.Describe!(new Dictionary<string, object?>(arguments), limit.Token);
                var late = Task.Delay(Timeout.Infinite, limit.Token);
                if (await Task.WhenAny(describing, late).ConfigureAwait(false) != describing)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return null;
                }
                text = await describing.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                limit.Cancel(); // ends the wait above
            }
            var line = text is null ? "" : Regex.Replace(text, @"\s+", " ").Trim();
            if (line.Length == 0)
            {
                return null;
            }
            return line.Length > MaxTargetChars ? line.Substring(0, MaxTargetChars - 1) + "…" : line;
        }

        /// <summary>
        /// Asks the app's own destructive tool whether this call can be undone (<see cref="AgentTool.Undoable"/>); null for every other
        /// tool, which never says so (an MCP server's hint included).
        /// </summary>
        private static Func<Task<bool>>? UndoableOf(AgentTool tool, ToolClass toolClass, Dictionary<string, object?> arguments,
            CancellationToken cancellationToken) =>
            tool.Undoable is null || tool.Source != KeptDestructiveApprovals.HostSource || toolClass != ToolClass.Destructive ? null
                : () => UndoableAsync(tool, arguments, cancellationToken);

        /// <summary>
        /// What the tool says of this call, or false: a failure, or no answer within 3 seconds, means it cannot be undone, so the call
        /// asks. The tool is asked on a thread-pool thread, so one that blocks cannot hold the turn past the time; an answer that comes
        /// after it counts as none. A stopped turn stops here too.
        /// </summary>
        private static async Task<bool> UndoableAsync(AgentTool tool, Dictionary<string, object?> arguments, CancellationToken cancellationToken)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(DescribeTimeout);
            try
            {
                var copy = new Dictionary<string, object?>(arguments);
                var asking = Task.Run(() => tool.Undoable!(copy, limit.Token), limit.Token);
                var late = Task.Delay(Timeout.Infinite, limit.Token);
                if (await Task.WhenAny(asking, late).ConfigureAwait(false) != asking || limit.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return false;
                }
                return await asking.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                limit.Cancel(); // ends the wait above
            }
        }

        private ToolInvoker Invoker(PreparedHostPolicy? policy = null, (string GrantId, ApprovalRequest Request)? coveredBy = null)
        {
            ToolInvoker invoker = async (i, ct) =>
            {
                if (_command is not null)
                {
                    return await InvokeCommandAsync(i, ct).ConfigureAwait(false);
                }
                // The grant that settled the call is read from the server again as the call goes out, with the arguments the
                // tool gets (F04 R4): one ended, paused or run out meanwhile -- the marker's Stop, an admin, the kill switch --
                // runs nothing (ASVS 5.0 8.3.2: a change to what authorisation rests on applies at once).
                if (coveredBy is { } covered && (await HeldAsync(covered.GrantId, covered.Request with
                    {
                        Arguments = i.Arguments.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal),
                    }, gatewayHeld: false, ct).ConfigureAwait(false)).GrantId is null)
                {
                    throw new InvalidOperationException("The server-held grant changed or no longer covers this call. Review a new call.");
                }
                if (policy is not null)
                {
                    await CheckHostDispatchAsync(i, policy, ct).ConfigureAwait(false);
                }
                return await i.Tool.Function.InvokeAsync(i.Arguments, ct).ConfigureAwait(false);
            };
            var stages = Agent.Settings.ToolStages;
            for (var s = stages.Count - 1; s >= 0; s--)
            {
                var stage = stages[s];
                var next = invoker;
                invoker = (i, ct) => stage.InvokeAsync(i, next, ct);
            }
            return invoker;
        }

        /// <summary>
        /// Settles a call that needs approval, first that applies: an admin's rule or a tool that asks every time asks (once
        /// only, even in Bypass); a grant the gateway said covers the call (<c>faden.grant_used</c>) and the server, asked
        /// again, still holds approves (38 §6, the second line; read once more as the call goes out) -- in Bypass a
        /// destructive or unclassified call too, under the
        /// conversation's Bypass grant while the turn runs in Bypass, but never when <paramref name="gatewayWait"/> says the
        /// gateway holds the call for the person (only the server may skip its own question); a destructive or unclassified tool asks (once only),
        /// unless the person let the app's own destructive tool run without asking and the tool says this call can be undone
        /// (<paramref name="undoable"/>, asked once per call; <see cref="KeptDestructiveApprovals"/>);
        /// what the user allowed always, then what they allowed for this chat, approves; else the user is asked, and
        /// may allow once, for this chat, always, or for a time (a grant the server holds) -- as far as the agent allows those
        /// (its <c>standing</c>). Every outcome goes in the transcript and the server's record, with what let the call
        /// through. <paramref name="target"/> is read only when the user is asked: what the call acts on, for the card.
        /// <paramref name="hooked"/>: the hooks saw the call, so they are told when the user is asked
        /// (<see cref="IAgentApprovalHooks.ApprovalRequestedAsync"/>) and how it was decided (<see cref="IAgentApprovalHooks.ApprovalDecidedAsync"/>,
        /// exactly once, before the call runs). <paramref name="undoable"/>: whether the app's own destructive tool can undo this call; null
        /// for any other tool. The card shows the same answer. <paramref name="own"/>: the tool the model called, for a kept approval;
        /// null on every other path, where none counts.
        /// </summary>
        private async Task<Settled> ApproveAsync(ApprovalRequest request, bool rule, bool gatewayWait, TimeSpan? timeout,
            CancellationToken cancellationToken, Func<Task<string?>>? target = null, bool individual = false,
            (ToolHookState State, bool AskedByHook)? hooked = null, Func<Task<bool>>? undoable = null, AgentTool? own = null)
        {
            var (name, toolClass) = (request.ToolName, request.ToolClass);
            // An individual call (a person's own command) is asked about on its own: no grant, no standing approval, none offered.
            var open = !rule && !individual && !AsksEveryTime(toolClass);
            // An open-world call below Auto is approved for this conversation at most: "always" and a time grant do not answer it
            // and are not offered (F08 §4). A grant the server says covers it still does: the grant is the server's.
            var always = open && !ToolModes.ConversationOnly(_mode, request.OpenWorld) && Offers(ApprovalScopes.Always);
            var (granted, leadsOutside) = rule || individual ? (null, null) : await CoveredByGrantAsync(request, gatewayWait, cancellationToken).ConfigureAwait(false);
            // What the tool says of this call is asked at most once: for a kept approval, then for the card.
            bool? canUndo = null;
            Func<Task<bool>>? undo = undoable is null ? null : async () => canUndo ??= await undoable().ConfigureAwait(false);
            var standing = rule || individual ? null
                : granted is not null ? ApprovalScopes.Grant
                // A destructive call the person let run without asking, on the app's settings page, that can be undone (sdk/38 §4.2).
                : !open ? (await KeptDestructiveApprovals.CoversAsync(Agent.KeepsDestructiveApprovals, Offers(ApprovalScopes.Always), Agent.ApprovalStore,
                    Agent.Slug, own, Agent.ContractApproval(name), Agent.NameContested(name), request,
                    held: rule || individual || gatewayWait || _session.Delegated, undo)
                    .ConfigureAwait(false) ? ApprovalScopes.Always : null)
                : always && await ApprovedAlwaysAsync(name, toolClass, request.Source, request.Server).ConfigureAwait(false) ? ApprovalScopes.Always
                : Offers(ApprovalScopes.Chat) && _session.ApprovedForChat(name, request.Source, request.Server) ? ApprovalScopes.Chat
                : null;
            if (standing is not null)
            {
                (_audit.Decision, _audit.Scope) = (standing == ApprovalScopes.Grant ? AuditDecisions.ServerGrant : AuditDecisions.SavedApproval,
                    AuditScopeOf(standing, granted));
                await RecordAsync(request, standing, asked: false, rule, timedOut: false, waitedMs: null, granted).ConfigureAwait(false);
                return new Settled(true, false, null, standing, granted, CoveredBy: granted);
            }
            var described = target is null ? null : await target().ConfigureAwait(false);
            var canUndoThis = undo is not null && await undo().ConfigureAwait(false);
            var grants = Agent.Grants;
            var durations = open && toolClass is ToolClass.Read or ToolClass.Write && grants.Offers("time")
                && !ToolModes.ConversationOnly(_mode, request.OpenWorld) ? grants.Choices : Array.Empty<TimeSpan>();
            request = request with
            {
                CanAllowForSession = open && Offers(ApprovalScopes.Chat), CanAllowAlways = always,
                GrantDurations = durations, RequiredByRule = rule, Target = described, LeadsOutside = leadsOutside, Undoable = canUndoThis,
            };
            Emit(new ApprovalRequested(request));
            // The hooks that saw the call learn which call the card is for, and how it was decided: exactly once, before the call runs,
            // and Cancelled when the asking ends without an answer (a stop, a handler that failed). They only watch: nothing they do
            // changes the answer (ASVS 5.0 V8).
            var told = hooked is { State.Called: true } h
                ? new ToolApprovalContext(Agent.Slug, _session.Id, _id, name, request.Source, request.Server, toolClass, request.CallId,
                    request.ArgumentsSha256 ?? "", h.AskedByHook)
                : null;
            var (outcome, allowed) = (ApprovalOutcome.Cancelled, (string?)null);
            var heard = new List<IAgentHooks>(); // the hooks told of the card: only they are told how it ended
            try
            {
                if (told is not null)
                {
                    await Agent.Hooks.ApprovalRequestedAsync(told, heard, cancellationToken).ConfigureAwait(false);
                }
                var settled = await AskAsync(request, rule, timeout, durations, cancellationToken).ConfigureAwait(false);
                (outcome, allowed) = (settled.Approved ? ApprovalOutcome.Allowed : settled.TimedOut ? ApprovalOutcome.TimedOut : ApprovalOutcome.Denied,
                    settled.Scope);
                return settled;
            }
            finally
            {
                if (told is not null)
                {
                    await Agent.Hooks.ApprovalDecidedAsync(new ToolApprovalResult(told, outcome, allowed), heard, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Asks the user (the approval handler) about <paramref name="request"/> and settles the answer: what <see cref="ApproveAsync"/>
        /// does once nothing standing answered. The answer is what the request offered, and nothing more.
        /// </summary>
        private async Task<Settled> AskAsync(ApprovalRequest request, bool rule, TimeSpan? timeout, IReadOnlyList<TimeSpan> durations,
            CancellationToken cancellationToken)
        {
            var (name, toolClass) = (request.ToolName, request.ToolClass);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout is { } t)
            {
                limit.CancelAfter(t);
            }
            var watch = Stopwatch.StartNew();
            ApprovalDecision? decision;
            try
            {
                decision = await (_session.Approvals ?? Agent.Settings.Approvals).RequestAsync(request, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                decision = null; // the time ran out
            }
            catch (OperationCanceledException) when (_session.StopRequested)
            {
                // "Stop" (the chat's, or Stop everything) while the person was asked: the answer is no, in the transcript and the record.
                await RecordAsync(request, null, asked: true, rule, timedOut: false, (long)watch.Elapsed.TotalMilliseconds, reason: "Stopped.")
                    .ConfigureAwait(false);
                Emit(new ApprovalDecided(request, ApprovalDecision.Deny("Stopped.")));
                throw;
            }
            var waited = (long)watch.Elapsed.TotalMilliseconds;
            if (decision is { Approved: true })
            {
                _audit.Removals = RecordRemovals(); // a yes given after "Remove my data" is a new one, and so is what it allows; a no, or no answer, does nothing new
            }
            // What the request offered, and nothing more: a handler cannot widen it.
            var scope = decision is not { Approved: true } ? null
                : decision.ForTime is { } d && durations.Contains(d) ? ApprovalScopes.Grant
                : decision.Always && request.CanAllowAlways ? ApprovalScopes.Always
                : decision.ForSession && request.CanAllowForSession ? ApprovalScopes.Chat
                : ApprovalScopes.Once;
            string? grantId = null;
            int? confirmed = null; // the minutes the server confirmed, which may be fewer than the person picked
            if (scope == ApprovalScopes.Grant)
            {
                var made = await GrantForTimeAsync(name, decision!.ForTime!.Value, cancellationToken).ConfigureAwait(false);
                grantId = made?.Id;
                confirmed = made is null ? null : Math.Max(1, (int)Math.Ceiling(made.RemainingS / 60.0));
                scope = made is null ? ApprovalScopes.Once : scope;
            }
            if (scope == ApprovalScopes.Always && !await KeepAlwaysAsync(name, toolClass, request.Source, request.Server).ConfigureAwait(false))
            {
                scope = ApprovalScopes.Once;
            }
            if (scope == ApprovalScopes.Chat)
            {
                _session.ApproveForChat(name, request.Source, request.Server);
            }
            var minutes = scope == ApprovalScopes.Grant ? (int?)decision!.ForTime!.Value.TotalMinutes : null;
            _audit.Decision = decision is null ? AuditDecisions.AskedTimeout
                : scope is null ? ((_session.Approvals ?? Agent.Settings.Approvals) is DenyAllApprovals ? AuditDecisions.Floor : AuditDecisions.AskedDenied)
                : AuditDecisions.AskedApproved;
            _audit.Scope = AuditScopeOf(scope, grantId);
            await RecordAsync(request, scope, asked: true, rule, timedOut: decision is null, waited, grantId, minutes, confirmed,
                scope is null ? ApprovalDecision.CleanReason(decision?.Reason) : null).ConfigureAwait(false);
            Emit(new ApprovalDecided(request, decision is null ? ApprovalDecision.Deny("No answer in time.")
                : scope == ApprovalScopes.Grant ? ApprovalDecision.ApproveFor(TimeSpan.FromMinutes(confirmed!.Value))
                : scope == ApprovalScopes.Always ? ApprovalDecision.ApproveAlways()
                : scope == ApprovalScopes.Chat ? ApprovalDecision.ApproveForSession()
                : scope == ApprovalScopes.Once ? ApprovalDecision.Approve()
                : decision));
            return new Settled(scope is not null, decision is null, decision?.Reason, scope, grantId);
        }

        /// <summary>Whether the agent allows the standing approval <paramref name="scope"/> (<c>chat</c>, <c>always</c>); any, from an older server.</summary>
        private bool Offers(string scope) => Agent.ProfileOrNull?.Approvals?.Allows(scope) ?? true;

        /// <summary>
        /// The grant that covers a call of the agent's own tool, or null (38 §6): the gateway said so (the first line), and
        /// the server's grant, read again now, is this device's and running, for this tool or class, and for a stretch of
        /// work the place the call names, where it really leads (the second). A server that cannot say covers nothing, and
        /// the user is asked. <c>LeadsOutside</c>: the real place, when a link took the call out of the grant. A call the
        /// gateway holds for the person (<paramref name="gatewayHeld"/>) is never covered by a Bypass grant: only the server may
        /// skip its own question (sdk/38 §4.3, the floor); time and work grants are not affected.
        /// </summary>
        private async Task<(string? GrantId, string? LeadsOutside)> CoveredByGrantAsync(ApprovalRequest request, bool gatewayHeld, CancellationToken cancellationToken)
        {
            var marked = _covered.TryGetValue(request.CallId, out var mark);
            _covered.Remove(request.CallId); // counts once
            if (!marked || mark.Tool != request.ToolName || !Agent.Grants.Available)
            {
                return (null, null);
            }
            return await HeldAsync(mark.GrantId, request, gatewayHeld, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether the server's grant <paramref name="grantId"/>, read now, covers <paramref name="request"/> in this
        /// conversation (<see cref="AgentGrants.CheckAsync"/>); a Bypass grant only the conversation's own, while the turn
        /// runs in Bypass, and never one for a call the gateway holds for the person (<paramref name="gatewayHeld"/>).
        /// </summary>
        private async Task<(string? GrantId, string? LeadsOutside)> HeldAsync(string grantId, ApprovalRequest request, bool gatewayHeld, CancellationToken cancellationToken)
        {
            var (covered, leadsOutside) = await Agent.Grants.CheckAsync(grantId, _session.Id, request.ToolName, request.ToolClass,
                PlaceOf(request), cancellationToken).ConfigureAwait(false);
            if (covered && Agent.Grants.Find(grantId) is { Kind: GrantKinds.Bypass } bypass
                && (gatewayHeld || bypass.ConversationId != _session.Id || _mode != ToolMode.Bypass))
            {
                covered = false; // another conversation's Bypass, a turn that does not run in Bypass, or a call the gateway holds
            }
            return (covered ? grantId : null, leadsOutside);
        }

        /// <summary>Where the call acts, as its tool names it (the agent's contract points at an argument the call carries); null when it names none.</summary>
        private GrantPlace? PlaceOf(ApprovalRequest request)
        {
            var entry = Agent.ProfileOrNull?.HostToolContract.FirstOrDefault(e => e.Name == request.ToolName);
            return entry is { TargetArgument: { Length: > 1 } pointer, TargetType: { Length: > 0 } type }
                && GrantPointer.Resolve(request.Arguments, pointer) is { Length: > 0 } value
                ? new GrantPlace(type, value, value) : null;
        }

        /// <summary>
        /// The grant for a time the user picked on the card, as the server confirmed it (it may be shorter); null when it did not (offline,
        /// refused): this call is approved once, and the chat says the grant was not made (L-59: no answer, no grant).
        /// </summary>
        private async Task<AgentGrant?> GrantForTimeAsync(string tool, TimeSpan duration, CancellationToken cancellationToken)
        {
            try
            {
                return await Agent.Grants.GrantForTimeAsync(tool, duration, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException && !EndsTurn(e))
            {
                await NoticeAsync(new GovernanceNotice
                {
                    Outcome = "grant_failed", Stage = "tool",
                    Message = $"The server did not confirm the grant ({e.Message}); this call alone was allowed.",
                }).ConfigureAwait(false);
                return null;
            }
        }

        /// <summary>What let a call through: an admin's rule, else the scope the user gave (once, chat, always), a grant, or bypass; null if declined.</summary>
        private static string? KindOf(string? scope, bool rule) => scope is null ? null : rule ? RuleKind : scope;

        /// <summary>The approval's transcript entry, and the server's record of it (names only).</summary>
        private async Task RecordAsync(ApprovalRequest request, string? scope, bool asked, bool rule, bool timedOut, long? waitedMs,
            string? grantId = null, int? minutes = null, int? confirmedMinutes = null, string? reason = null)
        {
            await _session.AppendAsync(EntryTypes.ApprovalDecision, _id, new
            {
                call_id = request.CallId,
                name = request.ToolName,
                source = request.Source,
                tool_class = request.ToolClass.ToWire(), // so a reopened chat's card says what the tool does
                server = request.Server, // a local MCP server's name, for the card's source line
                approved = scope is not null,
                for_session = asked && scope == ApprovalScopes.Chat, // for older readers
                scope,
                grant_id = grantId,
                grant_minutes = minutes, // the time the person picked
                grant_confirmed_minutes = confirmedMinutes, // what the server confirmed (sdk/43 §6: the same keys as every SDK's)
                asked,
                rule,
                outside_grant = request.LeadsOutside is not null, // a link led out of the grant's places: asked
                timed_out = timedOut,
                wait_ms = waitedMs ?? 0,
                reason, // the person's reason for declining, cut (sdk/51 F08 §3; sdk/45 §4: the same key in both SDKs); on the device only
            }).ConfigureAwait(false);
            Agent.Reporter.Add(new ApprovalDecidedEvent
            {
                ConversationId = _session.Id, Tool = request.ToolName, WaitMs = waitedMs, Scope = scope, GrantId = grantId,
                Decision = timedOut ? "timeout" : scope is not null ? "approved" : "denied",
                ArgumentsSha256 = Agent.SendsArgumentsHash ? request.ArgumentsSha256 : null,
            });
            var toolClass = request.ToolClass.ToWire();
            Log.Approval(Agent.Logger, request.ToolName, toolClass, KindOf(scope, rule) ?? (timedOut ? "timeout" : "declined"), asked, waitedMs ?? 0);
            if (waitedMs is { } waited)
            {
                AgentTelemetry.ApprovalWait.Record(waited, new KeyValuePair<string, object?>("class", toolClass));
            }
        }

        private async Task<bool> ApprovedAlwaysAsync(string tool, ToolClass toolClass, string source, string? server)
        {
            try
            {
                var kept = await Agent.ApprovalStore.ListAsync(Agent.Slug).ConfigureAwait(false);
                return kept.Any(a => a.Covers(tool, toolClass, source, server));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return false; // a store that cannot be read approves nothing
            }
        }

        private async Task<bool> KeepAlwaysAsync(string tool, ToolClass toolClass, string source, string? server)
        {
            try
            {
                // Counted as it is given: a removal at this moment waits for it and takes it too.
                return await ChatRemovals.WriteAsync(Agent.ApprovalsFolder, Agent.Slug, ChatRemovals.Count(Agent.ApprovalsFolder, Agent.Slug),
                    () => Agent.ApprovalStore.AddAsync(Agent.Slug, new StoredApproval(tool, toolClass, DateTimeOffset.UtcNow) { Source = source, Server = server }))
                    .ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return false; // not kept: this call runs, the next one asks
            }
        }

        private async Task NoticeAsync(GovernanceNotice notice)
        {
            _notices.Add(notice);
            // The message is the admin's text for the user and may quote what was checked: the log keeps the codes.
            Log.Notice(Agent.Logger, notice.Outcome, notice.Stage, notice.Category, notice.Code, notice.DecisionId);
            await _session.AppendAsync(EntryTypes.GovernanceNotice, _id, notice).ConfigureAwait(false);
            Emit(new NoticeRaised(notice));
        }

        private async Task EndAsync(string status, ChatOutcome? outcome)
        {
            _activity?.SetTag("fadenstack.turn.status", status);
            _activity?.SetTag("fadenstack.turn.outcome", outcome?.ToString());
            _activity?.SetTag("fadenstack.turn.rounds", _rounds);
            _activity?.SetTag("gen_ai.usage.input_tokens", _usage?.InputTokenCount);
            _activity?.SetTag("gen_ai.usage.output_tokens", _usage?.OutputTokenCount);
            if (status == TurnStatus.Error)
            {
                _activity?.SetStatus(ActivityStatusCode.Error);
            }
            AgentTelemetry.Turns.Add(1, new KeyValuePair<string, object?>("outcome", status));
            Log.TurnEnded(Agent.Logger, _session.Id, _id, _mode.ToWire(), _rounds, status, outcome?.ToString(), _watch.ElapsedMilliseconds);
            var usage = _usage is null ? null : new
            {
                input_tokens = _usage.InputTokenCount,
                output_tokens = _usage.OutputTokenCount,
                total_tokens = _usage.TotalTokenCount,
            };
            // A turn that ended for the person's new message says so (ended_by), still with its status: a reader that does not know
            // the field treats it as the ended turn it is, and the history keeps its calls and results as for any finished turn.
            object end = _yielded && status == TurnStatus.Ok
                ? new { status, outcome = outcome?.ToString(), usage, ended_by = "yield" }
                : new { status, outcome = outcome?.ToString(), usage };
            await _session.AppendAsync(EntryTypes.TurnEnd, _id, end, status).ConfigureAwait(false);
            if (outcome is { } o)
            {
                Emit(new TurnCompleted(new AgentResult
                {
                    TurnId = _id,
                    Outcome = o,
                    Text = _text.ToString(),
                    Notices = _notices.ToList(),
                    Usage = _usage,
                    Receipts = _receipts.ToList(),
                    Yielded = _yielded && status == TurnStatus.Ok,
                }));
            }
        }

        /// <summary>A receipt as the transcript keeps it: its id and whether it was signed, never the receipt.</summary>
        private static object ReceiptData(ProvenanceReceiptContent receipt) => new
        {
            receipt_id = receipt.ReceiptId,
            status = receipt.Signed is not null ? "signed" : receipt.ReceiptId is not null ? "reference" : "unsigned",
            reason = receipt.Signed is null && receipt.ReceiptId is null ? receipt.Reason : null,
        };

        private void AddUsage(UsageDetails details)
        {
            if (_usage is null)
            {
                _usage = new UsageDetails();
            }
            _usage.Add(details);
        }

        private void Emit(AgentEvent e) => _writer.TryWrite(e with { TurnId = _id });

        private static string Json(IDictionary<string, object?>? arguments) =>
            arguments is null ? "{}" : JsonSerializer.Serialize(arguments, ChatWire.Compact);
    }
}
