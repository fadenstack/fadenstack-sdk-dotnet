using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fadenstack.Agents;
using Fadenstack.Governance;
using Fadenstack.Tools;
using Fadenstack.UI.Parts;
using Fadenstack.UI.Services;

namespace Fadenstack.UI.ViewModels;

/// <summary>How a copy ended: on the clipboard, or refused by the agent's policy.</summary>
internal enum CopyOutcome
{
    Copied,

    /// <summary>On the clipboard without its AI mark: the organisation's server adds none (<c>provenance_off</c>). 0.3.5.</summary>
    Unmarked,

    /// <summary>On the clipboard without its AI mark: the own AI's device could not sign it (<c>provenance_unsigned</c>). 0.3.5.</summary>
    Unsigned,

    /// <summary>It could not get its AI mark, or the marking failed: nothing was copied.</summary>
    Refused,
}

public enum TurnState
{
    Running,
    WaitingForApproval,
    Completed,

    /// <summary>The prompt was refused; it will not be sent again.</summary>
    Blocked,
    Stopped,
    Failed,
}

/// <summary>
/// One exchange: the user's message and the answer's parts in the order they happened. The chat's list is a
/// list of turns, so a skin virtualizes whole exchanges.
/// </summary>
public sealed class TurnViewModel : ObservableObject
{
    private readonly AgentChatViewModel? _chat;
    private UiStrings _strings;
    private readonly int _previewLength;
    private readonly Dictionary<string, ToolCallPart> _tools = new();
    private MarkdownPart? _text;
    private ReasoningPart? _reasoning;
    private TurnState _state;
    private ChatOutcome? _outcome;
    private string? _error;
    private long? _tokens;
    private TimeSpan? _elapsed;
    private bool _waitingForSlot;
    private string _copyStatus = "";
    private bool _copyStays;
    private int _copyCount;

    /// <summary>A model call of the turn ended with nothing (<c>empty_answer</c>): Try again is offered, as for a failed turn.</summary>
    private bool _unanswered;
    private bool _refused;

    internal TurnViewModel(AgentChatViewModel? chat, string userText, DateTimeOffset timestamp, int previewLength, TurnState state = TurnState.Running,
        bool isCommand = false)
    {
        _chat = chat;
        IsCommand = isCommand;
        _strings = chat?.Strings ?? UiStrings.Current;
        UserText = userText;
        Timestamp = timestamp;
        _previewLength = previewLength;
        _state = state;
        CopyCommand = new AsyncRelayCommand(CopyAsync, () => AnswerText.Length > 0);
        CloseCopyStatusCommand = new RelayCommand(CloseCopyStatus, () => CanCloseCopyStatus);
        ReportCommand = new RelayCommand(() => _chat?.OpenReport(ErrorCode, null), () => CanReport);
        EditCommand = new RelayCommand(() => _chat?.Edit(UserText), () => _chat is not null && !IsCommand && !IsRunning);
        RetryCommand = new AsyncRelayCommand(() => _chat?.SendAsync(UserText) ?? Task.CompletedTask,
            () => _chat is not null && !IsCommand && !IsRunning && !_refused
                && (_state is TurnState.Failed or TurnState.Stopped || (_state == TurnState.Completed && _unanswered)));
    }

    public string? Id { get; internal set; }

    /// <summary>The chat's texts, for renderers that add parts.</summary>
    public UiStrings Strings => _strings;

    public string UserText { get; }

    /// <summary>A host tool the person started (a button, a view), not a message: shown by its label, never edited or sent again as text.</summary>
    public bool IsCommand { get; }

    /// <summary>What went with the message.</summary>
    public IReadOnlyList<AttachmentChip> Attachments { get; internal set; } = Array.Empty<AttachmentChip>();

    public bool HasAttachments => Attachments.Count > 0;

    public DateTimeOffset Timestamp { get; }

    public ObservableCollection<ResponsePart> Parts { get; } = new();

    public TurnState State
    {
        get => _state;
        internal set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(IsPromptBlocked));
                OnPropertyChanged(nameof(StatusText));
                EditCommand.NotifyCanExecuteChanged();
                RetryCommand.NotifyCanExecuteChanged();
                CopyCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsRunning => _state is TurnState.Running or TurnState.WaitingForApproval;

    /// <summary>The user's message was refused: shown with a mark and "Edit and resend".</summary>
    public bool IsPromptBlocked => _state == TurnState.Blocked;

    public ChatOutcome? Outcome
    {
        get => _outcome;
        private set => SetProperty(ref _outcome, value);
    }

    /// <summary>
    /// The turn's own line, for what no part shows: nothing while tools run or a card waits (the tool's row and
    /// the card say it).
    /// </summary>
    public string StatusText => _state switch
    {
        TurnState.Running when _waitingForSlot => _strings.WaitingForSlot,
        TurnState.Running => _text is null && _tools.Count == 0 ? _strings.Working : "",
        TurnState.Stopped => _strings.Stopped,
        TurnState.Failed => ErrorTitle,
        _ => "",
    };

    public string? ErrorMessage
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(CanReport));
                ReportCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>The failed turn's error code ("picture_type_not_allowed"), for "Report a problem"; null when it has none.</summary>
    public string? ErrorCode { get; private set; }

    /// <summary>
    /// The failed turn offers "Report a problem": it has an error to say and a chat to report in, and it is no refusal by the organisation's
    /// rule (<see cref="IsRefused"/>), which is not a fault.
    /// </summary>
    public bool CanReport => _chat is not null && !string.IsNullOrEmpty(_error) && !_refused;

    /// <summary>
    /// The organisation's rule refused what was sent (sdk 0.3.1; a 403 such as <c>pii_pictures_refused</c>): the turn says "Not sent", with the
    /// server's reason, and offers neither "Report a problem" nor "Try again" (the same message would be refused again).
    /// </summary>
    public bool IsRefused => _refused;

    /// <summary>The heading of a failed turn's error: "Something went wrong", or "Not sent" for a refusal by the organisation's rule.</summary>
    public string ErrorTitle => _refused ? _strings.NotSent : _strings.Failed;

    /// <summary>The link on the error: opens the report sheet with this error's code.</summary>
    public IRelayCommand ReportCommand { get; }

    public string UsageText => _tokens is { } tokens ? _strings.Tokens(tokens) : "";

    public string DurationText => _elapsed is { TotalSeconds: >= 1 } elapsed ? _strings.Duration(elapsed) : "";

    /// <summary>The answer's Markdown, for copying.</summary>
    public string AnswerText => string.Join("\n\n", Parts.OfType<MarkdownPart>().Select(p => p.Text).Where(t => t.Length > 0));

    /// <summary>Copies the answer: Markdown as text and as HTML, marked as AI-generated where the agent marks (<see cref="CopyStatus"/> says how it went).</summary>
    public IRelayCommand CopyCommand { get; }

    /// <summary>
    /// What the last copy said: "Copied" for a few seconds; when it could not get its AI mark, "Not copied: ..."; when it went without
    /// the mark (the organisation's server adds none, or the own AI's device could not sign it) a note. A refusal or a note stays until
    /// the person closes it (<see cref="CloseCopyStatusCommand"/>) or copies again: a sentence to read has no time limit (WCAG 2.2.1).
    /// Empty otherwise.
    /// </summary>
    public string CopyStatus
    {
        get => _copyStatus;
        private set
        {
            if (SetProperty(ref _copyStatus, value))
            {
                OnPropertyChanged(nameof(HasCopyStatus));
                OnPropertyChanged(nameof(CanCloseCopyStatus));
                CloseCopyStatusCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasCopyStatus => _copyStatus.Length > 0;

    /// <summary><see cref="CopyStatus"/> is a refusal or a note that stays until it is closed: a skin shows a Close button beside it (TS: <c>canCloseCopyStatus</c>).</summary>
    public bool CanCloseCopyStatus => _copyStays && HasCopyStatus;

    /// <summary>Closes the refusal or note of the last copy (TS: <c>closeCopyStatus()</c>).</summary>
    public IRelayCommand CloseCopyStatusCommand { get; }

    /// <summary>Puts the message back into the composer (e.g. to rephrase a refused prompt).</summary>
    public IRelayCommand EditCommand { get; }

    public IAsyncRelayCommand RetryCommand { get; }

    /// <summary>
    /// A skin calls this for a turn far from the viewport: the answer's parsed blocks go, its text stays. A running turn
    /// keeps them. <see cref="Load"/> brings them back, before the turn is drawn again.
    /// </summary>
    public void Unload()
    {
        if (IsRunning)
        {
            return;
        }
        foreach (var part in Parts.OfType<MarkdownPart>())
        {
            part.Unload();
        }
    }

    public void Load()
    {
        foreach (var part in Parts.OfType<MarkdownPart>())
        {
            part.Load();
        }
    }

    /// <summary>Adds a part (renderers and modules use this for their primitives).</summary>
    public void AddPart(ResponsePart part)
    {
        CloseText();
        part.Attach(this);
        Parts.Add(part);
        OnPropertyChanged(nameof(StatusText));
    }

    /// <summary>A link of a card (a source's address) goes to the chat's link hook: only <c>http</c> and <c>https</c> open.</summary>
    internal void OpenAnswerLink(Uri address) => _chat?.OpenAnswerLink(address);

    // -- applied on the UI thread, in the order the agent reported them --------------------------------

    internal void AppendText(string text)
    {
        if (_text is null)
        {
            CloseReasoning(DateTimeOffset.UtcNow);
            _text = new MarkdownPart(isStreaming: true, clipboard: _chat?.Clipboard, copyCode: CopyCode);
            Parts.Add(_text);
            OnPropertyChanged(nameof(StatusText));
        }
        _text.Append(text);
    }

    internal void AppendReasoning(string text, DateTimeOffset now)
    {
        if (_reasoning is null)
        {
            _reasoning = new ReasoningPart(now, _strings);
            Parts.Add(_reasoning);
        }
        _reasoning.Append(text);
    }

    internal void ToolStarted(ToolCallStarted e)
    {
        CloseText();
        var part = new ToolCallPart(e.CallId, e.Name, e.Source, e.Class, e.Arguments, _previewLength, _strings);
        _tools[Key(e.CallId, e.Name)] = part;
        Parts.Add(part);
        LinkCard(part);
        OnPropertyChanged(nameof(StatusText));
    }

    internal void ToolCompleted(ToolCallCompleted e)
    {
        if (!_tools.TryGetValue(Key(e.CallId, e.Name), out var part))
        {
            part = new ToolCallPart(e.CallId, e.Name, e.Source, ToolClass.Unknown, null, _previewLength, _strings);
            _tools[Key(e.CallId, e.Name)] = part;
            Parts.Add(part);
            LinkCard(part);
        }
        part.Complete(e.Outcome, e.Result, e.Duration, e.Pictures.Count > 0 ? e.Pictures[0].Data.ToArray() : null);
    }

    internal void AddApproval(PendingApproval pending)
    {
        CloseText();
        var card = new ApprovalPart(pending, _previewLength, _strings);
        AddApprovalPart(card);
        if (card.Tool is { } tool)
        {
            tool.State = ToolCallState.WaitingForApproval;
        }
        State = TurnState.WaitingForApproval;
    }

    /// <summary>
    /// The card goes above its tool's row, so the turn reads in order: asked, allowed (or not), ran. A call id is the model's own
    /// word and a later round may use it again, so only a row that still runs and has no card is this card's call; else the card
    /// waits for the next row with that id (<see cref="LinkCard"/>).
    /// </summary>
    internal void AddApprovalPart(ApprovalPart card)
    {
        if (_tools.TryGetValue(Key(card.Request.CallId, card.ToolName), out var tool) && tool is { Approval: null, IsRunning: true }
            && Parts.IndexOf(tool) is var at and >= 0)
        {
            Parts.Insert(at, card);
            Link(tool, card);
        }
        else
        {
            Parts.Add(card);
        }
    }

    // One item per call (sdk 0.3.7, the owner's pick of 27 Dec 2026): once answered, the card folds into its call's row. The card stays
    // in Parts, so a host that reads the cards still finds it; a skin hides it while IsFolded. The row first: IsFolded reads it.
    private static void Link(ToolCallPart tool, ApprovalPart card)
    {
        tool.Approval = card;
        card.Tool = tool;
    }

    // A row that comes after its card (a restored chat, a call the turn had no row for yet) takes the newest allowed card with its id.
    // A card that was not allowed stays a card: a declined call may have no row, and a later call may use its id again.
    private void LinkCard(ToolCallPart tool)
    {
        if (Parts.OfType<ApprovalPart>().LastOrDefault(p => p.Tool is null && p.IsAllowed && p.Request.CallId == tool.CallId
                && p.ToolName == tool.Name) is { } card)
        {
            Link(tool, card);
        }
    }

    internal void ApprovalDecided(ApprovalRequest request, ApprovalDecision decision)
    {
        var part = Parts.OfType<ApprovalPart>().LastOrDefault(p => p.Request.CallId == request.CallId && p.ToolName == request.ToolName);
        if (part is { IsUnsettled: true })
        {
            if (decision.ForTime is { } time)
            {
                part.ConfirmedFor = time; // the session decides for a time only once the server confirmed the grant
            }
            part.State = decision.Approved
                    ? (decision.ForTime is not null ? ApprovalState.ApprovedForTime
                        : decision.Always ? ApprovalState.ApprovedAlways : decision.ForSession ? ApprovalState.ApprovedForSession : ApprovalState.Approved)
                : decision.Reason == "No answer in time." ? ApprovalState.Expired : ApprovalState.Denied;
        }
        if (part?.Tool is { State: ToolCallState.WaitingForApproval } tool)
        {
            tool.State = ToolCallState.Running;
        }
        if (_state == TurnState.WaitingForApproval && !Parts.OfType<ApprovalPart>().Any(p => p.IsUnsettled))
        {
            State = TurnState.Running;
        }
    }

    /// <summary>
    /// Notices the app gets (the agent's event, the transcript) that the panel does not show: <c>provenance_policy_unread</c>, the
    /// organisation's marking rule could not be read and none was kept. Content still goes only with its signed record. 0.3.5.
    /// </summary>
    private static readonly HashSet<string> HiddenNotices = new(StringComparer.Ordinal) { "provenance_policy_unread" };

    internal void AddNotice(GovernanceNotice notice)
    {
        if (HiddenNotices.Contains(notice.Outcome))
        {
            return;
        }
        if (notice.Outcome == "prompt_blocked")
        {
            State = TurnState.Blocked;
        }
        _unanswered |= notice.Outcome == "empty_answer";
        AddPart(NoticePart.From(notice, _strings));
    }

    internal void AddRestoredNotice(GovernanceNotice notice)
    {
        if (HiddenNotices.Contains(notice.Outcome))
        {
            return;
        }
        _unanswered |= notice.Outcome == "empty_answer";
        Parts.Add(NoticePart.From(notice, _strings));
    }

    internal void Complete(AgentResult result, DateTimeOffset now)
    {
        Id = result.TurnId;
        Outcome = result.Outcome;
        if (result.Usage?.TotalTokenCount is { } tokens && tokens > 0)
        {
            _tokens = tokens;
            OnPropertyChanged(nameof(UsageText));
        }
        Finish(result.Outcome == ChatOutcome.PromptBlocked ? TurnState.Blocked : TurnState.Completed, now);
    }

    /// <summary>The host's turn gate holds this turn back: its line says so.</summary>
    internal void SetWaitingForSlot(bool waiting)
    {
        if (_waitingForSlot != waiting)
        {
            _waitingForSlot = waiting;
            OnPropertyChanged(nameof(StatusText));
        }
    }

    internal void Stop(DateTimeOffset now) => Finish(TurnState.Stopped, now);

    internal void Fail(string message, DateTimeOffset now, string? errorCode = null) => End(message, now, errorCode, refused: false);

    /// <summary>The organisation's rule refused what was sent (<see cref="IsRefused"/>): "Not sent", without "Report a problem" and "Try again".</summary>
    internal void Refuse(string message, DateTimeOffset now, string? errorCode = null) => End(message, now, errorCode, refused: true);

    private void End(string message, DateTimeOffset now, string? errorCode, bool refused)
    {
        _refused = refused;
        ErrorCode = errorCode;
        ErrorMessage = message;
        OnPropertyChanged(nameof(IsRefused));
        OnPropertyChanged(nameof(ErrorTitle));
        OnPropertyChanged(nameof(CanReport));
        ReportCommand.NotifyCanExecuteChanged();
        Finish(TurnState.Failed, now);
    }

    /// <summary>For a turn read back from the transcript.</summary>
    internal void Restore(TurnState state, ChatOutcome? outcome, long? tokens)
    {
        _state = state;
        _outcome = outcome;
        _tokens = tokens;
    }

    /// <summary>The language changed: the turn and its parts are drawn again in it.</summary>
    internal void Retext(UiStrings strings)
    {
        _strings = strings;
        foreach (var part in Parts)
        {
            part.Retext(strings);
        }
        OnPropertyChanged(string.Empty);
    }

    internal void AddRestoredText(string text) => Parts.Add(new MarkdownPart(text, clipboard: _chat?.Clipboard, copyCode: CopyCode));

    internal ToolCallPart AddRestoredTool(string callId, string name, string source, ToolClass toolClass)
    {
        var part = new ToolCallPart(callId, name, source, toolClass, null, _previewLength, _strings);
        _tools[Key(callId, name)] = part;
        Parts.Add(part);
        LinkCard(part);
        return part;
    }

    internal ToolCallPart? FindTool(string callId, string name) => _tools.TryGetValue(Key(callId, name), out var p) ? p : null;

    private void Finish(TurnState state, DateTimeOffset now)
    {
        CloseReasoning(now);
        CloseText();
        foreach (var approval in Parts.OfType<ApprovalPart>().Where(p => p.IsUnsettled))
        {
            approval.State = state == TurnState.Stopped ? ApprovalState.Stopped : ApprovalState.Expired;
        }
        foreach (var tool in _tools.Values.Where(t => t.IsRunning))
        {
            tool.State = ToolCallState.Cancelled;
        }
        _elapsed = now - Timestamp;
        OnPropertyChanged(nameof(DurationText));
        State = state;
        OnPropertyChanged(nameof(AnswerText));
    }

    /// <summary>Text after a tool call starts a new block of text, below it (as Copilot shows it).</summary>
    private void CloseText()
    {
        if (_text is not null)
        {
            _text.IsStreaming = false;
            _text = null;
        }
        CloseReasoning(DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Thinking ends where an answer, a tool call or a part starts; thinking after it is a block of its own, below it, so
    /// "Thought for" never counts a tool's run, an approval's wait or the answer's streaming.
    /// </summary>
    private void CloseReasoning(DateTimeOffset now)
    {
        if (_reasoning is { IsStreaming: true } r)
        {
            r.Complete(now);
        }
        _reasoning = null;
    }

    /// <summary>A code block's Copy: code is exempt from marking, but the copy is recorded as exempt like any other.</summary>
    private void CopyCode(string code)
    {
        if (_chat is { } chat)
        {
            _ = chat.CopyAsync(code, null, true, Id);
        }
    }

    private const int CopyStatusMilliseconds = 3000;

    private async Task CopyAsync()
    {
        if (_chat is null)
        {
            return;
        }
        var text = AnswerText;
        var outcome = await _chat.CopyAsync(text, Markdown.MarkdownSerializer.MarkdownToHtml(text), false, Id).ConfigureAwait(true);
        var count = ++_copyCount;
        _copyStays = outcome is not CopyOutcome.Copied; // a refusal or a note is a sentence to read: no time limit
        CopyStatus = outcome switch
        {
            CopyOutcome.Copied => _strings.Copied,
            CopyOutcome.Unmarked => _strings.UnmarkedNote,
            CopyOutcome.Unsigned => _strings.UnsignedNote,
            _ => _strings.CopyRefused,
        };
        OnPropertyChanged(nameof(CanCloseCopyStatus)); // the same sentence again still stays
        CloseCopyStatusCommand.NotifyCanExecuteChanged();
        if (!_copyStays)
        {
            _ = ClearCopyStatusAsync(count, CopyStatusMilliseconds);
        }
    }

    /// <summary>Clears "Copied" after a few seconds, unless another copy has said something since; the command is free again meanwhile.</summary>
    private async Task ClearCopyStatusAsync(int count, int milliseconds)
    {
        await Task.Delay(milliseconds).ConfigureAwait(true);
        if (count == _copyCount)
        {
            CopyStatus = "";
        }
    }

    private void CloseCopyStatus()
    {
        if (!HasCopyStatus)
        {
            return;
        }
        _copyCount++;
        _copyStays = false;
        CopyStatus = "";
    }

    private static string Key(string callId, string name) => callId + "\u0001" + name;
}
