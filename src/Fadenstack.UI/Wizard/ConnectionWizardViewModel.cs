using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fadenstack.Agents;
using Fadenstack.Auth;
using Fadenstack.Endpoints;
using Fadenstack.UI.Services;

namespace Fadenstack.UI.Wizard;

/// <summary>Why a typed address was not taken.</summary>
public enum AddressProblem
{
    None,

    /// <summary>Not an http(s) address, or one with a user name in it.</summary>
    Invalid,

    /// <summary>Plain http to another computer: https is needed (or, for an endpoint, the local network with the opt-in).</summary>
    HttpsRequired,

    /// <summary>The machine policy's <c>endpoints</c> list does not have it.</summary>
    NotAllowed,

    /// <summary>The machine policy's <c>plainHttp</c> is forbidden.</summary>
    PlainHttpForbidden,

    /// <summary>A key over plain http to the local network: never (D3).</summary>
    KeyNeedsHttps,
}

/// <summary>Why the first pairing request failed (<see cref="WizardStep.StartFailed"/>).</summary>
public enum StartFailure
{
    Unreachable,
    CertificateNotTrusted,

    /// <summary>Too many pairings from this address: <see cref="ConnectionWizardViewModel.RetryAt"/> says when to try again.</summary>
    RateLimited,

    /// <summary>The server named its sign-in page on another address than its own (a proxy's <c>Host</c> or <c>X-Forwarded-Proto</c>).</summary>
    PageElsewhere,

    ServerError,
}

/// <summary>Why the password sign-in failed (<see cref="WizardStep.PasswordError"/>).</summary>
public enum PasswordFailure
{
    BadCredentials,
    HttpsRequired,
    NotFadenstack,
    Unreachable,
    CertificateNotTrusted,
    Other,
}

/// <summary>
/// The connection wizard (sdk/51 F15, I15): one state machine for "Connect to my organisation" (pairing, the password
/// fallback) and "Use my own AI" (acceptance, the local search, the key, the check, the model), and for Settings ›
/// Connection. Platform-neutral: the skins draw <see cref="Step"/> and bind the commands; the app gives the stores, its
/// own steps and its declarations (<see cref="WizardOptions"/>), calls <see cref="StartAsync"/>, and on
/// <see cref="Completed"/> builds the agent from <see cref="Result"/>.
/// </summary>
/// <remarks>
/// No secret stays here (ASVS 5.0 V13): a key goes straight to the <see cref="IEndpointKeyStore"/> and only
/// <see cref="KeySet"/> remains; a password is a command parameter from the skin's secure input, passed once to the login
/// call; the pairing code stays inside the SDK. The view model never assumes the UI thread: after every await it returns to
/// it through <see cref="IUiDispatcher"/>. A newer action makes every older one's answer stale, and a stale answer changes
/// nothing.
/// </remarks>
public sealed class ConnectionWizardViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(60);

    /// <summary>The problems that make an endpoint unusable, the one to show first first.</summary>
    private static readonly EndpointProblem[] Blocking =
    [
        EndpointProblem.KeyRejected, EndpointProblem.OriginRefused, EndpointProblem.CertificateNotTrusted,
        EndpointProblem.Unreachable, EndpointProblem.PlainHttpRefused, EndpointProblem.RateLimited,
        EndpointProblem.ModelNotFound, EndpointProblem.NotCompatible,
    ];

    private static readonly HashSet<WizardStep> Busy =
    [
        WizardStep.BeforeChoice, WizardStep.AppPrecondition, WizardStep.Checking, WizardStep.ServerAccepted,
        WizardStep.PairStarting, WizardStep.Approved, WizardStep.Redeeming, WizardStep.OwnSearching, WizardStep.BeforeCheck,
        WizardStep.OwnChecking, WizardStep.OwnDone, WizardStep.AfterConnect,
    ];

    private readonly WizardOptions _options;
    private readonly IConnectionStore _store;
    private readonly IServerSignIn? _server;
    private readonly IEndpointChecker _checker;
    private readonly IEndpointKeyStore? _keys;
    private readonly IWizardClock _clock;
    private readonly IUiDispatcher _dispatcher;
    private readonly IClipboard _clipboard;
    private readonly ILinkOpener? _links;
    private Func<UiStrings> _strings;

    private CancellationTokenSource? _run;
    private IDisposable? _timer;
    private IDisposable? _retryTimer;
    private PairingTicket? _ticket;
    private ModelEndpoint? _pending;
    private ITokenProvider? _keyProvider;
    private bool _modelChosen;
    private bool _started;
    private bool _passwordBusy;
    private int _flows; // each guarded flow's number: a newer flow makes an older one's failure stale

    private WizardStep _step = WizardStep.Choose;
    private WizardOutcome _outcome;
    private ConnectionResult? _result;
    private IWizardStep? _appStep;
    private bool _appStepRefused;
    private bool _storeFailed;
    private bool _signInEnded;
    private string _serverAddressText = "";
    private AddressProblem _addressError;
    private Uri? _serverUrl;
    private string? _userCode;
    private Uri? _pairingPage;
    private TimeSpan _timeLeft;
    private bool _isRetrying;
    private StartFailure? _startFailure;
    private DateTimeOffset? _retryAt;
    private SignedInUser? _person;
    private IReadOnlyList<AgentSignIn> _agents = Array.Empty<AgentSignIn>();
    private string _email = "";
    private PasswordFailure? _passwordFailure;
    private bool _accepted;
    private bool _searchConsent;
    private IReadOnlyList<LocalEndpoint> _found = Array.Empty<LocalEndpoint>();
    private EndpointPreset? _selectedPreset;
    private string _endpointAddressText = "";
    private bool _needsKey;
    private bool _keySet;
    private EndpointProblem? _problem;
    private EndpointReport? _report;
    private IReadOnlyList<string> _models = Array.Empty<string>();
    private string? _selectedModel;
    private bool _deleteLocalChats;
    private ServerCertificateProblem _certificateProblem;
    private ServerCertificate? _shownCertificate;
    private bool _certificateDetailsShown;

    /// <param name="options">What the app declares and what the wizard runs with.</param>
    /// <param name="store">Where the app keeps the connection.</param>
    /// <param name="server">Path A's server side (<see cref="ServerSignIn"/>); needed when the app offers the server path.</param>
    /// <param name="keys">The key store for endpoint keys; needed when the app offers its own AI.</param>
    /// <param name="checker">Path B's checks; <see cref="EndpointChecker"/> with <see cref="WizardOptions.CheckOptions"/> by default.</param>
    /// <param name="clock">The time and the timers; <see cref="SystemWizardClock"/> by default.</param>
    /// <param name="dispatcher">The UI thread; inline by default (tests, headless hosts).</param>
    /// <param name="clipboard">For "copy the code".</param>
    /// <param name="links">Opens the pairing page in the browser.</param>
    /// <param name="strings">The texts; the current UI language's by default (the acceptance record names its language).</param>
    public ConnectionWizardViewModel(WizardOptions options, IConnectionStore store, IServerSignIn? server = null,
        IEndpointKeyStore? keys = null, IEndpointChecker? checker = null, IWizardClock? clock = null,
        IUiDispatcher? dispatcher = null, IClipboard? clipboard = null, ILinkOpener? links = null, Func<UiStrings>? strings = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (options.OffersServer && server is null)
        {
            throw new ArgumentException("The server path needs its sign-in (ServerSignIn).", nameof(server));
        }
        if (options.OffersOwnAi && keys is null)
        {
            throw new ArgumentException("The own-AI path needs a key store.", nameof(keys));
        }
        _server = server;
        _keys = keys;
        _checker = checker ?? new EndpointChecker(options.CheckOptions);
        _dispatcher = dispatcher ?? InlineDispatcher.Instance;
        _clock = clock ?? new SystemWizardClock(_dispatcher);
        _clipboard = clipboard ?? new NoClipboard();
        _links = links;
        var current = UiStrings.Current;
        _strings = strings ?? (() => current);

        var policy = options.Policy;
        Presets = EndpointPreset.All.Where(p => p.BaseUrl is null || policy.AllowsEndpoint(p.BaseUrl)).ToList();
        if (policy.Server is { } named)
        {
            _serverAddressText = named.AbsoluteUri;
        }

        ChooseServerCommand = new RelayCommand(OpenServerAddress, () => Is(WizardStep.Choose) && CanChooseServer);
        ChooseOwnAiCommand = new RelayCommand(OpenOwnAccept, () => Is(WizardStep.Choose) && CanChooseOwnAi);
        ChooseDemoCommand = new RelayCommand(() => Finish(WizardOutcome.Demo), () => Is(WizardStep.Choose) && CanChooseDemo);
        CloseCommand = new RelayCommand(() => Finish(WizardOutcome.Closed), () => _step != WizardStep.Finished);
        CancelCommand = new RelayCommand(Cancel, CanCancel);
        BackCommand = new RelayCommand(Back, CanGoBack);
        SubmitServerCommand = new AsyncRelayCommand(Guarded(SubmitServerAsync), () => Is(WizardStep.ServerAddress));
        ChangeServerCommand = new RelayCommand(ChangeServer, CanChangeServer);
        TrustServerCommand = new AsyncRelayCommand(Guarded(TrustServerAsync), () => Is(WizardStep.CertificateNotTrusted) && CanTrustCertificate);
        ToggleCertificateDetailsCommand = new RelayCommand(() => CertificateDetailsShown = !CertificateDetailsShown,
            () => Is(WizardStep.CertificateNotTrusted) && _shownCertificate is not null);
        RetryCommand = new AsyncRelayCommand(Guarded(RetryAsync), CanRetry);
        NewCodeCommand = new AsyncRelayCommand(Guarded(StartPairingAsync), () => Is(WizardStep.Denied, WizardStep.Expired));
        UsePasswordCommand = new RelayCommand(UsePassword,
            () => _options.PasswordFallback && Is(WizardStep.PairCode, WizardStep.ServerTooOld));
        BackToCodeCommand = new AsyncRelayCommand(Guarded(StartPairingAsync),
            () => !_passwordBusy && Is(WizardStep.Password, WizardStep.PasswordError));
        SignInWithPasswordCommand = new AsyncItemCommand<string>(Guarded<string>(SignInWithPasswordAsync),
            _ => !_passwordBusy && Is(WizardStep.Password));
        OpenPairingPageCommand = new RelayCommand(() => _links?.TryOpen(_pairingPage!), () => Is(WizardStep.PairCode) && _pairingPage is not null);
        CopyCodeCommand = new RelayCommand(() => _clipboard.SetText(_userCode!), () => Is(WizardStep.PairCode) && _userCode is not null);
        AcceptCommand = new AsyncRelayCommand(Guarded(AcceptAsync), () => Is(WizardStep.OwnAccept) && _accepted);
        ServerModeInsteadCommand = new RelayCommand(OpenServerAddress, () => Is(WizardStep.OwnAccept) && CanChooseServer);
        SelectPresetCommand = new ItemCommand<EndpointPreset>(SelectPreset, p => p is not null && Is(WizardStep.OwnPick));
        SelectFoundCommand = new ItemCommand<LocalEndpoint>(SelectFound, f => f is not null && Is(WizardStep.OwnPick));
        UseEndpointCommand = new AsyncRelayCommand(Guarded(UseEndpointAsync), () => Is(WizardStep.OwnPick));
        ConfirmPlainHttpCommand = new AsyncRelayCommand(Guarded(RunCheckAsync), () => Is(WizardStep.OwnPlainHttp));
        SubmitKeyCommand = new AsyncItemCommand<string>(Guarded<string>(SubmitKeyAsync), _ => Is(WizardStep.OwnKey));
        EnterKeyCommand = new RelayCommand(() =>
        {
            NeedsKey = true;
            Go(WizardStep.OwnKey);
        }, () => Is(WizardStep.OwnFailed) && _problem == EndpointProblem.KeyRejected && _pending is { AllowPlainHttpInLan: false });
        ShowHelpCommand = new RelayCommand(() => Go(WizardStep.OwnHelp),
            () => Is(WizardStep.OwnFailed) && _problem == EndpointProblem.OriginRefused);
        ContinueCommand = new AsyncRelayCommand(Guarded(ContinueAsync),
            () => Is(WizardStep.OwnResult) || (Is(WizardStep.OwnModel) && !string.IsNullOrEmpty(_selectedModel)));
        ConnectOrganisationCommand = new RelayCommand(OpenServerAddress, () => Is(WizardStep.Settings) && CanChooseServer);
        ChangeEndpointCommand = new RelayCommand(OpenOwnAccept, () => Is(WizardStep.Settings) && CanChooseOwnAi);
        SignOutCommand = new RelayCommand(() =>
        {
            DeleteLocalChats = false;
            Go(WizardStep.SignOut);
        }, () => Is(WizardStep.Settings) && _options.Current is not null);
        ConfirmSignOutCommand = new AsyncRelayCommand(Guarded(ConfirmSignOutAsync), () => Is(WizardStep.SignOut));
    }

    /// <summary>The wizard is over (<see cref="WizardStep.Finished"/>): how, in <see cref="Outcome"/>.</summary>
    public event EventHandler<WizardOutcome>? Completed;

    // ---- State ----

    public WizardStep Step
    {
        get => _step;
        private set
        {
            if (SetProperty(ref _step, value))
            {
                OnPropertyChanged(nameof(IsBusy));
                Refresh();
            }
        }
    }

    public WizardOutcome Outcome { get => _outcome; private set => SetProperty(ref _outcome, value); }

    /// <summary>The connection, once made (saved before <see cref="Completed"/>); keys and tokens are never in it.</summary>
    public ConnectionResult? Result { get => _result; private set => SetProperty(ref _result, value); }

    /// <summary>A step is running: the skin shows progress and offers Cancel.</summary>
    public bool IsBusy => Busy.Contains(_step) || _passwordBusy;

    /// <summary>The app's step that runs now (a skin may draw it), or null.</summary>
    public IWizardStep? AppStep { get => _appStep; private set => SetProperty(ref _appStep, value); }

    /// <summary>The app's last step stopped the flow (a permission refused).</summary>
    public bool AppStepRefused { get => _appStepRefused; private set => SetProperty(ref _appStepRefused, value); }

    /// <summary>
    /// The app could not keep what the wizard handed it (its settings could not be written): the step that needed it is
    /// shown again, to try once more. Cleared when the next action starts.
    /// </summary>
    public bool StoreFailed { get => _storeFailed; private set => SetProperty(ref _storeFailed, value); }

    /// <summary>The "your sign-in ended" banner (<see cref="WizardEntry.ReSignIn"/>).</summary>
    public bool SignInEnded { get => _signInEnded; private set => SetProperty(ref _signInEnded, value); }

    public bool CanChooseServer => _options.OffersServer;

    /// <summary>Own AI is offered and the policy allows it (<c>standalone</c>).</summary>
    public bool CanChooseOwnAi => _options.OffersOwnAi && _options.Policy.Standalone == PolicyAccess.Allowed;

    public bool CanChooseDemo => _options.OffersDemo && _options.Policy.Server is null;

    /// <summary>The machine policy names the server: the address cannot be changed.</summary>
    public bool ServerLocked => _options.Policy.Server is not null;

    /// <summary>The connection the app has now (Settings).</summary>
    public ConnectionResult? Current => _options.Current;

    // Path A.

    public string ServerAddressText
    {
        get => _serverAddressText;
        set
        {
            if (!ServerLocked && SetProperty(ref _serverAddressText, value ?? ""))
            {
                AddressError = AddressProblem.None;
            }
        }
    }

    public AddressProblem AddressError { get => _addressError; private set => SetProperty(ref _addressError, value); }

    // The server's certificate (sdk 0.3.6: "Trust this server").

    /// <summary>Why the server's certificate was refused, at <see cref="WizardStep.CertificateNotTrusted"/>.</summary>
    public ServerCertificateProblem CertificateProblem => _certificateProblem;

    /// <summary>The certificate the server showed, where the SDK saw it: "Show details" draws it.</summary>
    public ServerCertificate? ShownCertificate => _shownCertificate;

    /// <summary>
    /// "Trust this server" is offered: the certificate comes from an authority this computer does not know (never a wrong
    /// name, a time problem or anything else), the machine policy allows it (<c>acceptCertificates</c>), and the app keeps the
    /// authority (<see cref="IServerCertificateStore"/>) and its sign-in uses it (<see cref="IServerCertificateTrust"/>).
    /// </summary>
    public bool CanTrustCertificate => _certificateProblem == ServerCertificateProblem.UnknownAuthority && _shownCertificate is not null
        && _options.Policy.AcceptCertificates == PolicyAccess.Allowed && _server is IServerCertificateTrust && _store is IServerCertificateStore;

    /// <summary>
    /// The person trusted an authority for this server before (here, or kept by the app and handed back), and the server now
    /// shows another one: the certificate changed. The organisation's CA does not count.
    /// </summary>
    public bool CertificateChanged =>
        _serverUrl is { } server && (_server as IServerCertificateTrust)?.TrustedCertificateFor(server) is not null;

    /// <summary>What the certificate step says: the question when it may be trusted, else why not, in plain words.</summary>
    public string CertificateText
    {
        get
        {
            var s = _strings();
            if (CanTrustCertificate)
            {
                // T4 (sdk 0.3.7): a stored authority has the issuer's name; the line says so, and that only this server's certificate is kept.
                var clash = _shownCertificate is { SharesNameWithStoredAuthority: true } ? "\n" + s.WizardCertificateNameClash : "";
                return (CertificateChanged ? s.WizardCertificateChanged : s.WizardCertificateAsk) + clash + "\n" + s.WizardCertificateCompare;
            }
            return _certificateProblem switch
            {
                ServerCertificateProblem.NameMismatch => s.WizardCertificateWrongName,
                ServerCertificateProblem.Expired => s.WizardCertificateExpired,
                _ => s.WizardCertificateNotTrusted,
            };
        }
    }

    /// <summary>The person asked for the certificate's details.</summary>
    public bool CertificateDetailsShown
    {
        get => _certificateDetailsShown;
        private set
        {
            if (SetProperty(ref _certificateDetailsShown, value))
            {
                OnPropertyChanged(nameof(CertificateDetailsButtonText));
                OnPropertyChanged(nameof(CertificateDetailsVisible));
            }
        }
    }

    /// <summary>The details are drawn: asked for, at the certificate step.</summary>
    public bool CertificateDetailsVisible => _certificateDetailsShown && _step == WizardStep.CertificateNotTrusted;

    public string CertificateDetailsButtonText =>
        _certificateDetailsShown ? _strings().WizardCertificateHideDetails : _strings().WizardCertificateShowDetails;

    /// <summary>Whom the certificate names, who issued it, its dates and its SHA-256 fingerprint, one per line.</summary>
    public string CertificateDetailsText
    {
        get
        {
            if (_shownCertificate is not { } shown)
            {
                return "";
            }
            var s = _strings();
            var lines = new List<string>();
            if (_serverUrl is { } server)
            {
                lines.Add(s.WizardCertificateServer(server.Authority));
            }
            lines.Add(s.WizardCertificateIssuedTo(shown.Subject));
            lines.Add(s.WizardCertificateIssuedBy(shown.Issuer));
            lines.Add(s.WizardCertificateValid(shown.NotBefore.LocalDateTime, shown.NotAfter.LocalDateTime));
            lines.Add(s.WizardCertificateFingerprint(shown.Fingerprint));
            if (shown.AuthorityFingerprint != shown.Fingerprint)
            {
                // What the click trusts is the authority that issued it, which may issue other certificates for this server.
                lines.Add(s.WizardCertificateTrusts(shown.AuthoritySubject));
                lines.Add(s.WizardCertificateFingerprint(shown.AuthorityFingerprint));
            }
            return string.Join("\n", lines);
        }
    }

    /// <summary>The server being connected (the address as kept: no query, no fragment).</summary>
    public Uri? ServerUrl { get => _serverUrl; private set => SetProperty(ref _serverUrl, value); }

    /// <summary>The code to show (<see cref="WizardStep.PairCode"/>). Show it, never log it.</summary>
    public string? UserCode { get => _userCode; private set => SetProperty(ref _userCode, value); }

    /// <summary>The console page with the code filled in.</summary>
    public Uri? PairingPage { get => _pairingPage; private set => SetProperty(ref _pairingPage, value); }

    /// <summary>How long the code is still valid; ticks each second.</summary>
    public TimeSpan TimeLeft { get => _timeLeft; private set => SetProperty(ref _timeLeft, value); }

    /// <summary>The server could not be reached for a moment; the wait goes on by itself (the "retrying" banner).</summary>
    public bool IsRetrying { get => _isRetrying; private set => SetProperty(ref _isRetrying, value); }

    public StartFailure? StartFailure { get => _startFailure; private set => SetProperty(ref _startFailure, value); }

    /// <summary>After a rate limit: when a new try is allowed.</summary>
    public DateTimeOffset? RetryAt { get => _retryAt; private set => SetProperty(ref _retryAt, value); }

    /// <summary>Who signed in ("Signed in as …").</summary>
    public SignedInUser? Person { get => _person; private set => SetProperty(ref _person, value); }

    /// <summary>Each agent's sign-in.</summary>
    public IReadOnlyList<AgentSignIn> Agents { get => _agents; private set => SetProperty(ref _agents, value); }

    public bool PasswordFallback => _options.PasswordFallback;

    /// <summary>The e-mail for the password sign-in. The password itself is never a property.</summary>
    public string Email { get => _email; set => SetProperty(ref _email, value ?? ""); }

    public PasswordFailure? PasswordFailure { get => _passwordFailure; private set => SetProperty(ref _passwordFailure, value); }

    // Path B.

    /// <summary>The consent box; starts unticked.</summary>
    public bool Accepted
    {
        get => _accepted;
        set
        {
            if (SetProperty(ref _accepted, value))
            {
                Notify(AcceptCommand);
            }
        }
    }

    /// <summary>Consent to search this computer for model servers; without it only a preset or an address.</summary>
    public bool SearchConsent { get => _searchConsent; set => SetProperty(ref _searchConsent, value); }

    public bool CanSearchThisComputer => _options.CanSearchThisComputer;

    /// <summary>The model servers the search found here (what the policy allows).</summary>
    public IReadOnlyList<LocalEndpoint> Found { get => _found; private set => SetProperty(ref _found, value); }

    /// <summary>The presets the policy allows.</summary>
    public IReadOnlyList<EndpointPreset> Presets { get; }

    public EndpointPreset? SelectedPreset { get => _selectedPreset; private set => SetProperty(ref _selectedPreset, value); }

    public string EndpointAddressText
    {
        get => _endpointAddressText;
        set
        {
            if (SetProperty(ref _endpointAddressText, value ?? ""))
            {
                AddressError = AddressProblem.None;
            }
        }
    }

    /// <summary>The endpoint needs a key (from the preset; the person may set it for an address of their own).</summary>
    public bool NeedsKey { get => _needsKey; set => SetProperty(ref _needsKey, value); }

    /// <summary>A key is in the key store for this endpoint. The key itself never is a property.</summary>
    public bool KeySet { get => _keySet; private set => SetProperty(ref _keySet, value); }

    /// <summary>Why the endpoint is unusable (<see cref="WizardStep.OwnFailed"/>).</summary>
    public EndpointProblem? Problem { get => _problem; private set => SetProperty(ref _problem, value); }

    /// <summary>The check's report.</summary>
    public EndpointReport? Report { get => _report; private set => SetProperty(ref _report, value); }

    public IReadOnlyList<string> Models { get => _models; private set => SetProperty(ref _models, value); }

    public string? SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (SetProperty(ref _selectedModel, value))
            {
                Notify(ContinueCommand);
            }
        }
    }

    // Settings.

    /// <summary>Sign-out also deletes the chats kept on this computer; starts unticked.</summary>
    public bool DeleteLocalChats { get => _deleteLocalChats; set => SetProperty(ref _deleteLocalChats, value); }

    // ---- Texts (UiStrings, five languages) ----

    /// <summary>The texts; a skin binds the fixed ones (<c>Strings.WizardServerTitle</c>) and the computed ones below.</summary>
    public UiStrings Strings => _strings();

    /// <summary>
    /// The app's language changed: every text the wizard shows (the fixed ones of <see cref="Strings"/> and the computed ones:
    /// the address error, the failures, the problem, the waiting line, the result lines, the connection line) is read from the
    /// texts of <paramref name="language"/> from now on, and the skin is told. The step, the typed values, the check result
    /// and everything else stay as they are. Call on the UI thread.
    /// </summary>
    /// <param name="language">The new language (de-AT finds German, as <see cref="UiStrings.For"/> says).</param>
    public void Retext(System.Globalization.CultureInfo language)
    {
        if (language is null)
        {
            throw new ArgumentNullException(nameof(language));
        }
        Retext(UiStrings.For(language));
    }

    /// <summary>As <see cref="Retext(System.Globalization.CultureInfo)"/>, with texts the host made (its own resources, its own words).</summary>
    /// <param name="strings">The texts of the new language.</param>
    public void Retext(UiStrings strings)
    {
        if (strings is null)
        {
            throw new ArgumentNullException(nameof(strings));
        }
        _strings = () => strings;
        OnPropertyChanged(nameof(Strings));
        OnPropertyChanged(nameof(AddressErrorText));
        OnPropertyChanged(nameof(StartFailureText));
        OnPropertyChanged(nameof(PasswordFailureText));
        OnPropertyChanged(nameof(ProblemText));
        OnPropertyChanged(nameof(WaitingText));
        OnPropertyChanged(nameof(SignedInText));
        OnPropertyChanged(nameof(ResultLines));
        OnPropertyChanged(nameof(ConnectedText));
        OnPropertyChanged(nameof(CertificateText));
        OnPropertyChanged(nameof(CertificateDetailsButtonText));
        OnPropertyChanged(nameof(CertificateDetailsText));
    }

    /// <summary>Why the typed address was not taken, for the step showing it; null when it was.</summary>
    public string? AddressErrorText => _addressError switch
    {
        AddressProblem.None => null,
        AddressProblem.Invalid => _step == WizardStep.ServerAddress ? Strings.WizardServerAddressInvalid : Strings.WizardEndpointAddressInvalid,
        AddressProblem.HttpsRequired => _step == WizardStep.ServerAddress ? Strings.WizardServerHttpsRequired : Strings.WizardEndpointHttpsRequired,
        AddressProblem.NotAllowed => Strings.WizardAddressNotAllowed,
        AddressProblem.PlainHttpForbidden => Strings.WizardAddressPlainHttpForbidden,
        _ => Strings.WizardAddressKeyNeedsHttps,
    };

    public string? StartFailureText => _startFailure is { } failure ? Strings.WizardStartFailure(failure) : null;

    public string? PasswordFailureText => _passwordFailure is { } failure ? Strings.WizardPasswordFailure(failure) : null;

    /// <summary>Why the endpoint is unusable, in plain words.</summary>
    public string? ProblemText => _problem is { } problem ? Strings.WizardProblem(problem) : null;

    /// <summary>"Waiting for your approval… The code expires in 9:41." (or the retrying line) while the code shows.</summary>
    public string? WaitingText => _step != WizardStep.PairCode ? null
        : _isRetrying ? Strings.WizardWaitingRetry(_timeLeft) : Strings.WizardWaiting(_timeLeft);

    /// <summary>
    /// The own-AI terms' line on the time-stamp request, under the data-flow line (sdk 0.3.1-rc.4; compliance's text of 21 Nov): what goes
    /// to DigiCert's time-stamp service, or to the one the policy names (its host only); null, and no line, when the app does not time-stamp
    /// (<see cref="WizardOptions.TimeStamps"/>) or the policy's <c>timestamping</c> is off.
    /// </summary>
    public string? TimestampText => !_options.TimeStamps ? null : _options.Policy.Timestamping.Mode switch
    {
        TimestampingMode.Off => null,
        TimestampingMode.OwnServer when _options.Policy.Timestamping.Server is { } own => Strings.WizardOwnTimestampOther(own.IdnHost),
        _ => Strings.WizardOwnTimestamp,
    };

    /// <summary>"Signed in as Ana." for the moment after the approval.</summary>
    public string SignedInText => _person is { } person
        ? Strings.WizardSignedInAs(string.IsNullOrWhiteSpace(person.DisplayName) ? person.Email : person.DisplayName!)
        : Strings.WizardSignedIn;

    /// <summary>
    /// What the check found, in plain words (F15 step 4): that it works, what limits it (chat only, the context, the
    /// key unencrypted on this computer, ...), and whether the connection watermarks text.
    /// </summary>
    public IReadOnlyList<string> ResultLines
    {
        get
        {
            if (_report is not { Usable: true } report)
            {
                return Array.Empty<string>();
            }
            var lines = new List<string> { Strings.WizardOwnWorks };
            lines.AddRange(report.Problems.Where(p => !Blocking.Contains(p) && p != EndpointProblem.Failed).Distinct().Select(Strings.WizardProblem));
            lines.Add(Strings.WizardWatermark(report.Watermark.Status));
            if (report.Watermark.Confirmed == true)
            {
                lines.Add(Strings.WizardWatermarkConfirmed);
            }
            return lines;
        }
    }

    /// <summary>Settings' line for the connection the app has now.</summary>
    public string? ConnectedText => _options.Current switch
    {
        { Mode: ConnectionMode.Server, Server: { } server } => Strings.WizardConnectedServer(server.AbsoluteUri),
        { Mode: ConnectionMode.Endpoint, Endpoint: { } endpoint } => Strings.WizardConnectedEndpoint(endpoint.BaseUrl.AbsoluteUri),
        _ => null,
    };

    /// <summary>The computed texts follow what they are made of.</summary>
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(Step):
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(AddressErrorText)));
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(WaitingText)));
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(CertificateDetailsVisible)));
                break;
            case nameof(AddressError):
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(AddressErrorText)));
                break;
            case nameof(StartFailure):
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(StartFailureText)));
                break;
            case nameof(PasswordFailure):
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(PasswordFailureText)));
                break;
            case nameof(Problem):
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(ProblemText)));
                break;
            case nameof(TimeLeft):
            case nameof(IsRetrying):
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(WaitingText)));
                break;
            case nameof(Person):
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(SignedInText)));
                break;
            case nameof(Report):
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(ResultLines)));
                break;
        }
    }

    // ---- Commands ----

    public IRelayCommand ChooseServerCommand { get; }
    public IRelayCommand ChooseOwnAiCommand { get; }
    public IRelayCommand ChooseDemoCommand { get; }
    public IRelayCommand CloseCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand BackCommand { get; }
    public IAsyncRelayCommand SubmitServerCommand { get; }
    public IRelayCommand ChangeServerCommand { get; }

    /// <summary>"Trust this server" (<see cref="CanTrustCertificate"/>).</summary>
    public IAsyncRelayCommand TrustServerCommand { get; }

    /// <summary>"Show details" / "Hide details" at the certificate step.</summary>
    public IRelayCommand ToggleCertificateDetailsCommand { get; }
    public IAsyncRelayCommand RetryCommand { get; }
    public IAsyncRelayCommand NewCodeCommand { get; }
    public IRelayCommand UsePasswordCommand { get; }
    public IAsyncRelayCommand BackToCodeCommand { get; }

    /// <summary>The password sign-in; the parameter is the password from the skin's secure input, passed once and kept nowhere.</summary>
    public IAsyncRelayCommand<string> SignInWithPasswordCommand { get; }

    public IRelayCommand OpenPairingPageCommand { get; }
    public IRelayCommand CopyCodeCommand { get; }
    public IAsyncRelayCommand AcceptCommand { get; }
    public IRelayCommand ServerModeInsteadCommand { get; }
    public IRelayCommand<EndpointPreset> SelectPresetCommand { get; }
    public IRelayCommand<LocalEndpoint> SelectFoundCommand { get; }
    public IAsyncRelayCommand UseEndpointCommand { get; }
    public IAsyncRelayCommand ConfirmPlainHttpCommand { get; }

    /// <summary>The key; the parameter is the key from the skin's secure input, handed to the key store at once.</summary>
    public IAsyncRelayCommand<string> SubmitKeyCommand { get; }

    public IRelayCommand EnterKeyCommand { get; }
    public IRelayCommand ShowHelpCommand { get; }
    public IAsyncRelayCommand ContinueCommand { get; }
    public IRelayCommand ConnectOrganisationCommand { get; }
    public IRelayCommand ChangeEndpointCommand { get; }
    public IRelayCommand SignOutCommand { get; }
    public IAsyncRelayCommand ConfirmSignOutCommand { get; }

    // ---- Entry ----

    /// <summary>Starts the wizard as <see cref="WizardOptions.Entry"/> says. Once per view model.</summary>
    public Task StartAsync()
    {
        if (_started)
        {
            throw new InvalidOperationException("A wizard runs once; make a new one.");
        }
        _started = true;
        switch (_options.Entry)
        {
            case WizardEntry.Settings:
                Go(WizardStep.Settings);
                return Task.CompletedTask;
            case WizardEntry.ServerKnown:
            case WizardEntry.ReSignIn:
                SignInEnded = _options.Entry == WizardEntry.ReSignIn;
                if ((_options.Policy.Server ?? _options.Server) is not { } known || !_options.OffersServer)
                {
                    OpenServerAddress();
                    return Task.CompletedTask;
                }
                ServerUrl = known;
                _serverAddressText = known.AbsoluteUri;
                OnPropertyChanged(nameof(ServerAddressText));
                return GuardAsync(StartPairingAsync);
            default:
                return GuardAsync(FirstRunAsync);
        }
    }

    private async Task FirstRunAsync()
    {
        var run = NewRun();
        switch (await RunStepsAsync(WizardPoint.BeforeChoice, new WizardStepContext(WizardPoint.BeforeChoice), WizardStep.BeforeChoice, run))
        {
            case Steps.Stale:
                return;
            case Steps.Stopped:
                Finish(WizardOutcome.Closed);
                return;
        }
        if (_options.Policy.Server is { } named && _options.OffersServer)
        {
            ServerUrl = named; // the policy's server: path A, locked
            await StartPairingAsync();
            return;
        }
        ShowChoice();
    }

    /// <summary>The choice, or straight on when only one path is offered and allowed.</summary>
    private void ShowChoice()
    {
        var paths = (CanChooseServer ? 1 : 0) + (CanChooseOwnAi ? 1 : 0);
        if (CanChooseDemo || paths != 1)
        {
            Go(WizardStep.Choose);
        }
        else if (CanChooseServer)
        {
            OpenServerAddress();
        }
        else
        {
            OpenOwnAccept();
        }
    }

    /// <summary>Back to where the wizard began: Settings, or the choice.</summary>
    private void BackToStart()
    {
        CancelRun();
        Result = null;
        if (_options.Entry == WizardEntry.Settings)
        {
            Go(WizardStep.Settings);
        }
        else
        {
            ShowChoice();
        }
    }

    // ---- Path A ----

    private void OpenServerAddress()
    {
        CancelRun();
        AddressError = AddressProblem.None;
        AppStepRefused = false;
        Go(WizardStep.ServerAddress);
    }

    private async Task SubmitServerAsync()
    {
        var server = ParseServer(_serverAddressText, out var problem);
        if (server is null)
        {
            AddressError = problem;
            return;
        }
        AddressError = AddressProblem.None;
        AppStepRefused = false;
        ServerUrl = server;
        var run = NewRun();
        switch (await RunStepsAsync(WizardPoint.BeforeServerCheck, new WizardStepContext(WizardPoint.BeforeServerCheck, server),
            WizardStep.AppPrecondition, run))
        {
            case Steps.Stale:
                return;
            case Steps.Stopped:
                Go(WizardStep.ServerAddress); // the app's step refused (a permission)
                return;
        }
        await CheckServerAsync(run);
    }

    /// <summary>
    /// The address rule (I15 §2): the scheme, host, port and path are kept, the query and fragment dropped; no scheme means
    /// https; https, or http to this machine, or the http server a machine policy names; no user name in it.
    /// </summary>
    internal Uri? ParseServer(string text, out AddressProblem problem)
    {
        problem = AddressProblem.Invalid;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }
        if (!trimmed.Contains("://"))
        {
            trimmed = "https://" + trimmed;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.UserInfo.Length > 0 || uri.Host.Length == 0)
        {
            return null;
        }
        var kept = new UriBuilder(uri) { Query = "", Fragment = "" }.Uri;
        if (kept.Scheme == Uri.UriSchemeHttp && !kept.IsLoopback && !IsPolicyServer(kept))
        {
            problem = AddressProblem.HttpsRequired;
            return null;
        }
        problem = AddressProblem.None;
        return kept;
    }

    private bool IsPolicyServer(Uri server) =>
        _options.Policy.Server is { } named && string.Equals(named.GetLeftPart(UriPartial.Path).TrimEnd('/'),
            server.GetLeftPart(UriPartial.Path).TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private async Task CheckServerAsync(CancellationTokenSource run, Trusting? trusting = null)
    {
        Go(WizardStep.Checking);
        try
        {
            await _server!.CheckAsync(_serverUrl!, run.Token).ConfigureAwait(false);
            await ToUi();
            if (!IsCurrent(run))
            {
                return;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !run.IsCancellationRequested)
        {
            trusting?.Undo(); // before the step's texts are read
            await ToUi();
            if (!IsCurrent(run))
            {
                return;
            }
            switch (e)
            {
                case ServerCertificateException certificate:
                    ShowCertificate(certificate);
                    Go(WizardStep.CertificateNotTrusted);
                    break;
                case FadenstackUnreachableException:
                case OperationCanceledException:
                    Go(WizardStep.Unreachable);
                    break;
                case FadenstackHttpsRequiredException:
                    AddressError = AddressProblem.HttpsRequired;
                    Go(WizardStep.ServerAddress);
                    break;
                default:
                    Go(WizardStep.NotFadenstack);
                    break;
            }
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (trusting is not null)
        {
            // The check passed with the authority: the app keeps it now, before the server and the pairing.
            if (!await StoreAsync(ct => ((IServerCertificateStore)_store).SaveServerCertificateAsync(trusting.Server, trusting.Authority, ct), run))
            {
                trusting.Undo();
                if (IsCurrent(run))
                {
                    Go(WizardStep.CertificateNotTrusted);
                }
                return;
            }
            trusting.Keep();
        }
        Go(WizardStep.ServerAccepted);
        if (!await StoreAsync(ct => _store.SaveServerAsync(_serverUrl!, ct), run))
        {
            if (IsCurrent(run))
            {
                Go(WizardStep.ServerAddress);
            }
            return;
        }
        if (_options.RestartsOnNewServer)
        {
            Finish(WizardOutcome.RestartOnServer); // the app starts again on it, as ServerKnown
            return;
        }
        await StartPairingAsync();
    }

    private async Task StartPairingAsync()
    {
        var run = NewRun();
        ClearPairing();
        StartFailure = null;
        RetryAt = null;
        Go(WizardStep.PairStarting);
        PairingTicket ticket;
        try
        {
            ticket = await _server!.StartAsync(_serverUrl!, run.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !run.IsCancellationRequested)
        {
            await ToUi();
            if (IsCurrent(run))
            {
                StartFailed(e);
            }
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        await ToUi();
        if (!IsCurrent(run))
        {
            return;
        }
        _ticket = ticket;
        UserCode = ticket.UserCode;
        PairingPage = ticket.VerificationUriComplete;
        UpdateTimeLeft();
        Go(WizardStep.PairCode);
        ScheduleTick(run);
        await WaitForApprovalAsync(ticket, run);
    }

    private void StartFailed(Exception e)
    {
        if (e is FadenstackPairingUnsupportedException)
        {
            Go(WizardStep.ServerTooOld);
            return;
        }
        StartFailure = e switch
        {
            FadenstackRateLimitedException => Wizard.StartFailure.RateLimited,
            FadenstackPairingPageElsewhereException => Wizard.StartFailure.PageElsewhere,
            ServerCertificateException => Wizard.StartFailure.CertificateNotTrusted,
            FadenstackUnreachableException or OperationCanceledException => Wizard.StartFailure.Unreachable,
            _ => Wizard.StartFailure.ServerError,
        };
        if (e is FadenstackRateLimitedException limited)
        {
            // The rate limit happens only here: the poll's slow_down is handled silently in the SDK.
            var wait = limited.RetryAfter is { } after && after > TimeSpan.Zero ? after : DefaultRetryAfter;
            RetryAt = _clock.Now + wait;
            _retryTimer?.Dispose();
            _retryTimer = _clock.After(wait, () => Notify(RetryCommand));
        }
        Go(WizardStep.StartFailed);
    }

    private async Task WaitForApprovalAsync(PairingTicket ticket, CancellationTokenSource run)
    {
        PairingApproval approval;
        try
        {
            approval = await _server!.WaitAsync(ticket, new Callback<bool>(retrying => _dispatcher.Post(() =>
            {
                if (IsCurrent(run))
                {
                    IsRetrying = retrying;
                }
            })), run.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !run.IsCancellationRequested)
        {
            await ToUi();
            if (!IsCurrent(run))
            {
                return;
            }
            StopTimer();
            IsRetrying = false;
            Go(e switch
            {
                FadenstackPairingDeniedException => WizardStep.Denied,
                FadenstackPairingExpiredException => WizardStep.Expired,
                _ => WizardStep.PairFailed,
            });
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        await ToUi();
        if (!IsCurrent(run))
        {
            return;
        }
        StopTimer();
        IsRetrying = false;
        Person = approval.Person;
        Go(WizardStep.Approved);
        await RedeemAsync(ticket, approval, run);
    }

    /// <summary>Collects the pairing's other agents (one approval for all, sdk/47), then signed in or no access.</summary>
    private async Task RedeemAsync(PairingTicket ticket, PairingApproval approval, CancellationTokenSource run)
    {
        Go(WizardStep.Redeeming);
        var agents = approval.Agents.ToList();
        foreach (var agent in ticket.Agents.Where(a => !agents.Any(s => string.Equals(s.Agent, a, StringComparison.OrdinalIgnoreCase))))
        {
            if (run.IsCancellationRequested)
            {
                return; // cancelled: no more requests for the agents left
            }
            try
            {
                agents.Add(await _server!.RedeemAsync(ticket, agent, run.Token).ConfigureAwait(false));
            }
            catch (Exception e) when (e is not OperationCanceledException || !run.IsCancellationRequested)
            {
                await ToUi();
                if (IsCurrent(run))
                {
                    Go(WizardStep.PairFailed);
                }
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
        await ToUi();
        if (IsCurrent(run))
        {
            SignedInOrNoAccess(approval.Person, agents, run);
        }
    }

    private void SignedInOrNoAccess(SignedInUser? person, IReadOnlyList<AgentSignIn> agents, CancellationTokenSource run)
    {
        Person = person;
        Agents = agents;
        var main = _options.Agents.FirstOrDefault() ?? agents.FirstOrDefault()?.Agent;
        var required = _options.RequiredAgents.Count > 0 ? _options.RequiredAgents : main is null ? Array.Empty<string>() : [main];
        if (required.Any(r => !agents.Any(a => a.Access == AgentAccess.Approved && string.Equals(a.Agent, r, StringComparison.OrdinalIgnoreCase))))
        {
            Go(WizardStep.NoAccess);
            return;
        }
        Result = new ConnectionResult { Mode = ConnectionMode.Server, Server = _serverUrl, Person = person, Agents = agents };
        Go(WizardStep.SignedIn);
        // "Signed in as …" for a moment, then the app's steps and the result.
        _timer = _clock.After(_options.SignedInPause, () =>
        {
            if (IsCurrent(run) && Is(WizardStep.SignedIn))
            {
                _ = GuardAsync(() => AfterConnectAsync(run));
            }
        });
    }

    private void UsePassword()
    {
        CancelRun();
        ClearPairing();
        PasswordFailure = null;
        Go(WizardStep.Password);
    }

    private async Task SignInWithPasswordAsync(string? password)
    {
        if (string.IsNullOrWhiteSpace(_email) || string.IsNullOrEmpty(password))
        {
            return;
        }
        var run = NewRun();
        SetPasswordBusy(true);
        PairingApproval approval;
        try
        {
            approval = await _server!.SignInWithPasswordAsync(_serverUrl!, _email.Trim(), password!, run.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !run.IsCancellationRequested)
        {
            await ToUi();
            if (!IsCurrent(run))
            {
                return;
            }
            SetPasswordBusy(false);
            PasswordFailure = e switch
            {
                FadenstackBadCredentialsException => Wizard.PasswordFailure.BadCredentials,
                FadenstackHttpsRequiredException => Wizard.PasswordFailure.HttpsRequired,
                ServerCertificateException => Wizard.PasswordFailure.CertificateNotTrusted,
                FadenstackUnreachableException or OperationCanceledException => Wizard.PasswordFailure.Unreachable,
                FadenstackApiException { Code: "not_fadenstack" or "redirect" } => Wizard.PasswordFailure.NotFadenstack,
                _ => Wizard.PasswordFailure.Other,
            };
            Go(WizardStep.PasswordError);
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        await ToUi();
        if (!IsCurrent(run))
        {
            return;
        }
        SetPasswordBusy(false);
        SignedInOrNoAccess(approval.Person, approval.Agents, run);
    }

    private void SetPasswordBusy(bool busy)
    {
        _passwordBusy = busy;
        OnPropertyChanged(nameof(IsBusy));
        Refresh();
    }

    /// <summary>Keeps what the check said about the certificate, for the certificate step.</summary>
    private void ShowCertificate(ServerCertificateException refusal)
    {
        _certificateProblem = refusal.Problem;
        _shownCertificate = refusal.Certificate;
        CertificateDetailsShown = false;
        OnPropertyChanged(nameof(CertificateProblem));
        OnPropertyChanged(nameof(ShownCertificate));
        OnPropertyChanged(nameof(CanTrustCertificate));
        OnPropertyChanged(nameof(CertificateChanged));
        OnPropertyChanged(nameof(CertificateText));
        OnPropertyChanged(nameof(CertificateDetailsText));
    }

    /// <summary>
    /// "Trust this server": the app keeps the authority for this server first (when it cannot, the step stays, to try again),
    /// then the sign-in uses it and the check runs again. Nothing goes into the system's certificate store.
    /// </summary>
    private async Task TrustServerAsync()
    {
        if (!CanTrustCertificate || _shownCertificate is not { } shown || _serverUrl is not { } server)
        {
            return;
        }
        var run = NewRun();
        var trusting = new Trusting((IServerCertificateTrust)_server!, server, shown.Authority);
        try
        {
            await CheckServerAsync(run, trusting);
        }
        finally
        {
            trusting.Undo(); // nothing once the app kept it
        }
    }

    /// <summary>
    /// An authority being tried for a server: the check runs with it first, the app keeps it after, and the sign-in forgets it
    /// again if either fails or the run ends.
    /// </summary>
    private sealed class Trusting
    {
        private readonly IServerCertificateTrust _sign;
        private readonly byte[]? _before;
        private bool _settled;

        public Trusting(IServerCertificateTrust sign, Uri server, byte[] authority)
        {
            _sign = sign;
            Server = server;
            Authority = authority;
            _before = sign.TrustedCertificateFor(server);
            sign.Trust(server, authority);
        }

        public Uri Server { get; }

        public byte[] Authority { get; }

        /// <summary>The app kept it: it stays.</summary>
        public void Keep() => _settled = true;

        /// <summary>The sign-in uses what it used before, unless something newer took the place of this trust meanwhile.</summary>
        public void Undo()
        {
            if (_settled)
            {
                return;
            }
            _settled = true;
            if (_sign.TrustedCertificateFor(Server) is { } now && System.Linq.Enumerable.SequenceEqual(now, Authority))
            {
                _sign.Trust(Server, _before);
            }
        }
    }

    private void ChangeServer()
    {
        CancelRun();
        ClearPairing();
        OpenServerAddress();
    }

    private void ClearPairing()
    {
        StopTimer();
        _ticket = null;
        UserCode = null;
        PairingPage = null;
        TimeLeft = TimeSpan.Zero;
        IsRetrying = false;
    }

    private void ScheduleTick(CancellationTokenSource run)
    {
        StopTimer();
        _timer = _clock.After(Tick, () =>
        {
            if (!IsCurrent(run) || !Is(WizardStep.PairCode))
            {
                return;
            }
            UpdateTimeLeft();
            if (_timeLeft <= TimeSpan.Zero)
            {
                CancelRun(); // the code expired here: the wait stops
                ClearPairing();
                Go(WizardStep.Expired);
                return;
            }
            ScheduleTick(run);
        });
    }

    private void UpdateTimeLeft()
    {
        var left = _ticket is null ? TimeSpan.Zero : _ticket.ExpiresAt - _clock.Now;
        TimeLeft = left < TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Ceiling(left.TotalSeconds));
    }

    // ---- Path B ----

    private void OpenOwnAccept()
    {
        CancelRun();
        Accepted = false;
        SearchConsent = false;
        Go(WizardStep.OwnAccept);
    }

    private async Task AcceptAsync()
    {
        var run = NewRun();
        var record = new AcceptanceRecord(_options.TermsVersion, _clock.Now, _strings().Language, "standalone");
        if (!await StoreAsync(ct => _store.SaveAcceptanceAsync(record, ct), run))
        {
            return; // stays at the acceptance: without its record the person has not accepted
        }
        if (_searchConsent && _options.CanSearchThisComputer)
        {
            Go(WizardStep.OwnSearching);
            IReadOnlyList<LocalEndpoint> found;
            try
            {
                found = await _checker.FindLocalAsync(run.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !run.IsCancellationRequested)
            {
                found = Array.Empty<LocalEndpoint>(); // nothing found is no failure: a preset or an address remains
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await ToUi();
            if (!IsCurrent(run))
            {
                return;
            }
            Found = found.Where(f => _options.Policy.AllowsEndpoint(f.BaseUrl)).ToList();
        }
        OpenPick();
    }

    private void OpenPick()
    {
        CancelRun();
        AddressError = AddressProblem.None;
        AppStepRefused = false;
        Go(WizardStep.OwnPick);
    }

    private void SelectPreset(EndpointPreset? preset)
    {
        if (preset is null)
        {
            return;
        }
        SelectedPreset = preset;
        EndpointAddressText = preset.BaseUrl?.AbsoluteUri ?? "";
        NeedsKey = preset.NeedsKey;
    }

    private void SelectFound(LocalEndpoint? found)
    {
        if (found is null)
        {
            return;
        }
        SelectedPreset = found.Preset;
        EndpointAddressText = found.BaseUrl.AbsoluteUri;
        NeedsKey = false;
    }

    private async Task UseEndpointAsync()
    {
        var url = ParseEndpoint(_endpointAddressText);
        if (url is null)
        {
            AddressError = AddressProblem.Invalid;
            return;
        }
        if (!_options.Policy.AllowsEndpoint(url))
        {
            AddressError = AddressProblem.NotAllowed;
            return;
        }
        var run = NewRun();
        var lan = false;
        if (url.Scheme == Uri.UriSchemeHttp)
        {
            EndpointPlace place;
            try
            {
                place = await _checker.PlaceOfAsync(url, run.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                place = EndpointPlace.Internet; // where it points cannot be told: plain http is refused
            }
            await ToUi();
            if (!IsCurrent(run))
            {
                return;
            }
            var forbidden = _options.Policy.PlainHttp == PolicyAccess.Forbidden;
            switch (place)
            {
                case EndpointPlace.ThisComputer when _needsKey && forbidden:
                    AddressError = AddressProblem.PlainHttpForbidden; // the policy forbids a key unencrypted, even here
                    return;
                case EndpointPlace.ThisComputer:
                    break; // a key may go: the check says "unencrypted on this computer" (owner, 14 Nov)
                case EndpointPlace.LocalNetwork when forbidden:
                    AddressError = AddressProblem.PlainHttpForbidden;
                    return;
                case EndpointPlace.LocalNetwork when _needsKey:
                    AddressError = AddressProblem.KeyNeedsHttps; // never a key over plain http to the network (D3)
                    return;
                case EndpointPlace.LocalNetwork:
                    lan = true;
                    break;
                default:
                    AddressError = AddressProblem.HttpsRequired;
                    return;
            }
        }
        _pending = new ModelEndpoint
        {
            BaseUrl = url, Dialect = _selectedPreset?.Dialect ?? EndpointDialect.OpenAICompatible, AllowPlainHttpInLan = lan,
            TrustedCaCertificate = _options.TrustedCaCertificate, // the app's CA, never one the person picks here (F15)
        };
        _keyProvider = null;
        KeySet = false;
        _modelChosen = false;
        if (lan)
        {
            Go(WizardStep.OwnPlainHttp); // the person confirms; no key
            return;
        }
        if (_needsKey)
        {
            Go(WizardStep.OwnKey);
            return;
        }
        await RunCheckAsync();
    }

    private static Uri? ParseEndpoint(string text)
    {
        var trimmed = (text ?? "").Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && uri.UserInfo.Length == 0 && uri.Host.Length > 0
            ? new UriBuilder(uri) { Query = "", Fragment = "" }.Uri
            : null;
    }

    private async Task SubmitKeyAsync(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || _pending is null)
        {
            return;
        }
        var run = NewRun();
        ITokenProvider? provider = null;
        var pending = _pending;
        if (!await StoreAsync(async ct => provider = await _keys!.SaveAsync(pending.BaseUrl, key!.Trim(), ct).ConfigureAwait(false), run))
        {
            return; // stays at the key, with StoreFailed when the key store failed
        }
        _keyProvider = provider;
        KeySet = true;
        await RunCheckAsync();
    }

    private async Task RunCheckAsync()
    {
        if (_pending is null)
        {
            return;
        }
        var run = NewRun();
        var endpoint = _pending with { Key = _keyProvider };
        AppStepRefused = false;
        // Every way into a check passes the app's step first, inside the gesture that pressed "Check" (Chrome's permission).
        switch (await RunStepsAsync(WizardPoint.BeforeEndpointCheck,
            new WizardStepContext(WizardPoint.BeforeEndpointCheck, Endpoint: endpoint), WizardStep.BeforeCheck, run))
        {
            case Steps.Stale:
                return;
            case Steps.Stopped:
                AddressError = AddressProblem.None;
                Go(WizardStep.OwnPick);
                return;
        }
        await CheckEndpointAsync(endpoint, run);
    }

    /// <summary>
    /// The check itself. With no model named it lists the models and sends nothing to any of them (F3): one model is taken and
    /// checked at once, several go to the pick, and the picked model's check (chat, tools, a picture, the context) comes after.
    /// </summary>
    private async Task CheckEndpointAsync(ModelEndpoint endpoint, CancellationTokenSource run)
    {
        Go(WizardStep.OwnChecking);
        EndpointReport report;
        try
        {
            // The check of the model the person picked also looks at pictures (F2): one small request.
            report = await _checker.CheckAsync(endpoint, run.Token, new EndpointCheckOptions { ProbeVision = true }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !run.IsCancellationRequested)
        {
            await ToUi();
            if (IsCurrent(run))
            {
                Problem = EndpointProblem.Failed;
                Go(WizardStep.OwnFailed);
            }
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        await ToUi();
        if (!IsCurrent(run))
        {
            return;
        }
        Report = report;
        if (string.IsNullOrEmpty(endpoint.Model) && string.IsNullOrEmpty(report.Model) && report.Reachable && report.KeyAccepted != false
            && report.Models.Count > 0)
        {
            Problem = null;
            Models = report.Models;
            if (report.Models.Count == 1)
            {
                // One model: it is taken (the model step is skipped) and checked at once.
                var only = report.Models[0];
                _pending = _pending! with { Model = only };
                SelectedModel = only;
                await CheckEndpointAsync(endpoint with { Model = only }, run);
                return;
            }
            SelectedModel = null;
            Go(WizardStep.OwnModel); // several: the person picks, then the picked model is checked
            return;
        }
        if (!report.Usable)
        {
            Problem = Blocking.FirstOrDefault(report.Problems.Contains) is var first && report.Problems.Contains(first)
                ? first : EndpointProblem.Failed;
            Go(WizardStep.OwnFailed);
            return;
        }
        Problem = null;
        Models = report.Models.Count > 0 ? report.Models : string.IsNullOrEmpty(report.Model) ? Array.Empty<string>() : [report.Model];
        _pending = _pending! with { Model = report.Model };
        SelectedModel = report.Model;
        Go(WizardStep.OwnResult);
    }

    private async Task ContinueAsync()
    {
        if (Is(WizardStep.OwnResult))
        {
            if (_modelChosen || _models.Count <= 1)
            {
                await FinishEndpointAsync();
                return;
            }
            Go(WizardStep.OwnModel);
            return;
        }
        if (!Is(WizardStep.OwnModel) || string.IsNullOrEmpty(_selectedModel) || _pending is null)
        {
            return;
        }
        _modelChosen = true;
        if (string.Equals(_selectedModel, _report?.Model, StringComparison.Ordinal))
        {
            await FinishEndpointAsync();
            return;
        }
        // Another model than the one checked: the check runs again for it (tools and context differ by model).
        _pending = _pending with { Model = _selectedModel! };
        await RunCheckAsync();
    }

    private async Task FinishEndpointAsync()
    {
        var run = NewRun();
        Result = new ConnectionResult
        {
            Mode = ConnectionMode.Endpoint,
            Endpoint = _pending! with { Key = _keyProvider },
            Report = _report,
            PresetId = _selectedPreset?.Id,
        };
        Go(WizardStep.OwnDone);
        await AfterConnectAsync(run);
    }

    // ---- Both paths ----

    private async Task AfterConnectAsync(CancellationTokenSource run)
    {
        var result = _result!;
        switch (await RunStepsAsync(WizardPoint.AfterConnect, new WizardStepContext(WizardPoint.AfterConnect, result.Server,
            result.Endpoint, result), WizardStep.AfterConnect, run))
        {
            case Steps.Stale:
                return;
            case Steps.Stopped:
                BackToStart(); // the connection is not used
                return;
        }
        if (!await StoreAsync(ct => _store.SaveAsync(result, ct), run))
        {
            if (IsCurrent(run))
            {
                BackToStart(); // not kept, so not connected (the server's tokens are in the token store already)
                StoreFailed = true;
            }
            return;
        }
        Finish(WizardOutcome.Connected);
    }

    private async Task ConfirmSignOutAsync()
    {
        var run = NewRun();
        var endpoint = _options.Current is { Mode: ConnectionMode.Endpoint, Endpoint: { } e } ? e : null;
        if (await StoreAsync(async ct =>
            {
                await _store.SignOutAsync(_deleteLocalChats, ct).ConfigureAwait(false);
                if (endpoint is not null && _keys is not null)
                {
                    await _keys.RemoveAsync(endpoint.BaseUrl, ct).ConfigureAwait(false);
                }
            }, run))
        {
            Finish(WizardOutcome.SignedOut);
        }
        // Otherwise it stays at the sign-out, with StoreFailed: try again, or cancel.
    }

    /// <summary>
    /// Runs one of the app's store calls; false when it was cancelled or failed. A failure is the app's (its settings could
    /// not be written): <see cref="StoreFailed"/> says so, and the wizard never stays on a busy step for it.
    /// </summary>
    private async Task<bool> StoreAsync(Func<CancellationToken, Task> call, CancellationTokenSource run)
    {
        Exception? failure = null;
        try
        {
            await call(run.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception e)
        {
            failure = e;
        }
        await ToUi();
        if (!IsCurrent(run))
        {
            return false;
        }
        if (failure is not null)
        {
            StoreFailed = true;
            Refresh();
            return false;
        }
        return true;
    }

    private async Task RetryAsync()
    {
        switch (_step)
        {
            case WizardStep.Unreachable:
            case WizardStep.CertificateNotTrusted:
                await CheckServerAsync(NewRun());
                break;
            case WizardStep.StartFailed:
            case WizardStep.PairFailed:
                await StartPairingAsync();
                break;
            case WizardStep.OwnFailed:
            case WizardStep.OwnHelp:
                await RunCheckAsync();
                break;
            case WizardStep.PasswordError:
                PasswordFailure = null;
                Go(WizardStep.Password);
                break;
        }
    }

    private bool CanRetry() => _step switch
    {
        WizardStep.Unreachable or WizardStep.PairFailed or WizardStep.OwnFailed or WizardStep.OwnHelp or WizardStep.PasswordError => true,
        WizardStep.StartFailed => _retryAt is null || _clock.Now >= _retryAt,
        WizardStep.CertificateNotTrusted => _certificateProblem == ServerCertificateProblem.Expired, // a clock put right
        _ => false,
    };

    /// <summary>Stops what runs, one step back: a server step to the address, an endpoint step to the pick.</summary>
    private void Cancel()
    {
        switch (_step)
        {
            case WizardStep.AppPrecondition or WizardStep.Checking or WizardStep.PairStarting or WizardStep.PairCode
                or WizardStep.Redeeming or WizardStep.Approved:
                CancelRun();
                ClearPairing();
                OpenServerAddress();
                break;
            case WizardStep.Password when _passwordBusy:
                CancelRun();
                SetPasswordBusy(false);
                break;
            case WizardStep.OwnSearching or WizardStep.BeforeCheck or WizardStep.OwnChecking:
                OpenPick();
                break;
            case WizardStep.SignOut:
                Go(WizardStep.Settings);
                break;
        }
    }

    private bool CanCancel() => _step is WizardStep.AppPrecondition or WizardStep.Checking or WizardStep.PairStarting
        or WizardStep.PairCode or WizardStep.Redeeming or WizardStep.Approved or WizardStep.OwnSearching or WizardStep.BeforeCheck
        or WizardStep.OwnChecking or WizardStep.SignOut
        || (_step == WizardStep.Password && _passwordBusy);

    private void Back()
    {
        switch (_step)
        {
            case WizardStep.ServerAddress or WizardStep.OwnAccept:
                BackToStart();
                break;
            case WizardStep.OwnPick:
                OpenOwnAccept();
                break;
            case WizardStep.OwnPlainHttp or WizardStep.OwnKey or WizardStep.OwnResult or WizardStep.OwnFailed or WizardStep.OwnHelp:
                OpenPick();
                break;
            case WizardStep.OwnModel:
                if (string.IsNullOrEmpty(_report?.Model))
                {
                    OpenPick(); // the models were listed without a check of any: nothing to show
                }
                else
                {
                    Go(WizardStep.OwnResult);
                }
                break;
        }
    }

    private bool CanGoBack() => _step switch
    {
        WizardStep.ServerAddress or WizardStep.OwnAccept => _options.Entry == WizardEntry.Settings || CanChooseDemo
            || (CanChooseServer && CanChooseOwnAi),
        WizardStep.OwnPick or WizardStep.OwnPlainHttp or WizardStep.OwnKey or WizardStep.OwnResult or WizardStep.OwnFailed
            or WizardStep.OwnHelp or WizardStep.OwnModel => true,
        _ => false,
    };

    private bool CanChangeServer() => !ServerLocked && _step is WizardStep.Unreachable or WizardStep.CertificateNotTrusted
        or WizardStep.NotFadenstack or WizardStep.StartFailed or WizardStep.ServerTooOld or WizardStep.PairCode
        or WizardStep.Denied or WizardStep.Expired or WizardStep.PairFailed or WizardStep.NoAccess;

    // ---- Plumbing ----

    private enum Steps
    {
        Done,
        Stopped,
        Stale,
    }

    /// <summary>Runs the app's steps at <paramref name="point"/>, showing <paramref name="showing"/> while one runs.</summary>
    private async Task<Steps> RunStepsAsync(WizardPoint point, WizardStepContext context, WizardStep showing, CancellationTokenSource run)
    {
        foreach (var step in _options.Steps.Where(s => s.Point == point))
        {
            Go(showing);
            AppStep = step;
            bool ok;
            try
            {
                ok = await step.RunAsync(context, run.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !run.IsCancellationRequested)
            {
                ok = false; // a step that fails stops the flow, as one that says no
            }
            catch (OperationCanceledException)
            {
                ok = false;
            }
            await ToUi();
            if (!IsCurrent(run))
            {
                return Steps.Stale;
            }
            AppStep = null;
            if (!ok)
            {
                AppStepRefused = true;
                return Steps.Stopped;
            }
        }
        return IsCurrent(run) ? Steps.Done : Steps.Stale;
    }

    private void Finish(WizardOutcome outcome)
    {
        CancelRun();
        StopTimer();
        _retryTimer?.Dispose();
        _retryTimer = null;
        AppStep = null;
        Outcome = outcome;
        Go(WizardStep.Finished);
        Completed?.Invoke(this, outcome);
    }

    private void Go(WizardStep step) => Step = step;

    private bool Is(WizardStep step) => _step == step;

    private bool Is(WizardStep a, WizardStep b) => _step == a || _step == b;

    private CancellationTokenSource NewRun()
    {
        CancelRun();
        StoreFailed = false;
        return _run = new CancellationTokenSource();
    }

    /// <summary>Cancels what runs; its answers become stale. The source is not disposed: an answer may still read its token.</summary>
    private void CancelRun()
    {
        var run = _run;
        _run = null;
        run?.Cancel();
        AppStep = null; // an app's step of a cancelled run is no longer running
    }

    private bool IsCurrent(CancellationTokenSource run) => ReferenceEquals(run, _run) && !run.IsCancellationRequested;

    private void StopTimer()
    {
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>
    /// Back on the UI thread: at once when already there, else the rest of the method is posted to the dispatcher and runs
    /// inside the posted action (<see cref="UiSwitch"/>).
    /// </summary>
    private UiSwitch ToUi() => _dispatcher.ToUi();

    private void Refresh() => Notify(
        ChooseServerCommand, ChooseOwnAiCommand, ChooseDemoCommand, CloseCommand, CancelCommand, BackCommand, SubmitServerCommand,
        ChangeServerCommand, TrustServerCommand, ToggleCertificateDetailsCommand, RetryCommand, NewCodeCommand, UsePasswordCommand, BackToCodeCommand, SignInWithPasswordCommand,
        OpenPairingPageCommand, CopyCodeCommand, AcceptCommand, ServerModeInsteadCommand, SelectPresetCommand, SelectFoundCommand,
        UseEndpointCommand, ConfirmPlainHttpCommand, SubmitKeyCommand, EnterKeyCommand, ShowHelpCommand, ContinueCommand,
        ConnectOrganisationCommand, ChangeEndpointCommand, SignOutCommand, ConfirmSignOutCommand);

    /// <summary>
    /// Tells the views that these commands may have changed, always on the UI thread: a button's handler (WPF's, Avalonia's)
    /// throws on any other. One handler that throws does not stop the others (<see cref="CommandNotify"/>).
    /// </summary>
    private void Notify(params IRelayCommand?[] commands)
    {
        if (_dispatcher.CheckAccess())
        {
            CommandNotify.All(commands);
        }
        else
        {
            _dispatcher.Post(() => CommandNotify.All(commands));
        }
    }

    /// <summary>
    /// Runs a flow so that an exception nobody planned for never leaves the wizard at a busy step: it is logged (its type
    /// only), and the flow's path shows its failure step (<see cref="Faulted"/>). A flow that a newer one replaced fails
    /// quietly: its answers are stale.
    /// </summary>
    private async Task GuardAsync(Func<Task> flow)
    {
        var flowId = ++_flows;
        try
        {
            await flow();
        }
        catch (Exception e)
        {
            Trace.TraceError($"Fadenstack.UI: a step of the connection wizard failed with {e.GetType().Name}.");
            await ToUi();
            if (flowId == _flows)
            {
                Faulted();
            }
        }
    }

    private Func<Task> Guarded(Func<Task> flow) => () => GuardAsync(flow);

    private Func<T?, Task> Guarded<T>(Func<T?, Task> flow) => value => GuardAsync(() => flow(value));

    /// <summary>
    /// After a flow failed unexpectedly: from a busy step to its path's failure step, as Cancel goes one step back. The check
    /// shows <see cref="WizardStep.OwnFailed"/>; a step that is not busy stays, since the person can act there.
    /// </summary>
    private void Faulted()
    {
        if (!IsBusy)
        {
            return;
        }
        var step = _step;
        CancelRun();
        StopTimer();
        switch (step)
        {
            case WizardStep.BeforeChoice:
                Finish(WizardOutcome.Closed); // as the app's step that stops it
                break;
            case WizardStep.AppPrecondition or WizardStep.ServerAccepted:
                Go(WizardStep.ServerAddress);
                break;
            case WizardStep.Checking:
                Go(WizardStep.Unreachable);
                break;
            case WizardStep.PairStarting:
                StartFailure = Wizard.StartFailure.ServerError;
                Go(WizardStep.StartFailed);
                break;
            case WizardStep.Approved or WizardStep.Redeeming:
                ClearPairing();
                Go(WizardStep.PairFailed);
                break;
            case WizardStep.Password:
                PasswordFailure = Wizard.PasswordFailure.Other;
                SetPasswordBusy(false);
                Go(WizardStep.PasswordError);
                break;
            case WizardStep.OwnSearching:
                OpenPick(); // as a search that found nothing
                break;
            case WizardStep.BeforeCheck or WizardStep.OwnChecking:
                Problem = EndpointProblem.Failed;
                Go(WizardStep.OwnFailed);
                break;
            case WizardStep.OwnDone or WizardStep.AfterConnect:
                BackToStart(); // the connection is not used, as when the app's step stops it
                break;
        }
        if (_passwordBusy)
        {
            SetPasswordBusy(false);
        }
    }

    public void Dispose()
    {
        CancelRun();
        StopTimer();
        _retryTimer?.Dispose();
        _retryTimer = null;
    }

    private sealed class Callback<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
