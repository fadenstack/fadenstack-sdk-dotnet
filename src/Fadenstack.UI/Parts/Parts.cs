using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fadenstack.Agents;
using Fadenstack.Governance;
using Fadenstack.Tools;
using Fadenstack.UI.Markdown;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;

namespace Fadenstack.UI.Parts;

/// <summary>
/// One piece of an answer, in the order it happened: text, a tool call, an approval, a notice, citations.
/// Skins pick a template by type. Features and extensions add their own through the primitives
/// (<see cref="CardPart"/>, <see cref="TablePart"/>, <see cref="ProgressPart"/>, <see cref="DiffPart"/>),
/// so a feature needs no view of its own.
/// </summary>
public abstract class ResponsePart : ObservableObject
{
    /// <summary>The language changed: the part's texts are worked out in it, and every binding reads them again.</summary>
    internal virtual void Retext(UiStrings strings) => OnPropertyChanged(string.Empty);

    /// <summary>The part was added to a turn: a part that needs the chat (to open a link, to ask the host) takes what it needs from the turn.</summary>
    internal virtual void Attach(TurnViewModel turn)
    {
    }
}

/// <summary>Answer text as Markdown blocks, growing while it streams.</summary>
public sealed class MarkdownPart : ResponsePart
{
    private bool _isStreaming;

    public MarkdownPart(string? text = null, bool isStreaming = false, IClipboard? clipboard = null, Action<string>? copyCode = null)
    {
        Document = new MarkdownDocument(text);
        _isStreaming = isStreaming;
        var copyTo = clipboard ?? NoClipboard.Instance;
        CopyCodeCommand = new ItemCommand<CodeBlock>(block =>
        {
            if (block is null)
            {
                return;
            }
            if (copyCode is not null)
            {
                copyCode(block.Code); // through the chat: recorded as exempt code
            }
            else
            {
                copyTo.SetText(block.Code);
            }
        });
    }

    /// <summary>Copies a code block (its button in the skin).</summary>
    public IRelayCommand<CodeBlock> CopyCodeCommand { get; }

    public MarkdownDocument Document { get; }

    public ObservableCollection<MarkdownBlock> Blocks => Document.Blocks;

    public bool IsStreaming
    {
        get => _isStreaming;
        internal set => SetProperty(ref _isStreaming, value);
    }

    public string Text => Document.Text;

    public bool IsLoaded => Document.IsLoaded;

    /// <summary>Lets go of the parsed blocks (never of a streaming answer); <see cref="Load"/> brings them back.</summary>
    public void Unload()
    {
        if (!_isStreaming)
        {
            Document.Unload();
        }
    }

    public void Load() => Document.Load();

    internal void Append(string text) => Document.Append(text);
}

/// <summary>The model's reasoning: collapsed, "Thinking..." while it streams, then "Thought for 4 s".</summary>
public sealed class ReasoningPart : ResponsePart
{
    private readonly StringBuilder _text = new();
    private readonly DateTimeOffset _started;
    private bool _isStreaming = true;
    private UiStrings _strings;
    private bool _isExpanded;
    private int? _seconds;

    internal ReasoningPart(DateTimeOffset started, UiStrings strings)
    {
        _started = started;
        _strings = strings;
        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
    }

    /// <summary>The text is built only when shown.</summary>
    public string Text => _isExpanded ? _text.ToString() : "";

    public string Title => _seconds is { } seconds ? _strings.ThoughtFor(seconds) : _strings.Thinking;

    public bool IsStreaming
    {
        get => _isStreaming;
        private set => SetProperty(ref _isStreaming, value);
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(Text));
            }
        }
    }

    public IRelayCommand ToggleCommand { get; }

    internal void Append(string text)
    {
        _text.Append(text);
        if (_isExpanded)
        {
            OnPropertyChanged(nameof(Text));
        }
    }

    internal void Complete(DateTimeOffset now)
    {
        IsStreaming = false;
        _seconds = Math.Max(1, (int)Math.Round((now - _started).TotalSeconds));
        OnPropertyChanged(nameof(Title));
    }

    internal override void Retext(UiStrings strings)
    {
        _strings = strings;
        base.Retext(strings);
    }
}

public enum ToolCallState
{
    Running,
    WaitingForApproval,
    Succeeded,
    Failed,
    Denied,
    Cancelled,
}

/// <summary>One tool call: a line ("Ran read_page"), expandable to its arguments and result.</summary>
public sealed class ToolCallPart : ResponsePart
{
    private readonly int _previewLength;
    private UiStrings _strings;
    private ToolCallState _state;
    private TimeSpan? _duration;
    private bool _isExpanded;
    private string? _result;
    private byte[]? _picture;
    private IReadOnlyDictionary<string, object?>? _arguments;

    internal ToolCallPart(string callId, string name, string source, ToolClass toolClass,
        IReadOnlyDictionary<string, object?>? arguments, int previewLength, UiStrings strings)
    {
        _strings = strings;
        CallId = callId;
        Name = name;
        Source = source;
        Class = toolClass;
        _arguments = arguments;
        _previewLength = previewLength;
        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
    }

    public string CallId { get; }

    public string Name { get; }

    /// <summary><c>host</c>, <c>mcp</c> or <c>gateway</c>.</summary>
    public string Source { get; }

    public ToolClass Class { get; }

    public string ClassLabel => _strings.ToolClassLabel(Class);

    /// <summary>Where it runs, in words ("Runs in this app").</summary>
    public string SourceLabel => _strings.ToolSource(Source);

    public ToolCallState State
    {
        get => _state;
        internal set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(AccessibleName));
            }
        }
    }

    public bool IsRunning => _state is ToolCallState.Running or ToolCallState.WaitingForApproval;

    /// <summary>What the line says: "Running read_page", "Ran read_page", "read_page was denied".</summary>
    public string Title => _state switch
    {
        ToolCallState.Running => _strings.ToolRunning(Name),
        ToolCallState.WaitingForApproval => _strings.ToolWaiting(Name),
        ToolCallState.Succeeded => _strings.ToolRan(Name),
        ToolCallState.Failed => _strings.ToolFailed(Name),
        ToolCallState.Denied => _strings.ToolDenied(Name),
        _ => _strings.ToolStopped(Name),
    };

    public TimeSpan? Duration
    {
        get => _duration;
        internal set
        {
            if (SetProperty(ref _duration, value))
            {
                OnPropertyChanged(nameof(DurationText));
            }
        }
    }

    public string DurationText => _duration is { } d ? _strings.Duration(d) : "";

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(ArgumentsText));
                OnPropertyChanged(nameof(ArgumentsNote));
                OnPropertyChanged(nameof(ResultText));
            }
        }
    }

    /// <summary>
    /// Formatted only when the call is expanded: the call's own arguments, else those the folded card showed (a server tool's row has
    /// none of its own).
    /// </summary>
    public string ArgumentsText => !_isExpanded ? "" : Format(_arguments) is { Length: > 0 } own ? own : Folded?.ArgumentsText ?? "";

    /// <summary>"The arguments are shortened." of the folded card's arguments, when the opened row shows those; "" otherwise.</summary>
    public string ArgumentsNote => _isExpanded && (_arguments?.Count ?? 0) == 0 ? Folded?.ArgumentsNote ?? "" : "";

    public string ResultText => _isExpanded ? Preview(_result, _previewLength, _strings) : "";

    public bool HasDetails =>
        (_arguments?.Count ?? 0) > 0 || !string.IsNullOrEmpty(_result) || WhyAsked.Length > 0 || Target.Length > 0 || DeclinedReasonText.Length > 0
        || SourceLine.Length > 0 || DangerLabel.Length > 0 || Folded is { Request.Arguments.Count: > 0 };

    private ApprovalPart? _approval;

    /// <summary>
    /// The approval card asked for this call, if any (sdk 0.3.7). Once answered, the card folds into this row
    /// (<see cref="ApprovalPart.IsFolded"/>): the row says the decision, and opened it shows what the card said.
    /// </summary>
    public ApprovalPart? Approval
    {
        get => _approval;
        internal set
        {
            if (ReferenceEquals(_approval, value))
            {
                return;
            }
            var before = _approval;
            if (before is not null)
            {
                before.PropertyChanged -= OnApprovalChanged;
            }
            _approval = value;
            if (value is not null)
            {
                value.PropertyChanged += OnApprovalChanged;
            }
            before?.FoldChanged(); // no row says its answer now: it shows again
            DecisionChanged();
        }
    }

    private ApprovalPart? Folded => _approval is { IsFolded: true } card ? card : null;

    /// <summary>The folded card's answer, in its words ("Allowed", "Allowed for this chat", "Denied", "No answer"); "" otherwise.</summary>
    public string Decision => Folded?.StateText ?? "";

    public bool HasDecision => Decision.Length > 0;

    /// <summary>Whether the answer kept the call from running (denied, no answer in time, stopped): a skin shows it as a warning.</summary>
    public bool IsDecisionRefused => Folded?.State is ApprovalState.Denied or ApprovalState.Expired or ApprovalState.Stopped;

    /// <summary>Why the folded card asked (<see cref="ApprovalPart.Reason"/>), for the opened row; "" otherwise.</summary>
    public string WhyAsked => Folded?.Reason ?? "";

    /// <summary>What the call acted on, as the folded card said it (<see cref="ApprovalPart.Target"/>); "" otherwise.</summary>
    public string Target => Folded?.Target ?? "";

    /// <summary>"Your reason: ..." of a declined folded card; "" otherwise.</summary>
    public string DeclinedReasonText => Folded is { IsReasonShown: true } card ? card.DeclinedReasonText : "";

    /// <summary>Where the tool of a folded card comes from, for a local MCP server's (<see cref="ApprovalPart.SourceLine"/>); "" otherwise.</summary>
    public string SourceLine => Folded?.SourceLine ?? "";

    /// <summary>The badge of a folded card that marked its tool as destructive or unclassified, for the opened row; "" otherwise.</summary>
    public string DangerLabel => Folded is { IsDestructive: true } card ? card.ClassLabel : "";

    /// <summary>What a screen reader says for the row: its title, then the decision when a card folded into it.</summary>
    public string AccessibleName => HasDecision ? Title + ", " + Decision : Title;

    private void OnApprovalChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(ApprovalPart.IsFolded) or nameof(ApprovalPart.StateText) or nameof(ApprovalPart.DeclinedReasonText)
            or nameof(ApprovalPart.IsReasonShown))
        {
            DecisionChanged();
        }
    }

    private void DecisionChanged()
    {
        OnPropertyChanged(nameof(Decision));
        OnPropertyChanged(nameof(HasDecision));
        OnPropertyChanged(nameof(IsDecisionRefused));
        OnPropertyChanged(nameof(WhyAsked));
        OnPropertyChanged(nameof(Target));
        OnPropertyChanged(nameof(DeclinedReasonText));
        OnPropertyChanged(nameof(SourceLine));
        OnPropertyChanged(nameof(DangerLabel));
        OnPropertyChanged(nameof(ArgumentsText));
        OnPropertyChanged(nameof(ArgumentsNote));
        OnPropertyChanged(nameof(HasDetails));
        OnPropertyChanged(nameof(AccessibleName));
    }

    /// <summary>The first picture the tool returned (a rendered slide), PNG or JPEG; a UI shows it small under the line.</summary>
    public byte[]? Picture
    {
        get => _picture;
        private set
        {
            if (SetProperty(ref _picture, value))
            {
                OnPropertyChanged(nameof(HasPicture));
            }
        }
    }

    public bool HasPicture => _picture is { Length: > 0 };

    public IRelayCommand ToggleCommand { get; }

    internal void Complete(string outcome, string? result, TimeSpan duration, byte[]? picture = null)
    {
        _result = result;
        Picture = picture;
        Duration = duration;
        State = outcome switch
        {
            "ok" => ToolCallState.Succeeded,
            "denied" => ToolCallState.Denied,
            "cancelled" => ToolCallState.Cancelled,
            _ => ToolCallState.Failed,
        };
        OnPropertyChanged(nameof(HasDetails));
        if (_isExpanded)
        {
            OnPropertyChanged(nameof(ResultText));
        }
    }

    internal override void Retext(UiStrings strings)
    {
        _strings = strings;
        base.Retext(strings);
    }

    internal static string Preview(string? text, int length, UiStrings strings) =>
        text is null ? "" : text.Length <= length ? text : text.Substring(0, length) + "\n" + strings.MoreCharacters(text.Length - length);

    private static string Format(IReadOnlyDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return "";
        }
        try
        {
            return JsonSerializer.Serialize(arguments, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (NotSupportedException)
        {
            return string.Join("\n", arguments.Select(a => $"{a.Key}: {a.Value}"));
        }
    }
}

public enum ApprovalState
{
    Pending,
    Approved,
    ApprovedForSession,
    Denied,
    Expired,
    ApprovedAlways,

    /// <summary>Allowed for a time the user picked: a grant the server holds.</summary>
    ApprovedForTime,

    /// <summary>Let through by a grant that was running (no question asked).</summary>
    ApprovedByGrant,

    /// <summary>The person picked a time; no claim that a grant exists until the server answers.</summary>
    Confirming,

    /// <summary>The turn was stopped before the card was answered.</summary>
    Stopped,
}

/// <summary>A duration a card or the marker offers, with its label ("30 min", "1 h").</summary>
public sealed record DurationOption(TimeSpan Value, string Label);

/// <summary>
/// "Run delete_page?" with Allow, Allow for this chat, Allow always, Allow for… (a time), and Deny -- answered in place,
/// like Copilot. "Allow for this chat", "Allow always" and "Allow for…" are offered only where the request allows them:
/// never for a destructive or unclassified tool, nor for a call an admin's rule covers.
/// </summary>
public sealed class ApprovalPart : ResponsePart
{
    private readonly PendingApproval? _pending;
    private readonly string _arguments;
    private readonly int _previewLength;
    private UiStrings _strings;
    private ApprovalState _state;

    internal ApprovalPart(PendingApproval pending, int previewLength, UiStrings strings)
        : this(pending.Request, ApprovalState.Pending, previewLength, strings)
    {
        _pending = pending;
    }

    internal ApprovalPart(ApprovalRequest request, ApprovalState state, int previewLength, UiStrings strings)
    {
        Request = request;
        _strings = strings;
        _state = state;
        _arguments = Arguments(request);
        _previewLength = previewLength;
        AllowCommand = new RelayCommand(() => Decide(ApprovalDecision.Approve(), ApprovalState.Approved), () => IsPending);
        AllowForSessionCommand = new RelayCommand(() => Decide(ApprovalDecision.ApproveForSession(), ApprovalState.ApprovedForSession),
            () => IsPending && CanAllowForSession);
        AllowAlwaysCommand = new RelayCommand(() => Decide(ApprovalDecision.ApproveAlways(), ApprovalState.ApprovedAlways),
            () => IsPending && CanAllowAlways);
        DenyCommand = new RelayCommand(() => Decide(ApprovalDecision.Deny(DeniedReason), ApprovalState.Denied), () => IsPending);
        ToggleReasonCommand = new RelayCommand(() => IsReasonOpen = !IsReasonOpen, () => IsPending);
        AllowForTimeCommand = new ItemCommand<DurationOption>(d =>
        {
            if (d is not null)
            {
                _allowedFor = d.Value;
                Decide(ApprovalDecision.ApproveFor(d.Value), ApprovalState.Confirming);
            }
        }, d => IsPending && d is not null && Request.GrantDurations.Contains(d.Value));
    }

    private TimeSpan? _allowedFor;

    /// <summary>A card rebuilt from the transcript, answered for a time.</summary>
    internal ApprovalPart(ApprovalRequest request, ApprovalState state, TimeSpan? allowedFor, int previewLength, UiStrings strings)
        : this(request, state, previewLength, strings) => _allowedFor = allowedFor;

    /// <summary>Whether the card offers "Allow for…": a grant for a time the server holds (<see cref="Durations"/>).</summary>
    public bool CanAllowForTime => Request.CanAllowForTime;

    /// <summary>The times "Allow for…" offers, within the agent's longest grant.</summary>
    public IReadOnlyList<DurationOption> Durations => Request.GrantDurations.Select(d => new DurationOption(d, _strings.Period(d))).ToList();

    /// <summary>Allows the call and the tool for the picked time, if the server confirms it (else this call alone).</summary>
    public IRelayCommand<DurationOption> AllowForTimeCommand { get; }

    /// <summary>The time the person picked, once they did.</summary>
    internal TimeSpan? AllowedFor
    {
        get => _allowedFor;
        set
        {
            _allowedFor = value;
            OnPropertyChanged(nameof(StateText));
        }
    }

    private TimeSpan? _confirmedFor;

    /// <summary>The time the server confirmed, which may be shorter than the one picked; null until it did.</summary>
    internal TimeSpan? ConfirmedFor
    {
        get => _confirmedFor;
        set
        {
            _confirmedFor = value;
            OnPropertyChanged(nameof(StateText));
        }
    }

    /// <summary>What a time grant is, for the card to say beside "Allow for…".</summary>
    public string TimeGrantHint => _strings.TimeGrantHint;

    /// <summary>Whether the card offers "Allow for this chat".</summary>
    public bool CanAllowForSession => Request.CanAllowForSession;

    /// <summary>Whether the card offers any choice beyond "Allow" (the drop-down of the split button, with "Allow for…" in it).</summary>
    public bool HasAllowChoices => CanAllowForSession || CanAllowAlways || CanAllowForTime;

    /// <summary>Whether the card offers "Allow always".</summary>
    public bool CanAllowAlways => Request.CanAllowAlways;

    public ApprovalRequest Request { get; }

    public string ToolName => Request.ToolName;

    public string Title => _strings.ApprovalTitle(Request.ToolName);

    /// <summary>The title as runs, the tool's name in code style (a skin sets it in its mono font), so it stands on its own row.</summary>
    public IReadOnlyList<InlineRun> TitleInlines => MarkdownParser.Inlines(_strings.ApprovalTitle("`" + Request.ToolName + "`"));

    /// <summary>For a tool from a local MCP server: "From Files, an MCP server on this computer"; else "".</summary>
    public string SourceLine => IsMcpTool ? _strings.ApprovalFromMcp(Request.Server!) : "";

    public bool HasSourceLine => IsMcpTool;

    private bool IsMcpTool => Request.Source == "mcp" && Request.Server is { Length: > 0 };

    public ToolClass Class => Request.ToolClass;

    public bool IsDestructive => Request.ToolClass is ToolClass.Destructive or ToolClass.Unknown;

    /// <summary>
    /// The card's badge: a server tool; for the agent's own tools, that it goes outside (a web search) or what its class
    /// means. Reaching outside matters more than changing nothing here; a destructive tool still says what it is.
    /// </summary>
    public string ClassLabel => Request.Source == "gateway" ? _strings.ServerTool
        : GoesOutside ? _strings.ApprovalOutside
        : _strings.ApprovalClassLabel(Request.ToolClass, Request.Undoable);

    /// <summary>
    /// Why it asks: the admin's message for a rule or a gateway tool; for the agent's own tools, that a link leads out of
    /// the places the user let it work in (and where to), that what it is given leaves the organisation (a web search), or
    /// what its class means.
    /// </summary>
    public string Reason => Request.Source == "gateway" || Request.RequiredByRule ? Request.Reason
        : Request.LeadsOutside is { } real ? _strings.ApprovalLeadsOutside(real)
        : GoesOutside ? _strings.ApprovalOutsideWhy
        : IsMcpTool && Request.ToolClass == ToolClass.Unknown ? McpReason()
        : _strings.ApprovalWhy(Request.ToolClass, Request.Undoable);

    /// <summary>An MCP tool nobody classified: that the organisation has not checked it, then what the server itself says.</summary>
    private string McpReason() => Request.DestructiveHint == true ? _strings.ApprovalUnchecked + " " + _strings.ApprovalServerDestructive
        : Request.ReadOnlyHint == true ? _strings.ApprovalUnchecked + " " + _strings.ApprovalServerReadOnly
        : _strings.ApprovalUnchecked;

    private bool GoesOutside => Request.OpenWorld && Request.ToolClass != ToolClass.Destructive;

    /// <summary>What the call acts on, as the tool describes it (<c>button "Send" on mail.example.com</c>), or "".</summary>
    public string Target => Request.Target ?? "";

    public string ArgumentsText => ToolCallPart.Preview(_arguments, _previewLength, _strings);

    /// <summary>"The arguments are shortened." under a held call's arguments that were cut or are not a JSON object; else "". TS: <c>argumentsNote</c>.</summary>
    public string ArgumentsNote => Request.ArgumentsShortened && _arguments.Length > 0 ? _strings.ApprovalArgumentsShortened : "";

    /// <summary>Whether the card shows <see cref="ArgumentsNote"/>.</summary>
    public bool HasArgumentsNote => ArgumentsNote.Length > 0;

    public ApprovalState State
    {
        get => _state;
        internal set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(IsPending));
                OnPropertyChanged(nameof(IsFolded));
                OnPropertyChanged(nameof(StateText));
                AllowCommand.NotifyCanExecuteChanged();
                AllowForSessionCommand.NotifyCanExecuteChanged();
                AllowAlwaysCommand.NotifyCanExecuteChanged();
                AllowForTimeCommand.NotifyCanExecuteChanged();
                DenyCommand.NotifyCanExecuteChanged();
                ToggleReasonCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(IsReasonOpen));
                OnPropertyChanged(nameof(IsReasonShown));
            }
        }
    }

    private string _denyReason = "";
    private bool _isReasonOpen;
    private string? _declinedReason;

    /// <summary>What the person typed into the reason field (two-way bound); sent with Deny, trimmed.</summary>
    public string DenyReason
    {
        get => _denyReason;
        set => SetProperty(ref _denyReason, value ?? "");
    }

    /// <summary>Whether the reason field is open: only while the card waits.</summary>
    public bool IsReasonOpen
    {
        get => _isReasonOpen && IsPending;
        set
        {
            if (_isReasonOpen != value && (!value || IsPending))
            {
                _isReasonOpen = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Opens or closes the reason field ("Say why"; Esc in the field closes it without deciding).</summary>
    public IRelayCommand ToggleReasonCommand { get; }

    /// <summary>The reason a declined card carries (what was sent, or what the transcript kept); null for none.</summary>
    internal string? DeclinedReason
    {
        get => _declinedReason;
        set
        {
            _declinedReason = value;
            OnPropertyChanged(nameof(DeclinedReasonText));
            OnPropertyChanged(nameof(IsReasonShown));
        }
    }

    /// <summary>The reason to send with Deny: the typed text, trimmed; null when empty.</summary>
    private string? DeniedReason => string.IsNullOrWhiteSpace(_denyReason) ? null : _denyReason.Trim();

    /// <summary>"Your reason: ..." on a declined card, as plain text; "" when none.</summary>
    public string DeclinedReasonText => string.IsNullOrEmpty(_declinedReason) ? "" : _strings.YourReason(_declinedReason!);

    /// <summary>Whether the card shows the reason line.</summary>
    public bool IsReasonShown => _state == ApprovalState.Denied && !string.IsNullOrEmpty(_declinedReason);

    public bool IsPending => _state == ApprovalState.Pending;

    /// <summary>Whether the card still waits: for the person's answer, or for the server's.</summary>
    public bool IsUnsettled => _state is ApprovalState.Pending or ApprovalState.Confirming;

    private ToolCallPart? _tool;

    /// <summary>The row of the call this card asks about, when the turn shows one.</summary>
    internal ToolCallPart? Tool
    {
        get => _tool;
        set
        {
            _tool = value;
            OnPropertyChanged(nameof(IsFolded));
        }
    }

    /// <summary>
    /// Answered, and its call's row has this card: a skin hides the card, and the row says the decision (<see cref="ToolCallPart.Decision"/>)
    /// and, opened, what the card said (sdk 0.3.7). A card that waits, or one without a row, stays a card.
    /// </summary>
    public bool IsFolded => _tool is not null && ReferenceEquals(_tool.Approval, this) && !IsUnsettled;

    internal void FoldChanged() => OnPropertyChanged(nameof(IsFolded));

    /// <summary>Answered with a yes.</summary>
    internal bool IsAllowed => _state is ApprovalState.Approved or ApprovalState.ApprovedForSession or ApprovalState.ApprovedAlways
        or ApprovalState.ApprovedForTime or ApprovalState.ApprovedByGrant;

    public string StateText => _state switch
    {
        ApprovalState.Confirming => _strings.ConfirmingGrant,
        ApprovalState.Stopped => _strings.Stopped,
        ApprovalState.Approved => _strings.Allowed,
        ApprovalState.ApprovedForSession => _strings.AllowedForChat,
        ApprovalState.ApprovedAlways => _strings.AllowedAlways,
        ApprovalState.ApprovedForTime => _confirmedFor is { } c ? _strings.AllowedForConfirmed(_strings.Period(c))
            : _allowedFor is { } d ? _strings.AllowedFor(_strings.Period(d)) : _strings.Allowed,
        ApprovalState.ApprovedByGrant => _strings.AllowedByGrant,
        ApprovalState.Denied => _strings.Denied,
        ApprovalState.Expired => _strings.NoAnswer,
        _ => "",
    };

    public IRelayCommand AllowCommand { get; }

    public IRelayCommand AllowForSessionCommand { get; }

    public IRelayCommand AllowAlwaysCommand { get; }

    public IRelayCommand DenyCommand { get; }

    internal override void Retext(UiStrings strings)
    {
        _strings = strings;
        base.Retext(strings);
    }

    private void Decide(ApprovalDecision decision, ApprovalState state)
    {
        if (_pending is null || !_pending.Resolve(decision))
        {
            return;
        }
        if (state == ApprovalState.Denied)
        {
            DeclinedReason = ApprovalDecision.CleanReason(decision.Reason);
        }
        State = state;
    }

    // A shortened text (cut, or not a JSON object) is one read-only value: its text alone, no name before it.
    private static string Arguments(ApprovalRequest request) =>
        request.Arguments.Count == 0 ? ""
        : request.ArgumentsShortened && request.Arguments.Count == 1 && request.Arguments.TryGetValue("arguments", out var text) ? Value(text)
        : string.Join("\n", request.Arguments.Select(a => $"{a.Key}: {Value(a.Value)}"));

    private static string Value(object? value) => value switch
    {
        null => "null",
        JsonElement { ValueKind: JsonValueKind.String } s => s.GetString() ?? "",
        JsonElement j => j.GetRawText(),
        _ => value.ToString() ?? "",
    };
}

public enum NoticeSeverity
{
    Info,
    Warning,
    Blocked,
    Error,
}

/// <summary>A refusal, a limit, an error, or a feature's notice ("3 names masked locally").</summary>
public sealed class NoticePart : ResponsePart
{
    private readonly (string Title, string Message, string? Detail) _fixed;
    private readonly Func<UiStrings, (string Title, string Message, string? Detail)>? _texts;
    private UiStrings? _strings;

    /// <summary>A notice with its own texts (a module's: in the module's words).</summary>
    public NoticePart(NoticeSeverity severity, string title, string message, string? detail = null)
    {
        Severity = severity;
        _fixed = (title, message, detail);
    }

    private NoticePart(NoticeSeverity severity, UiStrings strings, Func<UiStrings, (string Title, string Message, string? Detail)> texts)
        : this(severity, "", "")
    {
        _strings = strings;
        _texts = texts;
    }

    public NoticeSeverity Severity { get; }

    /// <summary>Names a notice the panel adds at most once to an answer.</summary>
    internal string? Key { get; set; }

    public string Title => Current.Title;

    public string Message => Current.Message;

    /// <summary>For support: the decision id of a refusal.</summary>
    public string? Detail => Current.Detail;

    /// <summary>A turn's notice: its outcome (<c>rate_limited</c>, <c>prompt_blocked</c>, ...). Null for a module's own notice.</summary>
    public string? Outcome { get; private init; }

    /// <summary>
    /// The server's or the endpoint's code with the notice: for a limit (429), which limit applied (such as <c>shared_ai_busy</c>), so an
    /// app can say it in the person's language; also on a reopened chat. <see cref="Message"/> stays the SDK's English line.
    /// TypeScript: <c>NoticePart.code</c>.
    /// </summary>
    public string? Code { get; private init; }

    private (string Title, string Message, string? Detail) Current => _texts is not null && _strings is not null ? _texts(_strings) : _fixed;

    /// <summary>A notice in the panel's words: in its language, and again in the next one the user picks.</summary>
    internal static NoticePart Localized(UiStrings strings, NoticeSeverity severity, Func<UiStrings, (string Title, string Message, string? Detail)> texts) =>
        new(severity, strings, texts);

    internal static NoticePart From(GovernanceNotice notice, UiStrings strings)
    {
        var severity = notice.Outcome switch
        {
            "prompt_blocked" or "response_blocked" => NoticeSeverity.Blocked,
            "tool_denied" or "rate_limited" or "empty_answer" or "images_disabled" or "agent_disabled" => NoticeSeverity.Warning,
            _ => NoticeSeverity.Info,
        };
        return new NoticePart(severity, strings, s => (
            s.NoticeTitle(notice.Outcome) ?? s.NoticeFallback,
            // An empty answer is the SDK's own notice, not a policy's: no admin's message to show, the panel's words instead.
            notice.Outcome == "empty_answer" ? (notice.Category == "length" ? s.EmptyAnswerLength : s.EmptyAnswer)
                // Image generation off: the owner's note, in the panel's language, not the server's message.
                : notice.Outcome == "images_disabled" ? s.ImagesDisabled
                // The organisation turned the agent off: the server console's words in the panel's language.
                : notice.Outcome == "agent_disabled" ? s.AgentTurnedOff
                // Marking switched off on the organisation's server: the panel's words, in its language.
                : notice.Outcome == "provenance_off" ? s.MarkingSwitchedOff
                // The own AI's device could not sign what the agent wrote: the panel's words, in its language.
                : notice.Outcome == "provenance_unsigned" ? s.MarkingUnsigned
                : notice.RetryAfter is { } wait ? $"{notice.Message} {s.TryAgainIn(Math.Ceiling(wait.TotalSeconds))}"
                : notice.Message,
            notice.DecisionId is null ? null : s.Decision(notice.DecisionId)))
        {
            Outcome = notice.Outcome, Code = notice.Code,
        };
    }

    internal override void Retext(UiStrings strings)
    {
        if (_texts is not null)
        {
            _strings = strings;
        }
        base.Retext(strings);
    }
}

// -- primitives for features and modules ------------------------------------------

public sealed record CardField(string Label, string Value);

/// <summary>A titled card with fields.</summary>
public sealed class CardPart : ResponsePart
{
    public CardPart(string title, IEnumerable<CardField> fields, string? subtitle = null)
    {
        Title = title;
        Subtitle = subtitle;
        Fields = fields.ToList();
    }

    public string Title { get; }

    public string? Subtitle { get; }

    public IReadOnlyList<CardField> Fields { get; }
}

/// <summary>A plain table.</summary>
public sealed class TablePart : ResponsePart
{
    public TablePart(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows, string? title = null)
    {
        Headers = headers;
        Rows = rows.ToList();
        Title = title;
    }

    public string? Title { get; }

    public IReadOnlyList<string> Headers { get; }

    public IReadOnlyList<IReadOnlyList<string>> Rows { get; }
}

/// <summary>Progress: a value from 0 to 1, or none for "working".</summary>
public sealed class ProgressPart : ResponsePart
{
    private string _label;
    private double? _value;

    public ProgressPart(string label, double? value = null)
    {
        _label = label;
        _value = value;
    }

    public string Label
    {
        get => _label;
        set => SetProperty(ref _label, value);
    }

    public double? Value
    {
        get => _value;
        set
        {
            if (SetProperty(ref _value, value))
            {
                OnPropertyChanged(nameof(IsIndeterminate));
            }
        }
    }

    public bool IsIndeterminate => _value is null;
}

public enum DiffLineKind
{
    Context,
    Added,
    Removed,
}

public sealed record DiffLine(DiffLineKind Kind, string Text);

/// <summary>A change, line by line (e.g. what a write tool would do to a page).</summary>
public sealed class DiffPart : ResponsePart
{
    public DiffPart(string title, IEnumerable<DiffLine> lines)
    {
        Title = title;
        Lines = lines.ToList();
    }

    public string Title { get; }

    public IReadOnlyList<DiffLine> Lines { get; }
}
