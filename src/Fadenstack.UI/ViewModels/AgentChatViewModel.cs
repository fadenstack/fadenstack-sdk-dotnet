using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fadenstack.Agents;
using Fadenstack.Agents.Sessions;
using Fadenstack.Models;
using Fadenstack.Tools;
using Fadenstack.UI.Services;
using Fadenstack.UI.Settings;

namespace Fadenstack.UI.ViewModels;

/// <summary>
/// A chat with one agent, for any skin: the conversation as turns, the composer, the tool-mode picker, the
/// session history. The agent runs on a background thread; its events reach the UI thread in batches, one
/// per <see cref="AgentChatOptions.RenderInterval"/>, however fast it streams. Opened sessions show their
/// latest turns and load older ones on request, so long sessions open fast and stay light.
/// </summary>
public sealed class AgentChatViewModel : ObservableObject, IDisposable
{
    private readonly FadenstackAgent _agent;
    private readonly ApprovalBroker _approvals;
    private readonly IUiDispatcher _dispatcher;
    private readonly AgentChatOptions _options;
    private readonly RenderBatcher _batcher;
    private readonly List<IAgentEventRenderer> _renderers;
    private readonly object _approvalGate = new();
    private readonly object _reasoningKey = new();
    private readonly Dictionary<string, PendingApproval> _waitingForEvent = new();
    private readonly HashSet<string> _eventsWithoutRequest = new();
    private ChatSession? _session;
    private CancellationTokenSource? _stop;

    /// <summary>A send or command is on its way but has not started its turn: the host's BeforeSend or the slot still holds it.</summary>
    private volatile bool _held;

    // Set only inside a waiting message's BeforeSend, and it flows with the calls that makes: the chips those add. What the person
    // attaches meanwhile comes from a click, not from BeforeSend, so it is not among them.
    private readonly AsyncLocal<HashSet<AttachmentViewModel>?> _fromBeforeSend = new();
    private bool _isWaitingForSlot;
    private TurnViewModel? _current;
    private List<List<TranscriptEntry>> _history = new();
    private int _loadedFrom;
    private string _title = "";
    private Dictionary<string, JsonElement>? _profileUi;
    private readonly IReadOnlyList<string> _languages;
    private readonly IPreferenceStore _preferences;
    private readonly string? _locked;
    private UiStrings _strings;
    private string _language = Automatic;
    private bool _languagePicked;
    private IReadOnlyList<LanguageOption> _languageOptions = Array.Empty<LanguageOption>();
    private bool _isSettingsOpen;
    private string _input = "";
    private bool _isReady;

    /// <summary>The start failed: <see cref="IsStarting"/> stays false although <see cref="OpenSessionAsync"/> clears the error line.</summary>
    private bool _startFailed;
    private bool _earlierDataSetAside;
    private bool _earlierDataSetAsideSeen;
    private bool _earlierDataOtherAddress;
    private bool _earlierDataOtherAddressSeen;
    private bool _isBusy;
    private Opening? _opening; // the chat picked last while it is read; a later pick ("new chat", another chat, deleting it) drops it
    private bool _isHistoryOpen;
    private bool _isModeMenuOpen;
    private bool _isReasoningMenuOpen;
    private ReasoningOption? _selectedReasoning;
    private bool _signInRequired;
    private string? _error;
    private ToolModeOption _selectedMode;
    private readonly ToolModeOption _bypassOption;
    private CancellationTokenSource? _bypassAsk;
    private CancellationTokenSource _pins = new(); // the keeps in progress ("Keep attached") read with its token; a new chat and Dispose cancel it
    private readonly List<AttachmentViewModel> _watched = new(); // the chips whose Id this chat follows
    private AgentProfile? _profile;
    private AboutInfo _about;
    private PanelLink? _brandingLink;
    private bool _isAboutOpen;
    private readonly ReportProblemViewModel _report;

    public AgentChatViewModel(FadenstackAgent agent, ApprovalBroker approvals, IUiDispatcher dispatcher, AgentChatOptions? options = null)
    {
        _agent = agent ?? throw new ArgumentNullException(nameof(agent));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _options = options ?? new AgentChatOptions();
        _languages = ((IEnumerable<string>?)_options.Languages ?? UiStrings.BuiltInLanguages).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _preferences = _options.Preferences ?? PreferenceDefaults.Create();
        _locked = _options.Strings is null && _options.LockedLanguage is { } locked ? Nearest(Culture(locked)) : null;
        if (CanChangeLanguage && Offered(Read()) is { } saved)
        {
            _language = saved;
        }
        _strings = Resolve();
        _languageOptions = BuildLanguageOptions();
        (_about, _brandingLink) = BuildAbout();
        _batcher = new RenderBatcher(dispatcher, _options.RenderInterval);
        _renderers = _options.Renderers.Concat(new IAgentEventRenderer[] { new CitationsRenderer(), new PiiRenderer(), new PicturesUncheckedRenderer(), new UnmarkedRenderer(() => TellUnmarked), new FallbackRenderer() }).ToList();
        ToolModes = new ObservableCollection<ToolModeOption>(new[] { ToolMode.Off, ToolMode.ReadOnly, ToolMode.Ask, ToolMode.Auto }
            .Select(m => new ToolModeOption(m, Strings)));
        _bypassOption = new ToolModeOption(ToolMode.Bypass, Strings) { IsAvailable = false };
        _selectedMode = ToolModes[2];
        ReasoningOptions = new ObservableCollection<ReasoningOption>();
        _approvals.Requested += OnApprovalRequested;
        _agent.TurnedOffChanged += OnAgentTurnedOffChanged;
        _agent.StoppedHere += OnAgentStoppedHere;
        CheckAgainCommand = new AsyncRelayCommand(CheckAgainAsync);
        DismissEarlierDataSetAsideCommand = new RelayCommand(DismissEarlierDataSetAside);
        DismissEarlierDataOtherAddressCommand = new RelayCommand(DismissEarlierDataOtherAddress);
        Grants = new GrantsViewModel(agent, approvals, dispatcher, _strings, Stop, () => _session, async () => { await StartBypassAsync(); });
        ContentLogging = new ContentLoggingBandViewModel(ContentLoggingSource.For(agent), dispatcher, () => Strings, _options.Clock);
        Grants.BypassEnded += OnBypassEnded;
        Grants.Ticked += (_, _) => ShowBypassTimes();
        SkillPicker = new SkillPickerViewModel(ct => _agent.ListSkillsAsync(null, ct), PickSkill, () => Strings, _options.Clock);

        InitializeCommand = new AsyncRelayCommand(InitializeAsync);
        SetLanguageCommand = new ItemCommand<string>(id => SetLanguage(id ?? Automatic), _ => CanChangeLanguage);
        ToggleTellUnmarkedCommand = new RelayCommand(() => TellUnmarked = !TellUnmarked);
        SendCommand = new AsyncRelayCommand(() => SendAsync(Input), () => CanSend);
        // Concurrent: the Enter that started a turn is still running while the next Enter steers it.
        SubmitCommand = new AsyncRelayCommand(() => _isBusy ? Task.FromResult(AddPending(PendingKind.Steer)) : SendAsync(Input), () => CanSend || CanSteer,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
        SteerCommand = new RelayCommand(() => AddPending(PendingKind.Steer), () => CanSteer);
        QueueCommand = new RelayCommand(() => AddPending(PendingKind.Queue), () => CanSteer);
        StopAndSendCommand = new RelayCommand(StopAndSend, () => CanSteer);
        RemovePendingCommand = new ItemCommand<PendingMessageViewModel>(p =>
        {
            if (p is not null && Pending.Remove(p))
            {
                OnPropertyChanged(nameof(HasPending));
            }
        });
        SendSuggestionCommand = new AsyncItemCommand<string>(s => SendAsync(s ?? ""), _ => _isReady && !_isBusy && _opening is null && !IsAgentOff);
        StopCommand = new RelayCommand(Stop, () => _isBusy);
        NewChatCommand = new RelayCommand(NewChat, () => _isReady && !_isBusy);
        OpenSessionCommand = new AsyncItemCommand<SessionItemViewModel>(s => s is null ? Task.CompletedTask : OpenSessionAsync(s.Id),
            _ => _isReady && !_isBusy);
        DeleteSessionCommand = new AsyncItemCommand<SessionItemViewModel>(DeleteSessionAsync, _ => !_isBusy);
        LoadEarlierCommand = new AsyncRelayCommand(LoadEarlierAsync, () => HasEarlierTurns);
        ToggleHistoryCommand = new AsyncRelayCommand(ToggleHistoryAsync);
        RemoveAttachmentCommand = new ItemCommand<AttachmentViewModel>(a =>
        {
            if (a is not null)
            {
                Attachments.Remove(a);
            }
        });
        // Concurrent: another chip can be kept while one is being read.
        PinAttachmentCommand = new AsyncItemCommand<AttachmentViewModel>(a => a is null ? Task.CompletedTask : PinAttachmentAsync(a), CanPin,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
        Attachments.CollectionChanged += (_, e) =>
        {
            if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Replace && _fromBeforeSend.Value is { } added)
            {
                foreach (AttachmentViewModel chip in e.NewItems!)
                {
                    added.Add(chip);
                }
            }
            RefreshPinned();
        };
        RemoveSkillCommand = new ItemCommand<SkillOption>(s =>
        {
            if (s is not null)
            {
                RemoveSkill(s.Slug);
            }
        });
        SelectToolModeCommand = new ItemCommand<ToolModeOption>(option =>
        {
            if (option is { Mode: ToolMode.Bypass, IsAvailable: true })
            {
                _ = StartBypassAsync(); // only its confirmation and the server's grant switch it on (sdk/09 L-58, L-59)
            }
            else if (option is { IsAvailable: true })
            {
                SelectedToolMode = option;
            }
            IsModeMenuOpen = false;
        }, option => option is { IsAvailable: true });
        SelectReasoningCommand = new ItemCommand<ReasoningOption>(option =>
        {
            if (option is not null)
            {
                SelectedReasoning = option;
            }
            IsReasoningMenuOpen = false;
        }, option => option is not null);
        ResetApprovalsCommand = new AsyncRelayCommand(ResetApprovalsAsync, () => _isReady);
        OpenAboutCommand = new RelayCommand(OpenAbout);
        CloseAboutCommand = new RelayCommand(() => IsAboutOpen = false);
        CopyDetailsCommand = new RelayCommand(() => Clipboard.SetText(About.Details));
        OpenLinkCommand = new ItemCommand<PanelLink>(OpenLink, link => link is not null);
        _report = new ReportProblemViewModel(this);
        OpenReportCommand = new RelayCommand(() => OpenReport(null, null));
    }

    // -- state ---------------------------------------------------------------------------------------

    /// <summary>The settings' pick that follows the host's language.</summary>
    public const string Automatic = "auto";

    private const string LanguagePreference = "language";

    /// <summary>The preference that turns the notice for an answer without an AI mark on ("1"); off when absent.</summary>
    public const string TellUnmarkedPreference = "tell-unmarked";

    /// <summary>The chat's texts, in the language the user picked (or the host's): the skin binds its labels to them.</summary>
    public UiStrings Strings
    {
        get => _strings;
        private set => SetProperty(ref _strings, value);
    }

    /// <summary>The settings' language: <see cref="Automatic"/> (the host's language) or a tag of <see cref="LanguageOptions"/>.</summary>
    public string Language => _locked ?? _language;

    /// <summary>The languages to pick from, "Automatic" first, each named in itself; none when the host fixed the texts.</summary>
    public IReadOnlyList<LanguageOption> LanguageOptions => _languageOptions;

    /// <summary>The user can pick a language: the host did not fix the texts, nor the organisation the language.</summary>
    public bool CanChangeLanguage => _options.Strings is null && _locked is null && _languages.Count > 1;

    /// <summary>The organisation fixed the language: the settings show it without a choice.</summary>
    public bool IsLanguageLocked => _options.Strings is null && _locked is not null;

    /// <summary>The settings have a language to show: a choice, or the one fixed.</summary>
    public bool HasLanguageSettings => CanChangeLanguage || IsLanguageLocked;

    /// <summary>The settings menu is open (presentation state, so the skin needs no code).</summary>
    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        set
        {
            if (SetProperty(ref _isSettingsOpen, value) && value && _isReady)
            {
                _ = Grants.LoadCommand.ExecuteAsync(null); // Settings → Approvals as it is now
            }
        }
    }

    /// <summary>Picks a language (its id: <see cref="Automatic"/> or a tag).</summary>
    public IRelayCommand<string> SetLanguageCommand { get; }

    /// <summary>
    /// Show a quiet notice after an answer that carries no machine-readable AI mark because the organisation allowed
    /// the model to answer without one. Off by default; kept per user in the preferences, like the language.
    /// </summary>
    public bool TellUnmarked
    {
        get => _tellUnmarked ??= ReadTellUnmarked();
        set
        {
            if (TellUnmarked == value)
            {
                return;
            }
            _tellUnmarked = value;
            OnPropertyChanged();
            try
            {
                _preferences.Set(TellUnmarkedPreference, value ? "1" : null);
            }
            catch (Exception)
            {
                // not remembered: still this chat's choice
            }
        }
    }

    /// <summary>Flips <see cref="TellUnmarked"/> (the settings item).</summary>
    public IRelayCommand ToggleTellUnmarkedCommand { get; }

    private bool? _tellUnmarked;

    private bool ReadTellUnmarked()
    {
        try
        {
            return _preferences.Get(TellUnmarkedPreference) == "1";
        }
        catch (Exception)
        {
            return false; // the store failed: hidden
        }
    }

    // -- About and the links ---------------------------------------------------------------------------

    /// <summary>
    /// What About shows (the settings' last item): the agent, the app, the SDK, the server, the links. It is there before
    /// the agent starts, too, and follows the panel's language.
    /// </summary>
    public AboutInfo About
    {
        get => _about;
        private set => SetProperty(ref _about, value);
    }

    /// <summary>About is open (presentation state, so the skin needs no code).</summary>
    public bool IsAboutOpen
    {
        get => _isAboutOpen;
        set => SetProperty(ref _isAboutOpen, value);
    }

    /// <summary>The footer's link shows (<see cref="AgentChatOptions.Branding"/>).</summary>
    public bool Branding => _options.Branding;

    /// <summary>
    /// The footer's "Fadenstack" link, on its own line under the AI notice (<c>ref=&lt;app&gt;-panel</c>); null when the
    /// host turned <see cref="AgentChatOptions.Branding"/> off.
    /// </summary>
    public PanelLink? BrandingLink
    {
        get => _brandingLink;
        private set => SetProperty(ref _brandingLink, value);
    }

    /// <summary>Opens About, closing the menus.</summary>
    public IRelayCommand OpenAboutCommand { get; }

    public IRelayCommand CloseAboutCommand { get; }

    /// <summary>Copies <see cref="AboutInfo.Details"/> (<see cref="AgentChatOptions.Clipboard"/>).</summary>
    public IRelayCommand CopyDetailsCommand { get; }

    /// <summary>Opens one of the panel's links (<see cref="PanelLink"/>) through <see cref="LinkRequested"/>.</summary>
    public IRelayCommand<PanelLink> OpenLinkCommand { get; }

    /// <summary>
    /// The "Report a problem" sheet: to whom a report goes and what the mail says. About's button opens it
    /// (<see cref="OpenReportCommand"/>); so does the link on a failed turn.
    /// </summary>
    public ReportProblemViewModel Report => _report;

    /// <summary>About's "Report a problem": opens the sheet over About, with no error.</summary>
    public IRelayCommand OpenReportCommand { get; }

    /// <summary>
    /// Opens the "Report a problem" sheet; a failed turn's link passes its error's code (and the server's request id, where the error has one,
    /// which the .NET errors do not yet).
    /// </summary>
    public void OpenReport(string? errorCode, string? requestId) => _report.Open(errorCode, requestId);

    internal FadenstackAgent Agent => _agent;

    internal AgentProfile? CurrentProfile => _profile;

    /// <summary>The host's own support address (<see cref="AgentChatOptions.SupportEmail"/>): standalone only.</summary>
    internal string? HostSupportEmail => _options.SupportEmail;

    internal DateTimeOffset Now() => _options.Clock();

    internal void Post(Action action) => _dispatcher.Post(action);

    /// <summary>Hands a link (the sheet's <c>mailto:</c> or <c>file:</c>) to <see cref="LinkRequested"/>.</summary>
    internal void RequestLink(Uri url) => LinkRequested?.Invoke(this, url);

    /// <summary>
    /// A link of the panel's is to open: the skin opens it in the browser (the WPF skin through <c>MarkdownText.OpenLink</c>,
    /// which a host can replace). The view model never opens anything itself.
    /// </summary>
    public event EventHandler<Uri>? LinkRequested;

    /// <summary>
    /// A link from an answer's card (a source's address) is to open: the same hook the links in an answer use, and the same rule as
    /// for them -- web addresses only (<see cref="PanelLinkPolicy.OpensFromAnswer"/>), anything else is dropped here.
    /// </summary>
    internal void OpenAnswerLink(Uri address)
    {
        if (PanelLinkPolicy.OpensFromAnswer(address))
        {
            LinkRequested?.Invoke(this, address);
        }
    }

    /// <summary>Opens <paramref name="link"/> (<see cref="LinkRequested"/>).</summary>
    public void OpenLink(PanelLink? link)
    {
        if (link is not null)
        {
            LinkRequested?.Invoke(this, link.Url);
        }
    }

    public string Title
    {
        get => _title;
        private set
        {
            if (SetProperty(ref _title, value))
            {
                OnPropertyChanged(nameof(SessionTitle));
            }
        }
    }

    /// <summary>
    /// The open chat's name for a header: its title in the chat list ("New chat" until it has one), or the agent's name
    /// while no chat is open yet.
    /// </summary>
    public string SessionTitle => _session is { } open && Sessions.FirstOrDefault(s => s.Id == open.Id) is { } item ? item.Title : _title;

    /// <summary>
    /// The agent's greeting for an empty chat (profile <c>ui.greeting</c>), in the panel's language when the definition
    /// has it (<c>ui.languages.&lt;tag&gt;.greeting</c>).
    /// </summary>
    public string Greeting => UiField("greeting") is { ValueKind: JsonValueKind.String } greeting
        ? greeting.GetString() ?? ""
        : _title.Length > 0 ? Strings.GreetingFallback(_title) : "";

    /// <summary>Prompts to start with (profile <c>ui.suggestions</c>), in the panel's language when the definition has them.</summary>
    public ObservableCollection<string> Suggestions { get; } = new();

    public ObservableCollection<TurnViewModel> Turns { get; } = new();

    /// <summary>Context that goes with the next message (chips in the composer).</summary>
    public ObservableCollection<AttachmentViewModel> Attachments { get; } = new();

    /// <summary>The skills list the composer opens on <c>$</c> (or <c>/</c> at the start); skins draw it while it is open.</summary>
    public SkillPickerViewModel SkillPicker { get; }

    /// <summary>The skills picked for the next message (chips in the composer); sending takes them.</summary>
    public ObservableCollection<SkillOption> PickedSkills { get; } = new();

    /// <summary>The server offers skills: typing <c>$</c> in the composer lists them.</summary>
    public bool CanPickSkills => _profile?.Skills == true;

    /// <summary>
    /// The agent's model sees pictures: a picture can go with a message (<see cref="AttachPicture"/>). An agent on the person's own
    /// model (standalone) whose vision is not known (null: a connection saved before the check looked at pictures) lets a picture
    /// through; only a "no" (false) refuses. With a Fadenstack server the server's word stands: only a "yes" does.
    /// </summary>
    // The agent's profile as it is now, not as it was when the panel started: a session that starts reads it again (sdk 0.3.1).
    public bool CanAttachPictures => (_profile is null ? null : _agent.ProfileOrNull ?? _profile) is { } profile
        && (profile.Vision == true || (profile.Vision is null && _agent.Connection == AgentConnection.Standalone));

    /// <summary>The forced profile re-read a refused picture started (<see cref="AttachPicture"/>); done when there is none. Tests await it.</summary>
    internal Task PictureSupportCheck { get; private set; } = Task.CompletedTask;

    private DateTimeOffset _picturesRereadAt = DateTimeOffset.MinValue;

    /// <summary>
    /// A picture met a profile that does not say the model sees pictures: the profile is read again now, at most every 30 seconds (the App
    /// Session, 21 Nov: a panel started during a gateway restart kept "does not see pictures"). When it now does, the message goes and the
    /// person can add the picture again. A failed read keeps the profile held.
    /// </summary>
    private async Task RereadForPicturesAsync()
    {
        var now = _options.Clock();
        if (_profile is null || now - _picturesRereadAt < TimeSpan.FromSeconds(30))
        {
            return;
        }
        _picturesRereadAt = now;
        try
        {
            await _agent.RereadProfileAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is FadenstackException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            return;
        }
        _dispatcher.Post(() =>
        {
            OnPropertyChanged(nameof(CanAttachPictures));
            if (CanAttachPictures && Error == Strings.PicturesNotSeen)
            {
                Error = null;
            }
        });
    }

    public bool IsEmpty => Turns.Count == 0;

    /// <summary>Older turns of an opened session that are not shown yet.</summary>
    public bool HasEarlierTurns => _loadedFrom > 0;

    public ObservableCollection<SessionItemViewModel> Sessions { get; } = new();

    public string? CurrentSessionId => _session?.Id;

    /// <summary>
    /// The session this chat shows; null before its first message and after "new chat". A host that offers a grant in this
    /// chat (<see cref="ChatSession.OfferWorkAsync"/>, <see cref="ChatSession.StartBypassAsync"/>) uses this one, so the card
    /// lands in this chat and the grant belongs to its conversation.
    /// </summary>
    public ChatSession? Session => _session;

    /// <summary>The composer's text; a <c>$</c> at its end (or <c>/</c> as the whole of it) opens the skill picker, narrowed by what follows.</summary>
    public string Input
    {
        get => _input;
        set
        {
            if (SetProperty(ref _input, value))
            {
                OnPropertyChanged(nameof(CanSend));
                SendCommand.NotifyCanExecuteChanged();
                RefreshSteering();
                if (CanPickSkills && SkillToken.Find(value) is { } token)
                {
                    SkillPicker.Show(token.Query);
                }
                else
                {
                    SkillPicker.Close();
                }
            }
        }
    }

    public bool CanSend => _isReady && !_isBusy && _opening is null && !IsAgentOff && !string.IsNullOrWhiteSpace(_input);

    /// <summary>
    /// Whether the composer's message can be sent while a turn runs (steering, sdk 0.3.7, after VS Code Copilot): after the
    /// turn's current step (<see cref="SteerCommand"/>, what Enter does then), when the answer is finished
    /// (<see cref="QueueCommand"/>), or at once after a stop (<see cref="StopAndSendCommand"/>).
    /// </summary>
    public bool CanSteer => _isReady && _isBusy && !_composerHeld && _opening is null && !IsAgentOff && !string.IsNullOrWhiteSpace(_input);

    /// <summary>
    /// The messages sent while the chat was busy, in the order they go out: those for after the current step first, then those
    /// for when the answer is finished. When the turn ends they are sent. After a plain Stop they go back into the composer
    /// instead, so nothing the person stopped runs on, and nothing they wrote is lost.
    /// </summary>
    public ObservableCollection<PendingMessageViewModel> Pending { get; } = new();

    public bool HasPending => Pending.Count > 0;

    /// <summary>
    /// The organisation turned this agent off (<see cref="FadenstackAgent.TurnedOff"/>): the chat shows <see cref="AgentOffText"/> with
    /// "Check again" (<see cref="CheckAgainCommand"/>), and the composer is disabled. TypeScript: <c>isAgentOff</c>.
    /// </summary>
    public bool IsAgentOff => _agent.TurnedOff;

    /// <summary>The notice: "Your organisation turned this agent off." in the panel's language.</summary>
    public string AgentOffText => Strings.AgentTurnedOff;

    /// <summary>The label of the button under the notice.</summary>
    public string CheckAgainText => Strings.AgentTurnedOffCheckAgain;

    /// <summary>
    /// The SDK set a person's earlier data folder aside at start (<see cref="FadenstackAgent.EarlierDataSetAside"/>): the chat shows
    /// <see cref="EarlierDataSetAsideText"/> in a strip at the top, with one button (<see cref="DismissEarlierDataSetAsideCommand"/>).
    /// Read once the agent has started, because the SDK sets the flag during its start; false again once the person dismissed it.
    /// </summary>
    public bool IsEarlierDataSetAside => _earlierDataSetAside;

    /// <summary>The strip's text, in the panel's language.</summary>
    public string EarlierDataSetAsideText => Strings.EarlierDataSetAside;

    /// <summary>The label of the strip's button.</summary>
    public string EarlierDataSetAsideDismissText => Strings.EarlierDataSetAsideDismiss;

    /// <summary>
    /// The strip's button: the person has seen the notice. It removes the SDK's flag and hides the strip. If the flag cannot be removed
    /// (an I/O or access error), the strip is hidden for this run anyway, and it shows again at the next start.
    /// </summary>
    public IRelayCommand DismissEarlierDataSetAsideCommand { get; }

    private void DismissEarlierDataSetAside()
    {
        _earlierDataSetAsideSeen = true;
        try
        {
            _agent.AcknowledgeEarlierDataSetAside();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the flag stays; the strip is hidden for this run and shows again at the next start
        }
        SetEarlierDataSetAside(false);
    }

    private void SetEarlierDataSetAside(bool value)
    {
        if (_earlierDataSetAside != value)
        {
            _earlierDataSetAside = value;
            OnPropertyChanged(nameof(IsEarlierDataSetAside));
        }
    }

    /// <summary>
    /// Earlier data of this person's user id is on the device for another server address (<see cref="FadenstackAgent.EarlierDataOtherAddress"/>):
    /// the chat shows <see cref="EarlierDataOtherAddressText"/> in a strip at the top, with one button
    /// (<see cref="DismissEarlierDataOtherAddressCommand"/>). Read once the agent has started; false again once the person dismissed it.
    /// </summary>
    public bool IsEarlierDataOtherAddress => _earlierDataOtherAddress;

    /// <summary>The strip's text, in the panel's language. It names nothing of the data.</summary>
    public string EarlierDataOtherAddressText => Strings.EarlierDataOtherAddress;

    /// <summary>The label of the strip's button ("OK").</summary>
    public string EarlierDataOtherAddressDismissText => Strings.EarlierDataSetAsideDismiss;

    /// <summary>
    /// The strip's button: the person has seen the notice. It removes the SDK's flag and hides the strip. If the flag cannot be removed
    /// (an I/O or access error), the strip is hidden for this run anyway, and it shows again at the next start.
    /// </summary>
    public IRelayCommand DismissEarlierDataOtherAddressCommand { get; }

    private void DismissEarlierDataOtherAddress()
    {
        _earlierDataOtherAddressSeen = true;
        try
        {
            _agent.AcknowledgeEarlierDataOtherAddress();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the flag stays; the strip is hidden for this run and shows again at the next start
        }
        SetEarlierDataOtherAddress(false);
    }

    private void SetEarlierDataOtherAddress(bool value)
    {
        if (_earlierDataOtherAddress != value)
        {
            _earlierDataOtherAddress = value;
            OnPropertyChanged(nameof(IsEarlierDataOtherAddress));
        }
    }

    /// <summary>The composer takes input: the chat is ready and the agent is not off.</summary>
    public bool IsInputEnabled => _isReady && !IsAgentOff;

    /// <summary>"Check again": reads the agent's profile again (<see cref="FadenstackAgent.CheckAgainAsync"/>); <c>enabled: true</c> clears the notice.</summary>
    public IAsyncRelayCommand CheckAgainCommand { get; }

    private async Task CheckAgainAsync()
    {
        try
        {
            await _agent.CheckAgainAsync();
        }
        catch (Exception e) when (e is FadenstackException or HttpRequestException)
        {
            // the server cannot be reached: the notice stays, and the person can try again
        }
    }

    private void OnAgentTurnedOffChanged(object? sender, EventArgs e) => _dispatcher.Post(() =>
    {
        OnPropertyChanged(nameof(IsAgentOff));
        OnPropertyChanged(nameof(IsInputEnabled));
        Refresh();
    });

    /// <summary>
    /// The panel is still starting: not ready, no start error and the agent is not off. The composer shows
    /// <see cref="UiStrings.ToolsStateStarting"/> beside the disabled Send button, so a person knows why. TS: <c>isStarting</c>.
    /// </summary>
    public bool IsStarting => !_isReady && !_startFailed && _error is null && !IsAgentOff;

    public bool IsReady
    {
        get => _isReady;
        private set
        {
            if (SetProperty(ref _isReady, value))
            {
                Refresh();
            }
        }
    }

    /// <summary>A message is on its way: the host's <see cref="AgentChatOptions.BeforeSend"/> or its turn is running.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                Refresh();
            }
        }
    }

    /// <summary>The turn is held back by the host's <see cref="AgentChatOptions.TurnGate"/> until a slot is free.</summary>
    public bool IsWaitingForSlot
    {
        get => _isWaitingForSlot;
        private set => SetProperty(ref _isWaitingForSlot, value);
    }

    public bool IsHistoryOpen
    {
        get => _isHistoryOpen;
        set => SetProperty(ref _isHistoryOpen, value);
    }

    /// <summary>The agent needs a sign-in first (the host shows its sign-in, then calls <see cref="InitializeAsync"/>).</summary>
    public bool SignInRequired
    {
        get => _signInRequired;
        private set => SetProperty(ref _signInRequired, value);
    }

    public string? Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(IsStarting));
            }
        }
    }

    public ObservableCollection<ToolModeOption> ToolModes { get; }

    /// <summary>
    /// The band while content logging is on (8.1): "Content logging is on until 14:30. Prompts and answers are written to the app's logs." and
    /// Stop. The skins show it above the conversation, in the compact chat too. TS: <c>contentLogging</c>.
    /// </summary>
    public ContentLoggingBandViewModel ContentLogging { get; }

    /// <summary>The mode menu is open (presentation state, so the skin needs no code).</summary>
    public bool IsModeMenuOpen
    {
        get => _isModeMenuOpen;
        set => SetProperty(ref _isModeMenuOpen, value);
    }

    /// <summary>
    /// The user's pick for this chat. New chats start in the agent's default, never in Bypass. Bypass is not set here:
    /// only its confirmation and the server's grant switch it on (<see cref="StartBypassAsync"/>); picking another mode
    /// while in Bypass ends it at once.
    /// </summary>
    public ToolModeOption SelectedToolMode
    {
        get => _selectedMode;
        set
        {
            if (value is null || !value.IsAvailable || value.Mode == ToolMode.Bypass || !SetProperty(ref _selectedMode, value))
            {
                return;
            }
            if (_session is not null)
            {
                var bypass = _session.Bypass;
                _session.ToolMode = value.Mode;
                if (bypass is not null)
                {
                    _ = EndBypassQuietlyAsync(bypass); // leaving Bypass ends it (L-63), not only before the next turn
                }
            }
            OnPropertyChanged(nameof(ToolModeHint));
        }
    }

    /// <summary>
    /// Asks for Bypass in this chat (the mode picker's Bypass entry): the confirmation shows above the composer, and only the
    /// person's click on it, then the server's grant, switch the chat to Bypass. A chat without a conversation yet gets
    /// one, which goes again when nothing came of it. True once Bypass is on.
    /// </summary>
    public async Task<bool> StartBypassAsync()
    {
        IsModeMenuOpen = false;
        if (!_isReady || !_bypassOption.IsAvailable || _session?.Bypass is not null)
        {
            return false;
        }
        _bypassAsk?.Cancel();
        var ask = _bypassAsk = new CancellationTokenSource();
        ChatSession? made = null;
        try
        {
            if (_session is null)
            {
                made = _session = await _agent.StartSessionAsync(_selectedMode.Mode, ask.Token);
                OnPropertyChanged(nameof(CurrentSessionId));
            }
            var session = _session;
            var (on, unsaid) = await Grants.StartBypassAsync(session, ask.Token);
            if (on && _session == session)
            {
                SetProperty(ref _selectedMode, _bypassOption, nameof(SelectedToolMode));
                OnPropertyChanged(nameof(ToolModeHint));
                return true;
            }
            if (unsaid is not null)
            {
                Error = ErrorText(unsaid);
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception e)
        {
            Error = ErrorText(e);
            return false;
        }
        finally
        {
            if (made is not null && _session == made && made.Bypass is null && Turns.Count == 0)
            {
                await ForgetAsync(made); // a declined confirmation leaves no conversation
            }
            if (_bypassAsk == ask)
            {
                _bypassAsk = null;
            }
            ask.Dispose();
        }
    }

    /// <summary>
    /// What the pick means here, including a limit the server sets: the agent's own highest level (its author's word)
    /// or the organisation's ceiling, each said as what it is (38 §7).
    /// </summary>
    public string ToolModeHint
    {
        get
        {
            var ceiling = _agent.Ceiling;
            var effective = Fadenstack.Tools.ToolModes.Narrowest(_selectedMode.Mode, ceiling);
            if (effective == _selectedMode.Mode)
            {
                return _selectedMode.Description;
            }
            var label = ToolModes.First(o => o.Mode == effective).Label;
            var agentMax = _isReady ? Fadenstack.Tools.ToolModes.ParseMode(_agent.Profile.ToolModes.Max) : null;
            return agentMax == ceiling
                ? Strings.LimitedByAgent(_selectedMode.Description, label)
                : Strings.LimitedTo(_selectedMode.Description, label);
        }
    }

    // -- how long the agent thinks ---------------------------------------------------------------------

    /// <summary>The levels of thinking the agent offers (its profile's <c>ui.reasoning</c>); empty until it started.</summary>
    public ObservableCollection<ReasoningOption> ReasoningOptions { get; }

    /// <summary>
    /// Whether the thinking pill and its menu show: not for an agent that offers no level (a standalone agent whose dialect sends
    /// no thinking switch, so a pick would change nothing). Before the agent started the pill shows, as before.
    /// </summary>
    public bool OffersReasoning => _profile is null || _agent.ReasoningChoices.Levels.Count > 0;

    /// <summary>The thinking menu is open (presentation state, so the skin needs no code).</summary>
    public bool IsReasoningMenuOpen
    {
        get => _isReasoningMenuOpen;
        set => SetProperty(ref _isReasoningMenuOpen, value);
    }

    /// <summary>
    /// The level new messages think at: the person's pick, kept for them and this agent on this device, else Auto -- each
    /// lowered to the server's maximum. Changing it applies from the next message; a running turn is not changed.
    /// </summary>
    public ReasoningOption? SelectedReasoning
    {
        get => _selectedReasoning;
        set
        {
            if (value is null || !SetProperty(ref _selectedReasoning, value))
            {
                return;
            }
            MarkReasoning();
            _agent.SetReasoning(value.Level);
            if (_session is not null)
            {
                _session.Reasoning = value.Level;
            }
            OnPropertyChanged(nameof(ReasoningPillText));
            OnPropertyChanged(nameof(ReasoningAutomationName));
            OnPropertyChanged(nameof(ReasoningToolTip));
            OnPropertyChanged(nameof(ReasoningHint));
        }
    }

    /// <summary>The bare level beside the pill's icon: "Low". The full wording is <see cref="ReasoningAutomationName"/> and <see cref="ReasoningToolTip"/>.</summary>
    public string ReasoningPillText => _selectedReasoning?.Label ?? "";

    /// <summary>The pill's name for screen readers, in full: "Thinking: Off".</summary>
    public string ReasoningAutomationName => _selectedReasoning is { } option ? Strings.ReasoningPill(option.Label) : Strings.ReasoningMenu;

    /// <summary>The pill's tooltip: what it is, its state in full, and what the state means.</summary>
    public string ReasoningToolTip => _selectedReasoning is { } option
        ? Strings.ReasoningMenu + Environment.NewLine + Strings.ReasoningPill(option.Label) + ". " + option.Description
        : Strings.ReasoningMenu;

    /// <summary>What the pick means, in one line.</summary>
    public string ReasoningHint => _selectedReasoning?.Description ?? "";

    public IRelayCommand<ReasoningOption> SelectReasoningCommand { get; }

    /// <summary>Builds the levels from the profile and selects the one new messages think at.</summary>
    private void RefreshReasoning()
    {
        var choices = _agent.ReasoningChoices;
        ReasoningOptions.Clear();
        foreach (var level in choices.Levels)
        {
            ReasoningOptions.Add(new ReasoningOption(level, Strings, choices.ThinksWhenOff));
        }
        OnPropertyChanged(nameof(OffersReasoning));
        FollowReasoning();
    }

    /// <summary>Selects the level new messages think at (for a new or opened chat: the person's pick), without changing the pick.</summary>
    private void FollowReasoning()
    {
        var level = _session?.Reasoning ?? _agent.Reasoning;
        // A level the agent starts at but does not list (the app set it) still shows as it is.
        var option = ReasoningOptions.FirstOrDefault(o => o.Level == level)
            ?? new ReasoningOption(level, Strings, _agent.ReasoningChoices.ThinksWhenOff);
        SetProperty(ref _selectedReasoning, option, nameof(SelectedReasoning));
        MarkReasoning();
        OnPropertyChanged(nameof(ReasoningPillText));
        OnPropertyChanged(nameof(ReasoningAutomationName));
        OnPropertyChanged(nameof(ReasoningToolTip));
        OnPropertyChanged(nameof(ReasoningHint));
    }

    private void MarkReasoning()
    {
        foreach (var option in ReasoningOptions)
        {
            option.IsSelected = ReferenceEquals(option, _selectedReasoning);
        }
    }
    /// <summary>The grant cards, the marker while a stretch of work runs, and Settings → Approvals.</summary>
    public GrantsViewModel Grants { get; }

    internal IClipboard Clipboard => _options.Clipboard;

    /// <summary>
    /// Copies an answer, or part of one, to the clipboard through the agent's marking (<see cref="FadenstackAgent.MarkCopyAsync"/>):
    /// the HTML gets its mark where the agent has the provenance module, the text stays as it is. A clipboard that takes HTML gets
    /// both; any other gets the text. Code is exempt (recorded, not marked). When the copy cannot get the AI mark it needs, or the
    /// marking fails on its own, nothing is copied (0.3.5: a failed marking copied the content as it was; ASVS 5.0 V16.5.3). A copy
    /// that went without the mark, because the organisation's server adds none or the own AI's device could not sign it, says so.
    /// An agent without the provenance module copies as it is.
    /// </summary>
    internal async Task<CopyOutcome> CopyAsync(string text, string? html, bool isCode = false, string? turn = null)
    {
        MarkedCopy marked;
        try
        {
            marked = await _agent.MarkCopyAsync(new AnswerCopy(text, html, _session?.Id, turn) { IsCode = isCode }).ConfigureAwait(true);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return CopyOutcome.Refused;
        }
        if (marked.Refused)
        {
            return CopyOutcome.Refused;
        }
        if (marked.Html is { } richer && Clipboard is IHtmlClipboard rich)
        {
            rich.SetContent(marked.Text, richer);
        }
        else
        {
            Clipboard.SetText(marked.Text);
        }
        return marked.MarkingOff ? CopyOutcome.Unmarked : marked.Unsigned ? CopyOutcome.Unsigned : CopyOutcome.Copied;
    }

    // -- commands ------------------------------------------------------------------------------------

    public IAsyncRelayCommand InitializeCommand { get; }

    public IAsyncRelayCommand SendCommand { get; }

    /// <summary>Enter in the composer: sends the message when the chat is idle, and while a turn runs sends it after the current step.</summary>
    public IAsyncRelayCommand SubmitCommand { get; }

    /// <summary>While a turn runs: the message goes after the turn's current step, which ends the turn there (<see cref="ChatSession.RequestYield"/>).</summary>
    public IRelayCommand SteerCommand { get; }

    /// <summary>While a turn runs: the message goes when the turn has ended by itself.</summary>
    public IRelayCommand QueueCommand { get; }

    /// <summary>While a turn runs: stops it and sends the message at once.</summary>
    public IRelayCommand StopAndSendCommand { get; }

    /// <summary>Takes a waiting message out of <see cref="Pending"/>: it is not sent.</summary>
    public IRelayCommand<PendingMessageViewModel> RemovePendingCommand { get; }

    public IAsyncRelayCommand<string> SendSuggestionCommand { get; }

    public IRelayCommand StopCommand { get; }

    public IRelayCommand NewChatCommand { get; }

    public IAsyncRelayCommand<SessionItemViewModel> OpenSessionCommand { get; }

    public IAsyncRelayCommand<SessionItemViewModel> DeleteSessionCommand { get; }

    public IAsyncRelayCommand LoadEarlierCommand { get; }

    public IAsyncRelayCommand ToggleHistoryCommand { get; }

    public IRelayCommand<AttachmentViewModel> RemoveAttachmentCommand { get; }

    /// <summary>
    /// "Keep attached" on an implicit chip (<see cref="PinAttachmentAsync"/>). It can run for an implicit chip that can be kept, is not
    /// being kept and is not kept yet (<see cref="AttachmentViewModel.IsPinned"/>).
    /// </summary>
    public IAsyncRelayCommand<AttachmentViewModel> PinAttachmentCommand { get; }

    /// <summary>Takes a picked skill off the next message (its chip's remove button).</summary>
    public IRelayCommand<SkillOption> RemoveSkillCommand { get; }

    public IRelayCommand<ToolModeOption> SelectToolModeCommand { get; }

    /// <summary>
    /// "Reset approvals": forgets what the user allowed always for this agent on this device, and what they allowed
    /// for the current chat. The next such call asks again.
    /// </summary>
    public IAsyncRelayCommand ResetApprovalsCommand { get; }

    /// <summary>The skin moves the focus to the composer (after "Edit").</summary>
    public event EventHandler? ComposerFocusRequested;

    // -- behaviour -----------------------------------------------------------------------------------

    /// <summary>Starts the agent (profile, tools) and reads the session list. Call on the UI thread.</summary>
    public async Task InitializeAsync()
    {
        _startFailed = false;
        Error = null;
        SignInRequired = false;
        try
        {
            await _agent.StartAsync();
            // the SDK set the flag during its start, after it adopted the person's stores: this is the first moment it can be read
            SetEarlierDataSetAside(!_earlierDataSetAsideSeen && _agent.EarlierDataSetAside);
            SetEarlierDataOtherAddress(!_earlierDataOtherAddressSeen && _agent.EarlierDataOtherAddress);
            await RefreshGrantsAsync();
            var profile = _agent.Profile;
            _profile = profile;
            OnPropertyChanged(nameof(CanPickSkills));
            OnPropertyChanged(nameof(CanAttachPictures));
            AdoptUserLanguage(profile.User?.Language);
            Title = profile.Name;
            RefreshAbout();
            _profileUi = profile.Ui;
            OnPropertyChanged(nameof(Greeting));
            RefreshSuggestions();
            var ceiling = _agent.Ceiling;
            foreach (var option in ToolModes.Where(o => o.Mode != ToolMode.Bypass))
            {
                option.IsAvailable = Fadenstack.Tools.ToolModes.Narrowest(option.Mode, ceiling) == option.Mode;
            }
            RefreshBypassOption();
            SetProperty(ref _selectedMode, DefaultMode(), nameof(SelectedToolMode));
            OnPropertyChanged(nameof(ToolModeHint));
            RefreshReasoning();
            await RefreshSessionsAsync();
            IsReady = true;
        }
        catch (FadenstackSignInRequiredException e)
        {
            _startFailed = !_isReady;
            SignInRequired = true;
            Error = ErrorText(e);
        }
        catch (Exception e)
        {
            _startFailed = !_isReady;
            Error = ErrorText(e);
        }
    }

    /// <summary>
    /// Sends a message, after the host's <see cref="AgentChatOptions.BeforeSend"/>; completes when its turn has ended
    /// and been shown. A new message clears the last <see cref="Error"/>. Nothing is sent while a chat opens: the message
    /// stays in the composer until the chat it goes to is shown.
    /// </summary>
    public Task SendAsync(string text) => SendAsync(text, null);

    // A waiting message (taken) brings its own attachments, context and skills; the composer's stay for the next message.
    private async Task SendAsync(string text, PendingMessageViewModel? taken)
    {
        text = text?.Trim() ?? "";
        if (text.Length == 0 || !_isReady || _isBusy || _opening is not null)
        {
            return;
        }
        var outgoing = new OutgoingMessage(text);
        var stop = new CancellationTokenSource();
        _stop = stop;
        _stoppedByPerson = false; // a stop belongs to the send it ended
        _sendAfterStop = false;
        _beforeSendFailed = false;
        // Until the composer's text is taken (after BeforeSend), a second Enter must not keep the same text as a waiting message.
        _composerHeld = taken is null && text == _input.Trim();
        _held = true;
        IsBusy = true;
        var before = taken is null ? null : Attachments.ToList();
        var fromHost = taken is null ? null : new HashSet<AttachmentViewModel>();
        Error = null;
        TurnViewModel? turn = null;
        IDisposable? lease = null;
        try
        {
            if (_options.BeforeSend is { } beforeSend)
            {
                try
                {
                    _fromBeforeSend.Value = fromHost;
                    await beforeSend(outgoing, stop.Token);
                    stop.Token.ThrowIfCancellationRequested();
                }
                catch (Exception e)
                {
                    if (!stop.IsCancellationRequested)
                    {
                        Error = HostErrorText(e);
                    }
                    _beforeSendFailed = !stop.IsCancellationRequested; // a host error: nothing else that waits goes either
                    if (taken is not null)
                    {
                        Restore(new[] { taken });
                    }
                    return;
                }
                finally
                {
                    _fromBeforeSend.Value = null;
                }
            }
            List<AttachmentViewModel> attached;
            List<SkillOption> skills;
            if (taken is null)
            {
                if (text == _input.Trim())
                {
                    Input = "";
                }
                SkillPicker.Close();
                var kept = KeptIds(Attachments);
                attached = Attachments.Where(a => a.Sends && !IsKeptAlready(a, kept)).ToList(); // a kept item goes once, as its explicit chip
                foreach (var a in attached.Where(a => !a.IsImplicit))
                {
                    Attachments.Remove(a);
                }
                skills = PickedSkills.ToList(); // for this message only
                PickedSkills.Clear();
            }
            else
            {
                // What the host's BeforeSend attached goes with this message, as documented; the rest of the composer stays, also what
                // the person attached while it ran.
                var added = Attachments.Where(a => !a.IsImplicit && fromHost!.Contains(a) && !before!.Contains(a)).ToList();
                foreach (var a in added)
                {
                    Attachments.Remove(a);
                }
                attached = taken.Attachments.Concat(added).Concat(taken.Context).ToList();
                skills = taken.Skills.ToList();
            }
            _composerHeld = false;
            RefreshSteering();
            var started = new TurnViewModel(this, text, _options.Clock(), _options.PreviewLength)
            {
                Attachments = skills.Select(s => new AttachmentChip(s.Name, null) { IsSkill = true })
                    .Concat(attached.Select(a => new AttachmentChip(a.Title, a.Subtitle) { Image = a.Image }))
                    .ToList(),
            };
            turn = started;
            Turns.Add(started);
            OnPropertyChanged(nameof(IsEmpty));
            _current = started;
            if (_options.TurnGate is { } gate)
            {
                IsWaitingForSlot = true;
                started.SetWaitingForSlot(true);
                try
                {
                    lease = await gate(stop.Token);
                    stop.Token.ThrowIfCancellationRequested();
                }
                catch (Exception e) when (e is OperationCanceledException || stop.IsCancellationRequested)
                {
                    started.Stop(_options.Clock()); // after a stop, a gate's own error is the stop too (TS: the same)
                    return;
                }
                catch (Exception e)
                {
                    started.Fail(HostErrorText(e), _options.Clock());
                    return;
                }
                finally
                {
                    IsWaitingForSlot = false;
                    started.SetWaitingForSlot(false);
                }
            }
            _held = false;
            await Task.Run(() => RunTurnAsync(started, text, attached, skills, _selectedMode.Mode, stop.Token));
            await _batcher.WhenFlushedAsync();
        }
        finally
        {
            lease?.Dispose();
            _current = null;
            _held = false;
            _stop = null;
            stop.Dispose();
            _composerHeld = false;
            IsBusy = false;
            if (turn is not null)
            {
                TouchCurrentSession(text);
            }
            RefreshBypassOption(); // the turn read the profile again: Bypass may be offered now, or no longer
            var heldBack = TakeHeldBack();
            RunAfterSend(outgoing);
            AfterTurn(heldBack);
        }
    }

    /// <summary>
    /// Starts a host tool the person chose (a button, a view of a module) in this chat: shown as a turn with its label, checked
    /// by the server and approved through the same cards as a model's call, run without a model request
    /// (<see cref="ChatSession.InvokeToolAsync"/>). The host's <see cref="AgentChatOptions.BeforeCommand"/> runs first. The
    /// composer's draft and attachments are left alone, and the chat is busy until it ends (Stop cancels it). The arguments are
    /// copied before anything is awaited. Null when nothing was started: the chat is not ready, is busy or is opening a chat, or
    /// <see cref="AgentChatOptions.BeforeCommand"/> threw (<see cref="Error"/> says why); a bad <see cref="ChatCommandOptions.Label"/>
    /// throws an <see cref="ArgumentException"/>.
    /// </summary>
    public async Task<HostCommandResult?> InvokeToolAsync(string name, IReadOnlyDictionary<string, object?>? arguments, ChatCommandOptions? options = null)
    {
        if (!_isReady || _isBusy || _opening is not null)
        {
            return null;
        }
        options ??= new ChatCommandOptions();
        var label = HostCommandOptions.CheckLabel(options.Label);
        var command = new OutgoingCommand(name, options.Origin, label);
        var stop = new CancellationTokenSource();
        _stop = stop;
        _held = true;
        IsBusy = true;
        Error = null;
        TurnViewModel? turn = null;
        HostCommandResult? result = null;
        try
        {
            var snapshot = JsonSerializer.SerializeToElement(arguments ?? new Dictionary<string, object?>(), Fadenstack.Http.FadenstackJson.Options)
                .EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
            if (_options.BeforeCommand is { } beforeCommand)
            {
                try
                {
                    await beforeCommand(command, stop.Token);
                    stop.Token.ThrowIfCancellationRequested();
                }
                catch (Exception e)
                {
                    if (!stop.IsCancellationRequested)
                    {
                        Error = HostErrorText(e);
                    }
                    return null;
                }
            }
            var started = new TurnViewModel(this, label ?? name, _options.Clock(), _options.PreviewLength, isCommand: true);
            turn = started;
            Turns.Add(started);
            OnPropertyChanged(nameof(IsEmpty));
            _current = started;
            _held = false;
            await Task.Run(async () => result = await RunCommandAsync(started, name, snapshot, command, _selectedMode.Mode, stop.Token));
            await _batcher.WhenFlushedAsync();
        }
        finally
        {
            _current = null;
            _held = false;
            _stop = null;
            stop.Dispose();
            IsBusy = false;
            if (turn is not null)
            {
                TouchCurrentSession(label ?? name);
            }
            RefreshBypassOption();
            var heldBack = TakeHeldBack();
            RunAfterCommand(command);
            AfterTurn(heldBack); // a message sent while the command ran goes now
        }
        return result;
    }

    private void RunAfterCommand(OutgoingCommand command)
    {
        if (_options.AfterCommand is not { } afterCommand)
        {
            return;
        }
        try
        {
            afterCommand(command);
        }
        catch (Exception e)
        {
            Error = HostErrorText(e);
        }
    }

    private void RunAfterSend(OutgoingMessage message)
    {
        if (_options.AfterSend is not { } afterSend)
        {
            return;
        }
        try
        {
            afterSend(message);
        }
        catch (Exception e)
        {
            Error = HostErrorText(e);
        }
    }

    /// <summary>
    /// Picks the panel's language (<see cref="Automatic"/> for the host's) and remembers it on this computer and for the
    /// user, so all their clients and the console follow it. Everything on screen, the conversation too, is drawn again
    /// in it at once. Nothing changes when the language is fixed. Call on the UI thread.
    /// </summary>
    public void SetLanguage(string id) => _ = SetLanguageAsync(id);

    /// <summary>
    /// <see cref="SetLanguage"/>, settling once the server kept the pick (or could not: the pick still holds on this
    /// computer). Call on the UI thread.
    /// </summary>
    public async Task SetLanguageAsync(string id)
    {
        IsSettingsOpen = false;
        if (!CanChangeLanguage || (id != Automatic && Offered(id) is null))
        {
            return;
        }
        _languagePicked = true;
        _language = id == Automatic ? Automatic : Offered(id)!;
        ApplyLanguage();
        try
        {
            _preferences.Set(LanguagePreference, _language == Automatic ? null : _language);
        }
        catch (Exception)
        {
            // not remembered: still this chat's language
        }
        try
        {
            await _agent.SetUserLanguageAsync(_language == Automatic ? null : _language);
        }
        catch (Exception)
        {
            // not kept for the user (an older server, no network): this computer still remembers it
        }
    }

    /// <summary>Starts a new chat; the session is created with its first message.</summary>
    public void NewChat()
    {
        if (_isBusy)
        {
            return;
        }
        SetOpening(null); // picked last: a chat still opening is dropped
        LeaveBypass();
        CancelPins(); // a chip being kept would land in the new chat
        _chat++;
        _session = null;
        _history = new List<List<TranscriptEntry>>();
        _loadedFrom = 0;
        Turns.Clear();
        foreach (var a in Attachments.Where(a => !a.IsImplicit).ToList())
        {
            Attachments.Remove(a);
        }
        PickedSkills.Clear();
        RefreshBypassOption();
        SetProperty(ref _selectedMode, DefaultMode(), nameof(SelectedToolMode));
        RefreshBypassOption(); // a Bypass of the chat left is not this one's: its entry goes unless offered
        OnPropertyChanged(nameof(ToolModeHint));
        FollowReasoning();
        Grants.Tick();
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasEarlierTurns));
        OnPropertyChanged(nameof(CurrentSessionId));
        LoadEarlierCommand.NotifyCanExecuteChanged();
        MarkCurrent();
    }

    /// <summary>
    /// Opens a session from this device: its latest turns first. Reading and building happen off the UI thread. The chat
    /// picked last wins: an open still running when the person picks another chat or "new chat" is dropped, and nothing is
    /// sent until the open ends.
    /// </summary>
    public async Task OpenSessionAsync(string sessionId)
    {
        if (_isBusy)
        {
            return;
        }
        var run = new Opening(sessionId);
        SetOpening(run);
        Error = null;
        try
        {
            var initial = _options.InitialTurns;
            var (session, history, from, turns) = await Task.Run(async () =>
            {
                var opened = await _agent.OpenSessionAsync(sessionId).ConfigureAwait(false);
                var grouped = TranscriptTurns.Group(opened.Transcript);
                var start = Math.Max(0, grouped.Count - initial);
                var built = grouped.Skip(start).Select(t => TranscriptTurns.Build(this, t, _options.PreviewLength)).ToList();
                return (opened, grouped, start, built);
            });
            if (!ReferenceEquals(_opening, run) || _isBusy)
            {
                return; // checked again after the wait: a later pick won
            }
            LeaveBypass();
            // Parallel chats never break (owner, 2026-11-09): a chat opened again whose Bypass still lives is in Bypass
            // again, with its marker; leaving a chat did not end it.
            _chat++;
            _session = session;
            _history = history;
            _loadedFrom = from;
            Turns.Clear();
            foreach (var turn in turns)
            {
                Turns.Add(turn);
            }
            RefreshBypassOption();
            ToolModeOption mode;
            if (session.ToolMode == ToolMode.Bypass && session.Bypass is not null)
            {
                if (!ToolModes.Contains(_bypassOption))
                {
                    ToolModes.Add(_bypassOption); // it runs: the picker shows it, whatever the server offers now
                }
                mode = _bypassOption;
            }
            else
            {
                mode = ToolModes.FirstOrDefault(o => o.Mode == session.ToolMode && o.Mode != ToolMode.Bypass && o.IsAvailable) ?? DefaultMode();
            }
            SetProperty(ref _selectedMode, mode, nameof(SelectedToolMode));
            RefreshBypassOption();
            OnPropertyChanged(nameof(ToolModeHint));
            FollowReasoning();
            Grants.Tick();
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(HasEarlierTurns));
            OnPropertyChanged(nameof(CurrentSessionId));
            LoadEarlierCommand.NotifyCanExecuteChanged();
            MarkCurrent();
            IsHistoryOpen = false;
        }
        catch (Exception e)
        {
            if (ReferenceEquals(_opening, run))
            {
                Error = ErrorText(e);
            }
        }
        finally
        {
            if (ReferenceEquals(_opening, run))
            {
                SetOpening(null);
            }
        }
    }

    public async Task RefreshSessionsAsync()
    {
        var now = _options.Clock();
        var sessions = await Task.Run(() => _agent.ListSessionsAsync()); // reads files: not on the UI thread
        Sessions.Clear();
        foreach (var s in sessions)
        {
            Sessions.Add(new SessionItemViewModel(s.Id, s.Title, s.LastActivity, now, Strings));
        }
        ShowBypassTimes();
        MarkCurrent();
    }

    internal void Edit(string text)
    {
        Input = text;
        RequestComposerFocus();
    }

    /// <summary>
    /// A picture for the next message, as a chip: pasted, dropped, or taken by the host (a screenshot). Only for a model
    /// that sees pictures (<see cref="CanAttachPictures"/>): otherwise nothing is added, <see cref="Error"/> says why, and
    /// it returns false.
    /// </summary>
    /// <param name="dataUrl">The picture as a <c>data:image/...</c> URL, already as small as it should go (the WPF skin's
    /// <c>Pictures.ToDataUrl</c> makes one).</param>
    /// <param name="title">Its name on the chip; "Pasted picture" by default.</param>
    /// <param name="kind">Where it comes from, for the model (<c>screenshot</c>, <c>file</c>); <c>picture</c> by default.</param>
    public bool AttachPicture(string dataUrl, string? title = null, string? kind = null)
    {
        if (dataUrl is null || !dataUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("A picture is a data:image/... URL.", nameof(dataUrl));
        }
        if (!CanAttachPictures)
        {
            Error = Strings.PicturesNotSeen;
            PictureSupportCheck = RereadForPicturesAsync();
            return false;
        }
        // The data's first bytes decide whether it is a picture the gateway takes, and which type it is: not what the URL claims. Nothing is
        // attached, and nothing sent, for a picture that would be refused (OWASP ASVS 5.0 V5, file handling). TypeScript: `checkPicture`.
        var checkedPicture = PictureData.Check(dataUrl);
        if (!checkedPicture.Ok)
        {
            Error = PictureSentence(checkedPicture.Problem);
            return false;
        }
        var name = string.IsNullOrWhiteSpace(title) ? Strings.PastedPicture : title!.Trim();
        var attachment = new MessageAttachment
        {
            Title = name,
            Content = checkedPicture.DataUrl,
            Kind = string.IsNullOrEmpty(kind) ? "picture" : kind,
            MediaType = checkedPicture.MediaType,
        };
        Attachments.Add(new AttachmentViewModel(name, Strings.Picture, _ => Task.FromResult<MessageAttachment?>(attachment)) { Image = checkedPicture.DataUrl });
        RequestComposerFocus();
        return true;
    }

    /// <summary>
    /// "Keep attached": turns an implicit chip (the current selection) into an explicit chip that holds what it holds now, so the host can
    /// move the selection on and the person collects several items. The content is read now, through the chip's own resolver, off the UI
    /// thread (the same way a send reads it), not at the next send: a copy of the resolver would send the next selection twice. Call it on
    /// the UI thread; it ends there. The new chip has the implicit one's title, subtitle, picture and <see cref="AttachmentViewModel.Id"/>,
    /// and stands after the explicit chips and before the first implicit chip. A new chat and <see cref="Dispose"/> cancel the read.
    /// </summary>
    /// <returns>
    /// The new chip; the chip kept before, when an explicit chip has the same non-empty Id (nothing is added); null when nothing was kept: the
    /// chip is not implicit, not pinnable, or is being kept, or the read returned nothing or failed (the chip stays as it was).
    /// </returns>
    public async Task<AttachmentViewModel?> PinAttachmentAsync(AttachmentViewModel attachment)
    {
        if (attachment is null || !attachment.IsImplicit || !attachment.IsPinnable || attachment.IsPinning)
        {
            return null;
        }
        var id = attachment.Id;
        if (KeptChip(id) is { } kept)
        {
            return kept;
        }
        var stop = Volatile.Read(ref _pins).Token;
        if (stop.IsCancellationRequested)
        {
            return null;
        }
        // What the chip says, taken with its content: the host moves the selection on at once, and the chip then says the next one.
        var title = attachment.Title;
        var subtitle = attachment.Subtitle;
        var image = attachment.Image;
        attachment.IsPinning = true;
        CommandNotify.One(PinAttachmentCommand);
        try
        {
            MessageAttachment? content;
            try
            {
                content = await Task.Run(() => attachment.ResolveAsync(stop), stop).ConfigureAwait(false);
            }
            catch (Exception)
            {
                content = null; // a failed read keeps nothing; what it says is never logged (it can hold the person's data)
            }
            await _dispatcher.ToUi();
            if (content is null || stop.IsCancellationRequested)
            {
                return null;
            }
            if (KeptChip(id) is { } already)
            {
                return already; // the same item was kept while this one was read
            }
            var snapshot = content;
            var chip = new AttachmentViewModel(title, subtitle, _ => Task.FromResult<MessageAttachment?>(snapshot)) { Image = image, Id = id };
            var at = 0;
            while (at < Attachments.Count && !Attachments[at].IsImplicit)
            {
                at++;
            }
            Attachments.Insert(at, chip); // explicit chips in the order kept, then the live (implicit) ones
            return chip;
        }
        finally
        {
            attachment.IsPinning = false;
            CommandNotify.One(PinAttachmentCommand);
        }
    }

    /// <summary>The explicit chip in the composer that has this non-empty Id: an item kept.</summary>
    private AttachmentViewModel? KeptChip(string? id) =>
        string.IsNullOrEmpty(id) ? null : Attachments.FirstOrDefault(a => !a.IsImplicit && a.Id == id);

    /// <summary>The Ids of the explicit chips in <paramref name="chips"/>: what is kept.</summary>
    private static HashSet<string> KeptIds(IEnumerable<AttachmentViewModel> chips) =>
        new(chips.Where(a => !a.IsImplicit && !string.IsNullOrEmpty(a.Id)).Select(a => a.Id!), StringComparer.Ordinal);

    /// <summary>An implicit chip whose item is kept as an explicit chip already goes with that one, not twice.</summary>
    private static bool IsKeptAlready(AttachmentViewModel chip, HashSet<string> kept) =>
        chip.IsImplicit && !string.IsNullOrEmpty(chip.Id) && kept.Contains(chip.Id!);

    /// <summary>After the chips changed (kept, removed, cleared after a send, put back): each chip learns whether its item is kept.</summary>
    private void RefreshPinned()
    {
        // Follow each chip's Id too: a host that points a chip at another item changes it (AttachmentViewModel.Update).
        foreach (var gone in _watched.Where(w => !Attachments.Contains(w)).ToList())
        {
            gone.PropertyChanged -= OnAttachmentChanged;
            _watched.Remove(gone);
        }
        foreach (var added in Attachments.Where(a => !_watched.Contains(a)).ToList())
        {
            added.PropertyChanged += OnAttachmentChanged;
            _watched.Add(added);
        }
        var kept = KeptIds(Attachments);
        foreach (var a in Attachments)
        {
            a.IsPinned = !string.IsNullOrEmpty(a.Id) && kept.Contains(a.Id!);
        }
        CommandNotify.One(PinAttachmentCommand);
    }

    /// <summary>A chip's Id changed (the host pointed it at another item): on the UI thread, whoever changed it, every chip learns whether its item is kept.</summary>
    private void OnAttachmentChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AttachmentViewModel.Id))
        {
            return;
        }
        if (_dispatcher.CheckAccess())
        {
            RefreshPinned();
        }
        else
        {
            _dispatcher.Post(RefreshPinned);
        }
    }

    private static bool CanPin(AttachmentViewModel? chip) => chip is { IsImplicit: true, IsPinnable: true, IsPinning: false, IsPinned: false };

    /// <summary>Cancels the keeps in progress; the next ones read with a new token.</summary>
    private void CancelPins() => CancelAfterStop(Interlocked.Exchange(ref _pins, new CancellationTokenSource()));

    /// <summary>The sentence for a refused picture, in the panel's language.</summary>
    private string PictureSentence(PictureProblem problem) => problem == PictureProblem.Missing ? Strings.PictureMissing : Strings.PictureTypeNotAllowed;

    /// <summary>
    /// What a failed turn says, in the panel's language (<see cref="UiStrings.FailureText(Exception?)"/>, sdk 0.3.1-rc.4): never an endpoint's raw words
    /// or an exception's message, which can echo what was sent; a Fadenstack server's refusal keeps the server's own words.
    /// </summary>
    private string ErrorText(Exception e) => Strings.FailureText(e);

    /// <summary>
    /// What a host's own hook says when it throws (before a send or a command, the turn's gate, a context provider): its message, as
    /// the host wrote it for the person, as before. An SDK error that comes up through the hook gets <see cref="UiStrings.FailureText(Exception?)"/>.
    /// </summary>
    private string HostErrorText(Exception e) =>
        e is FadenstackException || e.InnerException is FadenstackException || string.IsNullOrWhiteSpace(e.Message) ? Strings.FailureText(e) : e.Message;

    private static readonly System.Text.RegularExpressions.Regex CodePattern =
        new(@"^[A-Za-z0-9_.:-]{1,64}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The organisation's rule refused what was sent, not a fault (sdk 0.3.1; the App Session's picture rows, 21 Nov): a 403
    /// <c>pii_pictures_refused</c> today. The turn then says "Not sent" without "Report a problem" and "Try again" (<see cref="TurnViewModel.IsRefused"/>).
    /// </summary>
    internal static bool RefusedByRule(Exception e) => FadenstackApiException.PictureRefusalOf(e) == PictureRefusal.NotChecked;

    /// <summary>Ends a turn with its error: refused by the organisation's rule (<see cref="RefusedByRule"/>), or failed.</summary>
    private void Failed(TurnViewModel turn, Exception e)
    {
        if (RefusedByRule(e))
        {
            turn.Refuse(ErrorText(e), _options.Clock(), ErrorCodeOf(e));
        }
        else
        {
            turn.Fail(Strings.FailureText(e, turn: true), _options.Clock(), ErrorCodeOf(e));
        }
    }

    /// <summary>
    /// The code "Report a problem" gives for a failed turn: the first SDK error of the chain (as the TypeScript SDK reads it): a server error's
    /// <c>code</c>, else <c>http_&lt;status&gt;</c>; any other SDK exception, the name of its type. Only plain tokens (<c>A-Za-z0-9_.:-</c>, at
    /// most 64 characters) are taken, so what a server or a type says is never written into a mail unchecked. Never the error's message, which
    /// can carry a name, a path or what the person wrote. Null for anything else.
    /// </summary>
    internal static string? ErrorCodeOf(Exception? error)
    {
        for (var depth = 0; error is not null && depth < 8; error = error.InnerException, depth++)
        {
            if (error is FadenstackApiException api)
            {
                return Token(api.Code) ?? "http_" + (int)api.Status;
            }
            if (error is FadenstackException && Token(error.GetType().Name) is { } name)
            {
                return name;
            }
        }
        return null;
    }

    private static string? Token(string? value) => value is not null && CodePattern.IsMatch(value) ? value : null;

    /// <summary>Says that a file the user added could not be read as a picture (<see cref="Error"/>).</summary>
    public void PictureNotRead(string name) => Error = Strings.PictureNotRead(name);

    /// <summary>Takes a picked skill off the next message.</summary>
    public void RemoveSkill(string slug)
    {
        foreach (var skill in PickedSkills.Where(s => s.Slug == slug).ToList())
        {
            PickedSkills.Remove(skill);
        }
    }

    /// <summary>Asks the skin to put the focus in the composer (e.g. after a host attached the selection).</summary>
    public void RequestComposerFocus() => ComposerFocusRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>The picker's choice: the <c>$...</c> the user typed goes, the skill goes with the next message.</summary>
    private void PickSkill(SkillOption skill)
    {
        if (SkillToken.Find(_input) is { } token)
        {
            // One space before the token stays, so what the user types next does not stick to their text.
            var before = _input.Substring(0, token.Start);
            var kept = before.TrimEnd();
            Input = kept.Length < before.Length ? kept + before[kept.Length] : kept;
        }
        if (!PickedSkills.Any(s => s.Slug == skill.Slug))
        {
            PickedSkills.Add(skill);
        }
        RequestComposerFocus();
    }

    public void Dispose()
    {
        _approvals.Requested -= OnApprovalRequested;
        _agent.TurnedOffChanged -= OnAgentTurnedOffChanged;
        _agent.StoppedHere -= OnAgentStoppedHere;
        _bypassAsk?.Cancel();
        CancelAfterStop(Volatile.Read(ref _pins));
        foreach (var chip in _watched)
        {
            chip.PropertyChanged -= OnAttachmentChanged; // a host that keeps its chip must not keep this chat alive
        }
        _watched.Clear();
        Grants.BypassEnded -= OnBypassEnded;
        Grants.Dispose();
        ContentLogging.Dispose();
        _stop?.Cancel();
    }

    private void Stop()
    {
        _stoppedByPerson = true; // what waits goes back into the composer, unless Stop and send asked for it
        if (!_sendAfterStop)
        {
            ReturnPending(); // at once: what the person sees in the composer is all that is left
        }
        _stop?.Cancel();
    }

    private bool _stoppedByPerson;
    private bool _sendAfterStop;
    private bool _beforeSendFailed;
    private bool _composerHeld;
    private int _chat; // counts the chats shown here: a new or opened chat is another one

    // Steering (sdk 0.3.7): the composer's message waits in Pending; a steer also asks the running turn to end after its step.
    private bool AddPending(PendingKind kind, bool first = false)
    {
        var text = _input?.Trim() ?? "";
        if (text.Length == 0 || !CanSteer)
        {
            return false;
        }
        // It takes what the composer holds now: the attachments and skills, and the context read now (not when it goes out).
        var chips = Attachments.Where(a => !a.IsImplicit).ToList();
        foreach (var a in chips)
        {
            Attachments.Remove(a);
        }
        var kept = KeptIds(chips);
        var context = Attachments.Where(a => a.IsImplicit && a.IsIncluded && !IsKeptAlready(a, kept)).Select(ReadNow).ToList();
        var skills = PickedSkills.ToList();
        PickedSkills.Clear();
        // Steers go ahead of queued messages, in the order they came.
        var at = first ? 0 : kind == PendingKind.Steer ? Pending.Count(p => p.Kind == PendingKind.Steer) : Pending.Count;
        Pending.Insert(at, new PendingMessageViewModel(text, kind, () => Strings)
        {
            Attachments = chips, Context = context, Skills = skills, Chat = _chat,
        });
        OnPropertyChanged(nameof(HasPending));
        Input = "";
        if (kind == PendingKind.Steer)
        {
            _session?.RequestYield(); // false while the turn waits for its slot or the host: the message goes when it ends
        }
        return true;
    }

    private void StopAndSend()
    {
        if (AddPending(PendingKind.Steer, first: true))
        {
            _sendAfterStop = true;
            Stop();
        }
    }

    // An implicit chip read now, for a waiting message: its content is what the person saw when they sent it.
    private static AttachmentViewModel ReadNow(AttachmentViewModel chip)
    {
        Task<MessageAttachment?> read;
        try
        {
            read = chip.ResolveAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            read = Task.FromException<MessageAttachment?>(e);
        }
        _ = read.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return new AttachmentViewModel(chip.Title, chip.Subtitle, _ => read) { Image = chip.Image };
    }

    // Whether the send that just ended keeps the waiting messages from going (a plain Stop, or a host error): read, and cleared, before
    // the host's AfterSend or AfterCommand runs, as a send of the host's own clears these.
    private bool TakeHeldBack()
    {
        var heldBack = (_stoppedByPerson && !_sendAfterStop) || _beforeSendFailed;
        _stoppedByPerson = false;
        _sendAfterStop = false;
        _beforeSendFailed = false;
        return heldBack;
    }

    // After a send ended, on the thread SendAsync ended on: the waiting messages go now, the steers first and as one message (joined
    // by a blank line, as VS Code joins them), then one queued message per turn. After a plain Stop, or when the chat cannot send,
    // they go back into the composer.
    private void AfterTurn(bool heldBack)
    {
        if (Pending.Count == 0)
        {
            return;
        }
        heldBack |= _stoppedByPerson && !_sendAfterStop; // a stop from the host's AfterSend or AfterCommand
        if (heldBack || !_isReady || IsAgentOff || _opening is not null || Pending.Any(p => p.Chat != _chat))
        {
            ReturnPending(); // never into another chat (a host's AfterSend may open one)
            return;
        }
        if (_isBusy)
        {
            return; // the host sent at once: what waits stays, and goes when its turn has ended
        }
        var steers = Pending.TakeWhile(p => p.Kind == PendingKind.Steer).ToList();
        var taken = steers.Count > 0 ? steers : new List<PendingMessageViewModel> { Pending[0] };
        foreach (var p in taken)
        {
            Pending.Remove(p);
        }
        OnPropertyChanged(nameof(HasPending));
        var message = new PendingMessageViewModel(string.Join("\n\n", taken.Select(p => p.Text)), taken[0].Kind, () => Strings)
        {
            Attachments = taken.SelectMany(p => p.Attachments).ToList(),
            Context = taken[taken.Count - 1].Context, // the newest reading
            Skills = taken.SelectMany(p => p.Skills).GroupBy(k => k.Slug).Select(g => g.First()).ToList(),
            Chat = taken[0].Chat,
        };
        // Started at once: SendAsync is busy before its first await, so no other send can come in between.
        _ = SendAsync(message.Text, message);
    }

    private void ReturnPending()
    {
        var waiting = Pending.ToList();
        Pending.Clear();
        OnPropertyChanged(nameof(HasPending));
        Restore(waiting);
    }

    // Waiting messages that do not go: their texts into the composer, before the draft, and their attachments and skills back.
    private void Restore(IReadOnlyList<PendingMessageViewModel> waiting)
    {
        if (waiting.Count == 0)
        {
            return;
        }
        var texts = waiting.Select(p => p.Text).ToList();
        var draft = _input?.Trim() ?? "";
        if (draft.Length > 0)
        {
            texts.Add(draft);
        }
        Input = string.Join("\n\n", texts);
        foreach (var a in waiting.SelectMany(p => p.Attachments).Where(a => !Attachments.Contains(a)).ToList())
        {
            if (KeptChip(a.Id) is null) // the item may have been kept again while the message waited
            {
                Attachments.Add(a);
            }
        }
        foreach (var k in waiting.SelectMany(p => p.Skills).Where(k => !PickedSkills.Any(p => p.Slug == k.Slug)).ToList())
        {
            PickedSkills.Add(k);
        }
    }

    private void RefreshSteering()
    {
        OnPropertyChanged(nameof(CanSteer));
        SubmitCommand.NotifyCanExecuteChanged();
        SteerCommand.NotifyCanExecuteChanged();
        QueueCommand.NotifyCanExecuteChanged();
        StopAndSendCommand.NotifyCanExecuteChanged();
    }

    // "Stop everything": a send this chat still holds (waiting for the host's slot, or for its chat to start) ends as stopped, as
    // with this chat's own Stop, so it never goes out after the stop; it counts as a stopped chat, so the result line does not say
    // "Nothing was running.". An open Bypass question ends too, so Bypass cannot switch on after the stop. On the stopping thread.
    private void OnAgentStoppedHere(object? sender, StoppedHereEventArgs e)
    {
        _stoppedByPerson = true; // as this chat's own Stop: waiting messages go back into the composer, never out after the stop
        var stop = Volatile.Read(ref _stop);
        var held = _held && stop is { IsCancellationRequested: false };
        CancelAfterStop(stop);
        CancelAfterStop(Volatile.Read(ref _bypassAsk));
        if (held)
        {
            e.CountHeld();
        }
    }

    private static void CancelAfterStop(CancellationTokenSource? source)
    {
        try
        {
            source?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // that send or question has just ended
        }
        catch (AggregateException)
        {
            // something the host tied to the token failed while it was cancelled: it ends all the same
        }
    }

    /// <summary>The mode a chat starts in: the agent's default where it is available, never Bypass (sdk/38 D2).</summary>
    private ToolModeOption DefaultMode() =>
        ToolModes.FirstOrDefault(o => o.Mode == _agent.DefaultToolMode && o.Mode != ToolMode.Bypass && o.IsAvailable)
        ?? ToolModes.LastOrDefault(o => o.IsAvailable && o.Mode != ToolMode.Bypass)
        ?? ToolModes[0];

    /// <summary>
    /// The picker offers Bypass only where the server offers it to this agent now (<see cref="FadenstackAgent.BypassOffered"/>,
    /// within the ceiling); a Bypass that runs keeps its entry until it ends.
    /// </summary>
    private void RefreshBypassOption()
    {
        var offered = _agent.BypassOffered && Fadenstack.Tools.ToolModes.Narrowest(ToolMode.Bypass, _agent.Ceiling) == ToolMode.Bypass;
        _bypassOption.IsAvailable = offered;
        var listed = ToolModes.Contains(_bypassOption);
        if (offered && !listed)
        {
            ToolModes.Add(_bypassOption);
        }
        else if (!offered && listed && _selectedMode != _bypassOption)
        {
            ToolModes.Remove(_bypassOption);
        }
        SelectToolModeCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Leaving a chat (a new one, another one) stops a Bypass confirmation still waiting for the person. A Bypass that
    /// runs goes on: parallel chats never break (owner, 2026-11-09), and the chat list shows it with its time left.
    /// </summary>
    private void LeaveBypass() => _bypassAsk?.Cancel();

    /// <summary>The chat list says which chats run in Bypass, and for how long, by the server's clock.</summary>
    private void ShowBypassTimes()
    {
        var live = _agent.Grants.Available
            ? _agent.Grants.Live.Where(g => g.Kind == GrantKinds.Bypass && g.Status == "active").ToList()
            : new List<AgentGrant>();
        foreach (var item in Sessions)
        {
            var grant = live.FirstOrDefault(g => g.ConversationId == item.Id);
            item.SetBypass(grant is null ? null : _agent.Grants.Remaining(grant));
        }
    }

    private async Task EndBypassQuietlyAsync(AgentGrant bypass)
    {
        try
        {
            await _agent.Grants.RevokeAsync(bypass.Id);
        }
        catch (Exception e)
        {
            // Not told: the grant runs on at the server until its time; the chat's next turn ends it first.
            Error = ErrorText(e);
        }
    }

    /// <summary>A conversation made for a confirmation that came to nothing: gone again, as if never asked.</summary>
    private async Task ForgetAsync(ChatSession made)
    {
        _session = null;
        OnPropertyChanged(nameof(CurrentSessionId));
        try
        {
            await _agent.DeleteSessionAsync(made.Id);
        }
        catch (Exception)
        {
            // an empty conversation stays in the history; nothing ran in it
        }
    }

    /// <summary>This chat's Bypass ended (its time, a Stop, the server): the chat goes back to the mode it had before.</summary>
    private async void OnBypassEnded(object? sender, EventArgs e)
    {
        if (_session is { ToolMode: ToolMode.Bypass } session)
        {
            try
            {
                await session.StopBypassAsync(); // nothing left to end: only the mode it had before
            }
            catch (Exception)
            {
                session.ToolMode = DefaultMode().Mode; // what is left ends before its next turn
            }
        }
        if (_selectedMode == _bypassOption)
        {
            var back = _session is { } s ? ToolModes.FirstOrDefault(o => o.Mode == s.ToolMode && o.Mode != ToolMode.Bypass && o.IsAvailable) : null;
            SetProperty(ref _selectedMode, back ?? DefaultMode(), nameof(SelectedToolMode));
            OnPropertyChanged(nameof(ToolModeHint));
        }
        RefreshBypassOption();
    }

    /// <summary>The device's grants at start, for the marker; a server that cannot say leaves it off.</summary>
    private async Task RefreshGrantsAsync()
    {
        try
        {
            await _agent.Grants.RefreshAsync();
        }
        catch (FadenstackException)
        {
            // the marker shows once a stream or a grant says more
        }
        Grants.Tick();
    }

    private void OpenAbout()
    {
        IsSettingsOpen = false;
        IsModeMenuOpen = false;
        IsReasoningMenuOpen = false;
        IsHistoryOpen = false;
        IsAboutOpen = true;
    }

    /// <summary>About and the footer's link, in the panel's language, for the agent as far as it is known.</summary>
    private (AboutInfo About, PanelLink? Branding) BuildAbout()
    {
        // ServerClient, not Client: an agent on the person's own endpoint has no server; About shows its endpoint instead.
        var about = AboutInfo.Create(_profile, _agent.App, SdkInfo.Version, _agent.ServerClient?.Options.ServerUrl ?? _agent.EndpointUrl,
            _agent.Connection,
            _options.RefSource, Strings);
        var branding = _options.Branding
            ? new PanelLink(AboutInfo.Product, AboutLinks.PanelWebsite(_options.RefSource, SdkInfo.Version), Strings)
            : null;
        return (about, branding);
    }

    private void RefreshAbout()
    {
        (About, BrandingLink) = BuildAbout();
        _report?.Refresh();
    }

    /// <summary>The texts for the language: the host's fixed ones, the organisation's, the user's pick, or the host's language.</summary>
    private UiStrings Resolve()
    {
        if (_options.Strings is { } fixedTexts)
        {
            return fixedTexts;
        }
        var id = _locked ?? _language;
        return new UiStrings(Culture(id == Automatic ? AutomaticTag() : id), _options.TextOverrides);
    }

    /// <summary>The offered language nearest the host's.</summary>
    private string AutomaticTag() => Nearest(_options.AutomaticLanguage ?? CultureInfo.CurrentUICulture);

    /// <summary>The offered language nearest <paramref name="culture"/>: de-AT finds de, zh-CN and zh zh-Hans; English when none.</summary>
    private string Nearest(CultureInfo culture) => NearestOffered(culture) ?? Offered("en") ?? _languages[0];

    private string? NearestOffered(CultureInfo culture)
    {
        for (var c = culture; !Equals(c, CultureInfo.InvariantCulture); c = c.Parent)
        {
            if (Offered(c.Name) is { } offered)
            {
                return offered;
            }
        }
        // A language alone, as the console writes it: zh is zh-CN, whose parent is zh-Hans.
        if (culture.IsNeutralCulture && !Equals(culture, CultureInfo.InvariantCulture))
        {
            try
            {
                var specific = CultureInfo.CreateSpecificCulture(culture.Name);
                if (!Equals(specific, culture) && !Equals(specific, CultureInfo.InvariantCulture))
                {
                    return NearestOffered(specific);
                }
            }
            catch (CultureNotFoundException)
            {
                // none: as it is
            }
        }
        return null;
    }

    /// <summary>
    /// The language the user picked in another client or the console wins over this computer's, when the panel offers it
    /// (de-AT is German, zh Simplified Chinese; a language it lacks changes nothing). A pick made here since the panel
    /// opened stays.
    /// </summary>
    private void AdoptUserLanguage(string? tag)
    {
        if (string.IsNullOrEmpty(tag) || _languagePicked || !CanChangeLanguage)
        {
            return;
        }
        var culture = Culture(tag!);
        if (Equals(culture, CultureInfo.InvariantCulture) || NearestOffered(culture) is not { } key || key == _language)
        {
            return;
        }
        _language = key;
        ApplyLanguage();
        try
        {
            _preferences.Set(LanguagePreference, key);
        }
        catch (Exception)
        {
            // not remembered on this computer: the profile says it again next time
        }
    }

    private string? Offered(string? tag) => tag is null ? null : _languages.FirstOrDefault(l => string.Equals(l, tag, StringComparison.OrdinalIgnoreCase));

    private static CultureInfo Culture(string tag)
    {
        try
        {
            return CultureInfo.GetCultureInfo(tag);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }

    private string? Read()
    {
        try
        {
            return _preferences.Get(LanguagePreference);
        }
        catch (Exception)
        {
            return null; // the store failed: the automatic language
        }
    }

    private IReadOnlyList<LanguageOption> BuildLanguageOptions()
    {
        if (_options.Strings is not null)
        {
            return Array.Empty<LanguageOption>();
        }
        var automatic = new UiStrings(Culture(AutomaticTag()), _options.TextOverrides);
        var chosen = Language;
        return new[] { new LanguageOption(Automatic, Strings.LanguageAutomatic(automatic.LanguageName), Strings.Language, chosen == Automatic) }
            .Concat(_languages.Select(tag =>
            {
                var texts = new UiStrings(Culture(tag), _options.TextOverrides);
                return new LanguageOption(tag, texts.LanguageName, texts.Language, string.Equals(chosen, tag, StringComparison.OrdinalIgnoreCase));
            }))
            .ToList();
    }

    /// <summary>Every text on screen in the new language: the conversation's, the history's, the menus'.</summary>
    private void ApplyLanguage()
    {
        var strings = Resolve();
        Strings = strings;
        foreach (var option in ToolModes)
        {
            option.Retext(strings);
        }
        foreach (var option in ReasoningOptions)
        {
            option.Retext(strings);
        }
        _selectedReasoning?.Retext(strings);
        OnPropertyChanged(nameof(ReasoningPillText));
        OnPropertyChanged(nameof(ReasoningAutomationName));
        OnPropertyChanged(nameof(ReasoningToolTip));
        OnPropertyChanged(nameof(ReasoningHint));
        if (!ToolModes.Contains(_bypassOption))
        {
            _bypassOption.Retext(strings);
        }
        var now = _options.Clock();
        foreach (var session in Sessions)
        {
            session.Retext(strings, now);
        }
        OnPropertyChanged(nameof(SessionTitle));
        OnPropertyChanged(nameof(AgentOffText));
        OnPropertyChanged(nameof(CheckAgainText));
        OnPropertyChanged(nameof(EarlierDataSetAsideText));
        OnPropertyChanged(nameof(EarlierDataSetAsideDismissText));
        OnPropertyChanged(nameof(EarlierDataOtherAddressText));
        OnPropertyChanged(nameof(EarlierDataOtherAddressDismissText));
        foreach (var turn in Turns)
        {
            turn.Retext(strings);
        }
        SkillPicker.Retext();
        Grants.Retext(strings);
        ContentLogging.Retext();
        RefreshAbout();
        _languageOptions = BuildLanguageOptions();
        OnPropertyChanged(nameof(Language));
        OnPropertyChanged(nameof(LanguageOptions));
        OnPropertyChanged(nameof(Greeting));
        RefreshSuggestions();
        OnPropertyChanged(nameof(ToolModeHint));
    }

    /// <summary>The agent's suggestions in the panel's language (six at most).</summary>
    private void RefreshSuggestions()
    {
        var suggestions = UiField("suggestions") is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!).Take(6).ToList()
            : new List<string>();
        if (suggestions.SequenceEqual(Suggestions))
        {
            return;
        }
        Suggestions.Clear();
        foreach (var suggestion in suggestions)
        {
            Suggestions.Add(suggestion);
        }
    }

    /// <summary>
    /// A field of the agent's <c>ui</c> in the panel's language: <c>ui.languages</c> may carry the greeting and suggestions
    /// per language tag ("de", "zh-Hans"; "de" also serves "de-AT"), the definition's own serve the rest.
    /// </summary>
    private JsonElement? UiField(string name)
    {
        if (_profileUi is null)
        {
            return null;
        }
        if (_profileUi.TryGetValue("languages", out var languages) && languages.ValueKind == JsonValueKind.Object)
        {
            foreach (var tag in LanguageTags(Strings))
            {
                foreach (var own in languages.EnumerateObject())
                {
                    if (string.Equals(own.Name, tag, StringComparison.OrdinalIgnoreCase) && own.Value.ValueKind == JsonValueKind.Object
                        && own.Value.TryGetProperty(name, out var value))
                    {
                        return value;
                    }
                }
            }
        }
        return _profileUi.TryGetValue(name, out var field) ? field : null;
    }

    /// <summary>The chat's language, the most specific tag first ("de-AT", "de"), then the one its texts are in.</summary>
    private static IEnumerable<string> LanguageTags(UiStrings strings)
    {
        for (var culture = strings.Culture; !Equals(culture, CultureInfo.InvariantCulture); culture = culture.Parent)
        {
            yield return culture.Name;
        }
        yield return strings.Language;
    }

    private async Task LoadEarlierAsync()
    {
        if (_loadedFrom == 0)
        {
            return;
        }
        var from = Math.Max(0, _loadedFrom - _options.PageSize);
        var page = _history.Skip(from).Take(_loadedFrom - from).ToList();
        var older = await Task.Run(() => page.Select(t => TranscriptTurns.Build(this, t, _options.PreviewLength)).ToList());
        for (var k = 0; k < older.Count; k++)
        {
            Turns.Insert(k, older[k]);
        }
        _loadedFrom = from;
        OnPropertyChanged(nameof(HasEarlierTurns));
        LoadEarlierCommand.NotifyCanExecuteChanged();
    }

    private async Task ResetApprovalsAsync()
    {
        IsModeMenuOpen = false;
        _session?.ResetApprovals();
        try
        {
            await Task.Run(() => _agent.ResetApprovalsAsync()); // writes a file: not on the UI thread
        }
        catch (Exception e)
        {
            Error = ErrorText(e);
        }
    }

    private async Task ToggleHistoryAsync()
    {
        IsHistoryOpen = !IsHistoryOpen;
        if (IsHistoryOpen)
        {
            await RefreshSessionsAsync();
        }
    }

    private async Task DeleteSessionAsync(SessionItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }
        await _agent.DeleteSessionAsync(item.Id);
        if (item.Id == _opening?.Id)
        {
            SetOpening(null); // a deleted chat is not opened after all
        }
        Sessions.Remove(item);
        if (item.Id == _session?.Id)
        {
            NewChat();
        }
    }

    // -- the turn, on a background thread -------------------------------------------------------------

    private async Task RunTurnAsync(TurnViewModel turn, string text, IReadOnlyList<AttachmentViewModel> attached, IReadOnlyList<SkillOption> skills,
        ToolMode mode, CancellationToken cancellationToken)
    {
        try
        {
            var attachments = new List<MessageAttachment>();
            foreach (var a in attached)
            {
                try
                {
                    if (await a.ResolveAsync(cancellationToken).ConfigureAwait(false) is { } resolved)
                    {
                        if (!resolved.IsPicture)
                        {
                            attachments.Add(resolved);
                        }
                        else if (PictureData.Check(resolved.Content) is { Ok: true } good)
                        {
                            // Whatever put a picture on the chip (the host's own attachment included): the same check as AttachPicture, before it is sent.
                            attachments.Add(resolved with { Content = good.DataUrl, MediaType = good.MediaType });
                        }
                        else
                        {
                            var refused = PictureSentence(PictureData.Check(resolved.Content).Problem);
                            var name = a.Title;
                            _batcher.Enqueue(() => turn.AddPart(Parts.NoticePart.Localized(Strings, Parts.NoticeSeverity.Warning, s => (s.NotAttached(name), refused, null))));
                        }
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    var title = a.Title;
                    _batcher.Enqueue(() => turn.AddPart(Parts.NoticePart.Localized(Strings, Parts.NoticeSeverity.Warning, s => (s.NotAttached(title), HostErrorText(e), null))));
                }
            }
            if (_session is null)
            {
                _session = await _agent.StartSessionAsync(mode, cancellationToken).ConfigureAwait(false);
                _batcher.Enqueue(() => OnPropertyChanged(nameof(CurrentSessionId)));
            }
            _session.ToolMode = mode;
            var options = new SendOptions
            {
                Attachments = attachments,
                Skills = skills.Select(s => new PickedSkill(s.Slug, s.Name)).ToList(),
            };
            await foreach (var e in _session.StreamAsync(text, options, cancellationToken).ConfigureAwait(false))
            {
                Apply(turn, e);
            }
        }
        catch (Exception e) when (e is OperationCanceledException || cancellationToken.IsCancellationRequested)
        {
            // A stop the person chose ends as stopped, never as "Something went wrong" (also when the transport's own error follows it).
            _batcher.Enqueue(() => turn.Stop(_options.Clock()));
        }
        catch (FadenstackSignInRequiredException e)
        {
            _batcher.Enqueue(() =>
            {
                SignInRequired = true;
                Failed(turn, e);
            });
        }
        catch (Exception e)
        {
            _batcher.Enqueue(() => Failed(turn, e));
        }
    }

    private async Task<HostCommandResult?> RunCommandAsync(TurnViewModel turn, string name, IReadOnlyDictionary<string, object?> arguments,
        OutgoingCommand command, ToolMode mode, CancellationToken cancellationToken)
    {
        HostCommandResult? result = null;
        try
        {
            if (_session is null)
            {
                _session = await _agent.StartSessionAsync(mode, cancellationToken).ConfigureAwait(false);
                _batcher.Enqueue(() => OnPropertyChanged(nameof(CurrentSessionId)));
            }
            _session.ToolMode = mode;
            var options = new HostCommandOptions { Origin = command.Origin, Label = command.Label };
            await foreach (var e in _session.StreamToolAsync(name, arguments, options, cancellationToken).ConfigureAwait(false))
            {
                Apply(turn, e);
                if (e is ToolCallCompleted completed)
                {
                    result = new HostCommandResult(completed.TurnId, completed.CallId, completed.Outcome, completed.Result);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException || cancellationToken.IsCancellationRequested)
        {
            _batcher.Enqueue(() => turn.Stop(_options.Clock()));
        }
        catch (FadenstackSignInRequiredException e)
        {
            _batcher.Enqueue(() =>
            {
                SignInRequired = true;
                Failed(turn, e);
            });
        }
        catch (Exception e)
        {
            _batcher.Enqueue(() => Failed(turn, e));
        }
        return result;
    }

    private void Apply(TurnViewModel turn, AgentEvent e)
    {
        switch (e)
        {
            case TurnStarted started:
                _batcher.Enqueue(() => turn.Id = started.TurnId);
                break;
            case TextDelta t:
                _batcher.EnqueueText(turn, t.Text, turn.AppendText);
                break;
            case ReasoningDelta r:
                _batcher.EnqueueText(_reasoningKey, r.Text, s => turn.AppendReasoning(s, _options.Clock()));
                break;
            case ToolCallStarted s:
                _batcher.Enqueue(() => turn.ToolStarted(s));
                break;
            case ToolCallCompleted c:
                _batcher.Enqueue(() => turn.ToolCompleted(c));
                break;
            case ApprovalRequested a:
                OnApprovalEvent(turn, a.Request);
                break;
            case ApprovalDecided d:
                _batcher.Enqueue(() => turn.ApprovalDecided(d.Request, d.Decision));
                break;
            case NoticeRaised n:
                _batcher.Enqueue(() => turn.AddNotice(n.Notice));
                break;
            case GatewayEvent g:
                _batcher.Enqueue(() =>
                {
                    foreach (var renderer in _renderers)
                    {
                        if (renderer.TryRender(g.Event, turn))
                        {
                            break;
                        }
                    }
                });
                break;
            case TurnCompleted done:
                _batcher.Enqueue(() => turn.Complete(done.Result, _options.Clock()));
                break;
        }
    }

    // An approval arrives twice: as an event, in order with the turn's other events, and as the broker's
    // request, which carries the answer. The card is added by whichever comes second, so it sits where the
    // event put it.

    private void OnApprovalEvent(TurnViewModel turn, ApprovalRequest request)
    {
        PendingApproval? pending;
        lock (_approvalGate)
        {
            var key = Key(request);
            if (!_waitingForEvent.TryGetValue(key, out pending))
            {
                _eventsWithoutRequest.Add(key);
                return;
            }
            _waitingForEvent.Remove(key);
        }
        _batcher.Enqueue(() => turn.AddApproval(pending));
    }

    private void OnApprovalRequested(PendingApproval pending)
    {
        // Another chat's request (several chats share one broker): not ours to show, keep, or answer.
        if (pending.Request.SessionId.Length > 0 && pending.Request.SessionId != _session?.Id)
        {
            return;
        }
        var turn = _current;
        lock (_approvalGate)
        {
            var key = Key(pending.Request);
            if (!_eventsWithoutRequest.Remove(key))
            {
                _waitingForEvent[key] = pending;
                return;
            }
        }
        if (turn is null)
        {
            pending.Resolve(ApprovalDecision.Deny("The chat is closed."));
            return;
        }
        _batcher.Enqueue(() => turn.AddApproval(pending));
    }

    private static string Key(ApprovalRequest request) => request.CallId + "\u0001" + request.ToolName;

    private void TouchCurrentSession(string text)
    {
        if (_session is null)
        {
            return;
        }
        var now = _options.Clock();
        var item = Sessions.FirstOrDefault(s => s.Id == _session.Id);
        if (item is null)
        {
            item = new SessionItemViewModel(_session.Id, text.Length <= 60 ? text : text.Substring(0, 57) + "...", now, now, Strings);
            Sessions.Insert(0, item);
        }
        else
        {
            item.Touch(now, now);
            var index = Sessions.IndexOf(item);
            if (index > 0)
            {
                Sessions.Move(index, 0);
            }
        }
        ShowBypassTimes();
        MarkCurrent();
    }

    private void MarkCurrent()
    {
        foreach (var s in Sessions)
        {
            s.IsCurrent = s.Id == _session?.Id;
        }
        OnPropertyChanged(nameof(SessionTitle));
    }

    private void SetOpening(Opening? opening)
    {
        if (!ReferenceEquals(_opening, opening))
        {
            _opening = opening;
            Refresh();
        }
    }

    /// <summary>One pick of a chat to open; compared by reference, so the same chat picked twice is two picks.</summary>
    private sealed class Opening(string id)
    {
        public string Id { get; } = id;
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(IsInputEnabled));
        OnPropertyChanged(nameof(IsStarting));
        SendCommand.NotifyCanExecuteChanged();
        RefreshSteering();
        SendSuggestionCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        NewChatCommand.NotifyCanExecuteChanged();
        OpenSessionCommand.NotifyCanExecuteChanged();
        DeleteSessionCommand.NotifyCanExecuteChanged();
        ResetApprovalsCommand.NotifyCanExecuteChanged();
    }
}
