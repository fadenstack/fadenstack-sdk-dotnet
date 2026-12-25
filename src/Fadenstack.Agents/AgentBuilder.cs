using Fadenstack.Agents.Audit;
using Fadenstack.Agents.Sessions;
using Fadenstack.Auth;
using Fadenstack.Endpoints;
using Fadenstack.Models;
using Fadenstack.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fadenstack.Agents;

/// <summary>
/// Puts an agent together: the server, the agent, its host tools, who approves, where sessions live, and
/// the modules. <c>FadenstackAgent.CreateBuilder().UseServer(...).UseAgent("docs-assistant").AddTools(tools).Build()</c>.
/// </summary>
public sealed class AgentBuilder
{
    private readonly List<AgentTool> _tools = new();
    private readonly List<IToolSource> _sources = new();
    private readonly List<(int Order, Func<IChatClient, IChatClient> Wrap)> _chatStages = new();
    private readonly List<(int Order, IToolStage Stage)> _toolStages = new();
    private readonly List<(int Order, IAgentHooks Hooks)> _hooks = new();
    private bool _hookContent;
    internal Func<DateTimeOffset>? _contentLoggingClock; // tests: a clock they move
    internal Func<TimeSpan, Action, IDisposable>? _contentLoggingSchedule; // tests: a timer they fire
    private AgentOpenTelemetryOptions? _openTelemetry;
    private readonly Dictionary<Type, Func<ToolInvocation, object>> _toolServices = new();
    private Func<FadenstackAgent, IAnswerCopyMarker>? _copyMarker;
    private readonly List<string> _modules = new();
    private FadenstackClient? _client;
    private FadenstackClientOptions? _options;
    private ModelEndpoint? _endpoint;
    private EndpointReport? _endpointReport;
    private IChatClient? _chatClient;
    private AgentDefinition? _definition;
    private string? _ownInstructions;
    private LocalProfileOptions? _localOptions;

    /// <summary>The user id of the own-AI person the agent will work for (<see cref="LocalProfileOptions.Person"/>); a server names its own user.</summary>
    internal string OwnAiUserId => Storage.FadenstackPaths.StandaloneUser(_localOptions?.Person);

    private readonly List<Func<string?, Action>> _personClaims = new();

    /// <summary>
    /// What a module does as an agent is built with it: it is given the user id of the own-AI person the agent works for, null for an agent of a
    /// server, and throws when it cannot work for them (<see cref="OwnAiPersonGuard"/>). What it returns takes that back when the agent is not
    /// built after all. At <see cref="Build"/>, so the order of the builder's calls does not matter.
    /// </summary>
    internal void OnAgentPerson(Func<string?, Action> claim) => _personClaims.Add(claim);

    private MachinePolicy _policy = MachinePolicy.None;
    private string? _agent;
    private IApprovalHandler _approvals = DenyAllApprovals.Instance;
    private ISessionStore? _sessions;
    private IApprovalStore? _approvalStore;
    private IAuditLog? _auditLog;
    private Func<DataScope, CancellationToken, Task<int>>? _hostData;
    private Func<HostDataRemoval, CancellationToken, Task<int>>? _hostDataRemoval;
    private IReadOnlyList<string> _personFolders = Array.Empty<string>();
    private IReadOnlyList<string> _exportedFolders = Array.Empty<string>();
    private Func<HostDataRemoval, CancellationToken, Task>? _beforeDataRemoval;
    private SessionRetention _retention = SessionRetention.Default;
    private PermissionMode _permissionMode = PermissionMode.Ask;
    private bool _requireHostToolPolicyChecks;
    private bool _keepDestructiveApprovals;
    private IStepUpHandler? _stepUp;
    private ToolMode? _defaultMode;
    private int _maxRounds = 16;
    private int _historyTokens = 24_000;
    private bool _report = true;
    private ReasoningEffort? _reasoning;
    private bool _pictures = true;
    private AppDescription? _app;
    private List<ManifestPlugin> _plugins = [];
    private ILoggerFactory? _loggerFactory;

    internal AgentBuilder()
    {
    }

    /// <summary>The server, and how the agent signs in (usually an <see cref="AgentTokenProvider"/>).</summary>
    public AgentBuilder UseServer(Uri serverUrl, ITokenProvider credentials, Action<FadenstackClientOptions>? configure = null)
    {
        _options = new FadenstackClientOptions { ServerUrl = serverUrl, Credentials = credentials };
        configure?.Invoke(_options);
        _client = null;
        return this;
    }

    /// <summary>A client made elsewhere; it must be for the agent's route (<see cref="FadenstackClientOptions.Agent"/>).</summary>
    public AgentBuilder UseClient(FadenstackClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _agent ??= client.Options.Agent;
        _options = null;
        return this;
    }

    /// <summary>
    /// Standalone mode (sdk/51 F03): the person's own OpenAI-compatible endpoint, with no Fadenstack server. Needs
    /// <see cref="UseLocalProfile"/>; never together with <see cref="UseServer"/> or <see cref="UseClient"/>. The endpoint
    /// check's <paramref name="report"/>, if the app kept one, says whether the model sees pictures.
    /// </summary>
    public AgentBuilder UseEndpoint(ModelEndpoint endpoint, EndpointReport? report = null)
    {
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _endpointReport = report;
        return this;
    }

    /// <summary>
    /// Standalone mode with any <see cref="IChatClient"/> as the model, instead of <see cref="UseEndpoint"/>: the host's own
    /// client (an SDK of a provider, a test's), which stays the host's. Needs <see cref="UseLocalProfile"/>.
    /// </summary>
    public AgentBuilder UseChatClient(IChatClient chatClient)
    {
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        return this;
    }

    /// <summary>
    /// The agent's definition for standalone mode (the app's own <c>contracts/*.json</c>): its slug, instructions, host tool
    /// contract and greeting. The person's own instructions, if any, come after the definition's (D7). The person's settings
    /// (<paramref name="options"/>) say whether local MCP servers and skills are on.
    /// </summary>
    public AgentBuilder UseLocalProfile(AgentDefinition definition, string? ownInstructions = null, LocalProfileOptions? options = null)
    {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _ownInstructions = ownInstructions;
        _localOptions = options;
        return this;
    }

    /// <summary>
    /// What IT set for this machine (sdk/51 F09): <c>Build()</c> refuses an endpoint the policy forbids or does not list, takes
    /// away the plain-http opt-in where it forbids plain http, and narrows local MCP and skills, with a server too. The app
    /// reads the policy from its managed location (<see cref="MachinePolicy.Load(string)"/>) and locks what it sets.
    /// </summary>
    public AgentBuilder UseMachinePolicy(MachinePolicy policy)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        return this;
    }

    public AgentBuilder UseAgent(string agent)
    {
        _agent = string.IsNullOrWhiteSpace(agent) ? throw new ArgumentException("An agent slug is required.", nameof(agent)) : agent;
        return this;
    }

    /// <summary>The public methods of <paramref name="target"/> marked <see cref="AgentToolAttribute"/>.</summary>
    public AgentBuilder AddTools(object target)
    {
        foreach (var tool in AgentTool.From(target))
        {
            Add(tool);
        }
        return this;
    }

    public AgentBuilder AddTools<T>() where T : new() => AddTools(new T());

    /// <summary>
    /// A function as a host tool. Without a class it is <see cref="ToolClass.Unknown"/> and always asks. <paramref name="makesPictures"/>
    /// says it asks the image model for a picture (<see cref="AgentTool.MakesPictures"/>).
    /// </summary>
    public AgentBuilder AddTool(AIFunction function, ToolClass toolClass = ToolClass.Unknown, bool makesPictures = false)
    {
        Add(new AgentTool(function, toolClass) { MakesPictures = makesPictures });
        return this;
    }

    public AgentBuilder AddTool(AgentTool tool)
    {
        Add(tool ?? throw new ArgumentNullException(nameof(tool)));
        return this;
    }

    /// <summary>An app's tool: never under a name the SDK keeps for itself (<see cref="AgentTool.ReservedNames"/>).</summary>
    private void Add(AgentTool tool)
    {
        if (AgentTool.IsReserved(tool.Name))
        {
            throw new ArgumentException(
                $"'{tool.Name}' is a name the SDK keeps for its own tools ({string.Join(", ", AgentTool.ReservedNames)}), so an app's tool cannot take it: name it differently.",
                nameof(tool));
        }
        _tools.Add(tool);
    }

    public AgentBuilder AddToolSource(IToolSource source)
    {
        _sources.Add(source ?? throw new ArgumentNullException(nameof(source)));
        return this;
    }

    /// <summary>Who asks the user. Without one every call that needs approval is declined.</summary>
    public AgentBuilder UseApprovals(IApprovalHandler handler)
    {
        _approvals = handler ?? throw new ArgumentNullException(nameof(handler));
        return this;
    }

    public AgentBuilder UseApprovals(Func<ApprovalRequest, CancellationToken, Task<ApprovalDecision>> ask) =>
        UseApprovals(new DelegateApprovals(ask));

    /// <summary>Where sessions live; by default encrypted files under the user's data folder.</summary>
    public AgentBuilder UseSessionStore(ISessionStore store)
    {
        _sessions = store ?? throw new ArgumentNullException(nameof(store));
        return this;
    }

    /// <summary>
    /// How many sessions, and how old, the default session store keeps (default <see cref="SessionRetention.Default"/>). If the
    /// server sets limits too (<see cref="AgentProfile.LocalRetention"/>), the stricter of each applies.
    /// </summary>
    public AgentBuilder UseSessionRetention(SessionRetention retention)
    {
        if (retention is null)
        {
            throw new ArgumentNullException(nameof(retention));
        }
        if (retention.MaxSessions < 1 || retention.MaxAgeDays < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(retention), "Both limits must be positive.");
        }
        _retention = retention;
        return this;
    }

    /// <summary>Where "Allow always" is kept; by default encrypted files under the user's data folder.</summary>
    public AgentBuilder UseApprovalStore(IApprovalStore store)
    {
        _approvalStore = store ?? throw new ArgumentNullException(nameof(store));
        return this;
    }

    /// <summary>
    /// Where the record of tool calls is kept (sdk/51 8.10). On by default for every agent, in governed and standalone mode: a
    /// hash-chained, sealed, encrypted file in the person's data folder that every app of the person on the device writes to
    /// (<see cref="FileAuditLog"/>). Pass another log for tests (<see cref="MemoryAuditLog"/>) or to keep it in the app's own place.
    /// TS: <c>useAuditLog(log)</c>.
    /// </summary>
    public AgentBuilder UseAuditLog(IAuditLog log)
    {
        _auditLog = log ?? throw new ArgumentNullException(nameof(log));
        return this;
    }

    /// <summary>
    /// The host's own data that <see cref="FadenstackAgent.DeleteMyDataAsync(DataScope, CancellationToken)"/> removes with the SDK's:
    /// what the app keeps itself (for example the endpoint key store behind <c>IEndpointKeyStore</c>). <paramref name="remove"/> gets
    /// the scope and returns how many things it removed; the count goes into <see cref="DataDeletion.FoldersRemoved"/>. Without
    /// this, what the app keeps itself stays. It runs on every call of <see cref="FadenstackAgent.DeleteMyDataAsync(DataScope, CancellationToken)"/>,
    /// whoever makes it: an app that also calls it for something narrower (deleting the chats when the person signs out)
    /// removes its own data there too, so it runs that removal from its own "Remove my data" instead (the desktop does).
    /// TS: <c>useHostData({ indexedDb, localStoragePrefixes, remove })</c>.
    /// </summary>
    public AgentBuilder UseHostData(Func<DataScope, CancellationToken, Task<int>> remove)
    {
        _hostData = remove ?? throw new ArgumentNullException(nameof(remove));
        _hostDataRemoval = null;
        return this;
    }

    /// <summary>
    /// As <see cref="UseHostData(Func{DataScope, CancellationToken, Task{int}})"/>, and the host is also told which other identities
    /// the person ticked (<see cref="HostDataRemoval.OtherIdentities"/>; owner, 20 Nov 2026), so it removes what it keeps for them
    /// (a sign-in per server: <see cref="Auth.AgentTokenProvider.ForgetAsync"/>). Its own name, so a lambda written for the first one stays
    /// unambiguous. The last of the two calls wins.
    /// </summary>
    public AgentBuilder UseHostDataRemoval(Func<HostDataRemoval, CancellationToken, Task<int>> remove)
    {
        _hostDataRemoval = remove ?? throw new ArgumentNullException(nameof(remove));
        _hostData = null;
        return this;
    }

    /// <summary>
    /// The folders this app keeps for itself in a person's folder (<c>users/&lt;person&gt;/&lt;name&gt;</c>; sdk 0.3.1-rc.4, the desktop
    /// session's Ask 3), such as a browser profile with the person's site sign-ins. Each is a single name: 1 to 64 of <c>A-Z a-z 0-9 _ -</c>,
    /// none of the SDK's own folder names, at most 16 (<see cref="ArgumentException"/> otherwise); give them the app's prefix
    /// (<c>desktop-browser</c>). <see cref="FadenstackAgent.PersonFolder"/> gives a name's path for the identity in use.
    /// <para>
    /// The names go into this app's record in the person's folder at every start. <see cref="FadenstackAgent.DeleteMyDataAsync(DataScope, IReadOnlyCollection{MyDataIdentity}, CancellationToken)"/>
    /// with <see cref="DataScope.ThisApp"/> removes them for the identity in use and each ticked one, as this app's part (a folder
    /// another app's record names too stays); <see cref="DataScope.AllApps"/> takes the whole person folder anyway. A link is never
    /// followed. An export leaves them out (they can hold sign-ins and cookies) and its README names them. A folder still in use
    /// (Windows) is counted in <see cref="DataDeletion.PersonFoldersLeft"/>; the rest of the removal still runs.
    /// </para>
    /// <para>
    /// <paramref name="beforeRemoval"/> runs once per removal, after the ticked identities are checked and before anything is removed,
    /// whatever the scope: stop what holds these folders open there (the browser) and wait for it to end. When it throws, nothing is
    /// removed and the exception reaches the caller. TS: <c>useHostData({ perIdentity })</c>.
    /// </para>
    /// </summary>
    public AgentBuilder UsePersonFolders(IEnumerable<string> names, Func<HostDataRemoval, CancellationToken, Task>? beforeRemoval = null) =>
        UsePersonFolders((names ?? throw new ArgumentNullException(nameof(names))).Select(n => new AppFolder(n)), beforeRemoval);

    /// <summary>
    /// As <see cref="UsePersonFolders(IEnumerable{string}, Func{HostDataRemoval, CancellationToken, Task}?)"/>, and each folder says whether
    /// "Export my data" carries it (<see cref="AppFolder.InExport"/>): a folder of the person's own settings (the desktop's site list) goes
    /// into the export as its files; one that holds sign-ins or cookies (a browser profile) never does. Both are named in the README.
    /// </summary>
    public AgentBuilder UsePersonFolders(IEnumerable<AppFolder> folders, Func<HostDataRemoval, CancellationToken, Task>? beforeRemoval = null)
    {
        var list = (folders ?? throw new ArgumentNullException(nameof(folders))).ToList();
        if (list.Any(f => f is null))
        {
            throw new ArgumentException("A person folder is null.", nameof(folders));
        }
        _personFolders = PersonFolders.Check(list.Select(f => f.Name));
        _exportedFolders = list.Where(f => f.InExport).Select(f => f.Name).ToList();
        _beforeDataRemoval = beforeRemoval;
        return this;
    }

    /// <summary>
    /// <see cref="PermissionMode.Ask"/> (the default): calls the tool mode asks about wait for the user.
    /// <see cref="PermissionMode.Bypass"/>: sessions run in Bypass where the server offers it for the agent -- the SDK
    /// makes the conversation's Bypass grant itself, without a card, and the server records every call (sdk/40 A3) --
    /// for development and trusted automation, never a user's choice. Where the server does not offer it, every call
    /// still asks, and the agent warns once when it starts. An admin's "Ask first" rule always asks.
    /// </summary>
    public AgentBuilder UsePermissionMode(PermissionMode mode)
    {
        _permissionMode = mode is PermissionMode.Ask or PermissionMode.Bypass ? mode : throw new ArgumentOutOfRangeException(nameof(mode));
        return this;
    }

    /// <summary>
    /// Requires the server's fresh dispatch checks for host tools (<c>host_tools.dispatch_check</c>): the agent refuses to
    /// start against a server that does not advertise them, and never falls back to cached policy. A server that advertises
    /// them is used without this call; once seen, losing them fails closed (see <c>docs/host-commands.md</c>).
    /// </summary>
    public AgentBuilder RequireHostToolPolicyChecks()
    {
        _requireHostToolPolicyChecks = true;
        return this;
    }

    /// <summary>
    /// Lets the person choose, on the app's settings page, that some of the app's own destructive tools run without asking
    /// (<see cref="FadenstackAgent.AllowWithoutAskingAsync"/>; sdk/38 §4.2). Off unless called. It counts only on the person's own AI
    /// (<see cref="UseEndpoint"/>, <see cref="UseChatClient"/>), never with a Fadenstack server, and only for a call the tool says can
    /// be undone (<see cref="AgentTool.Undoable"/>): a deletion that cannot be undone always asks.
    /// </summary>
    public AgentBuilder KeepDestructiveApprovals()
    {
        _keepDestructiveApprovals = true;
        return this;
    }

    /// <summary>
    /// Who opens the second sign-in before Bypass is switched on (sdk/41): the link in the system browser, and what the
    /// person sees meanwhile. A chat's approval broker does it already; an app set to <see cref="PermissionMode.Bypass"/>
    /// without a UI gives its own (<see cref="SystemBrowser"/> opens the page). Without one, no Bypass: the app runs in Auto.
    /// </summary>
    public AgentBuilder UseStepUpHandler(IStepUpHandler handler)
    {
        _stepUp = handler ?? throw new ArgumentNullException(nameof(handler));
        return this;
    }

    /// <summary>
    /// The highest mode new sessions start in. Sessions start in the agent's default level from the server (Ask unless its
    /// author set another); this can only narrow it, never widen it -- for an app that never starts in Auto, say.
    /// </summary>
    public AgentBuilder UseDefaultToolMode(ToolMode mode)
    {
        _defaultMode = mode;
        return this;
    }

    /// <summary>Model calls per turn before the loop stops (default 16).</summary>
    public AgentBuilder UseMaxRounds(int rounds)
    {
        _maxRounds = rounds < 1 ? throw new ArgumentOutOfRangeException(nameof(rounds)) : rounds;
        return this;
    }

    /// <summary>About how many tokens of history a request carries (default 24 000); older turns are left out.</summary>
    public AgentBuilder UseHistoryBudget(int tokens)
    {
        _historyTokens = tokens < 1 ? throw new ArgumentOutOfRangeException(nameof(tokens)) : tokens;
        return this;
    }

    /// <summary>
    /// How much the model reasons before it answers, on every request (default: the model's own). None asks for
    /// no reasoning: a reasoning model answers at once, which suits quick reads. Models without a setting ignore it.
    /// </summary>
    public AgentBuilder UseReasoning(ReasoningEffort effort)
    {
        _reasoning = effort;
        return this;
    }

    /// <summary>
    /// Whether pictures the tools return (a rendered slide) go to the model. Default on, and then only when the
    /// agent's profile says its model sees them; off, they never do.
    /// </summary>
    public AgentBuilder UsePictures(bool enabled)
    {
        _pictures = enabled;
        return this;
    }

    /// <summary>
    /// Whether tool runs and approvals (names and counts only), and the app's manifest, are reported to the server.
    /// Default on.
    /// </summary>
    public AgentBuilder UseEventReporting(bool enabled)
    {
        _report = enabled;
        return this;
    }

    /// <summary>
    /// The app the agent runs in. When the agent starts it tells the server what the app brings -- its host tools
    /// with their classes, this context and greeting, the versions -- so the server's admins take new tools in with a
    /// click instead of typing them; until they do, the server holds them back. (An agent with no contract at all holds
    /// nothing back: every tool is unclassified then, and asks every time.)
    /// </summary>
    public AgentBuilder DescribeApp(AppDescription app)
    {
        if (string.IsNullOrWhiteSpace(app?.Name))
        {
            throw new ArgumentException("An app needs a name.", nameof(app));
        }
        _app = app!;
        return this;
    }

    /// <summary>
    /// The plugins the app has loaded: name, version and the SHA-256 of each plugin's file (64 hex characters), which the app
    /// knows and the SDK does not hash itself. They go into the manifest's <c>device</c> block when the agent starts, where the
    /// organisation's administrators see them with the device (the agent's devices in the console) and the person sees them in
    /// their own app sign-ins. An entry that does not fit the server's limits (<see cref="DeviceLimits"/>: a name up to 128
    /// characters, a version up to 50, at most 100 plugins) is left out of the report, and the log says so (kind and reason only).
    /// Replaces what was declared before. TS: <c>describePlugins</c>.
    /// </summary>
    public AgentBuilder DescribePlugins(IEnumerable<ManifestPlugin> plugins)
    {
        _plugins = [.. (plugins ?? throw new ArgumentNullException(nameof(plugins))).Select(p => p ?? throw new ArgumentException("A plugin is null.", nameof(plugins)))];
        return this;
    }

    /// <summary><see cref="DescribePlugins(IEnumerable{ManifestPlugin})"/> for a few plugins.</summary>
    public AgentBuilder DescribePlugins(params ManifestPlugin[] plugins) => DescribePlugins((IEnumerable<ManifestPlugin>)plugins);

    /// <summary>
    /// Where the agent logs, and its client and local MCP servers with it: names, ids, counts, durations and outcomes, never
    /// content (no prompts, answers, reasoning, attachments, tool arguments or results, tokens, secrets or user ids). Spans
    /// and metrics need no factory: subscribe to <see cref="FadenstackTelemetry"/>'s sources. Default: no logging.
    /// </summary>
    public AgentBuilder UseLogging(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        return this;
    }

    /// <summary>A delegating chat client at <paramref name="order"/> (<see cref="StageOrder"/>).</summary>
    public AgentBuilder AddChatStage(int order, Func<IChatClient, IChatClient> wrap)
    {
        _chatStages.Add((order, wrap ?? throw new ArgumentNullException(nameof(wrap))));
        return this;
    }

    /// <summary>A tool stage at <paramref name="order"/> (<see cref="StageOrder"/>).</summary>
    public AgentBuilder AddToolStage(int order, IToolStage stage)
    {
        _toolStages.Add((order, stage ?? throw new ArgumentNullException(nameof(stage))));
        return this;
    }

    /// <summary>
    /// Adds hooks (<see cref="IAgentHooks"/>): code of the app that sees each model call and each tool call, and may make a tool call
    /// stricter. Before-hooks run in ascending <paramref name="order"/>, then in the order added; after-hooks in the reverse order.
    /// A hook can never approve a call the policy asks about or refuses (<see cref="ToolHookVerdict"/> has no such answer), and one that
    /// throws is logged and ignored. See docs/interop.md.
    /// </summary>
    public AgentBuilder AddHooks(IAgentHooks hooks, int order = 0)
    {
        _hooks.Add((order, hooks ?? throw new ArgumentNullException(nameof(hooks))));
        return this;
    }

    /// <summary>
    /// Offers content logging: the model-call hooks can see the messages and the answer text (<see cref="ModelCallContext.Messages"/>,
    /// <see cref="ModelCallResult.Text"/>), but only while content logging is on (<see cref="FadenstackAgent.StartContentLogging"/>, a time-limited
    /// choice of the person, 8.1). Off by default and after every restart: hooks see names, ids, counts, outcomes and times only.
    /// </summary>
    public AgentBuilder UseHookContent(bool enabled = true)
    {
        _hookContent = enabled;
        return this;
    }

    /// <summary>
    /// Switches OpenTelemetry on (off by default): model calls through Microsoft.Extensions.AI's OpenTelemetry chat client (source
    /// <see cref="AgentOpenTelemetryOptions.ModelSourceName"/>), and GenAI attributes on the SDK's <c>invoke_agent</c> and <c>execute_tool</c> spans
    /// (<see cref="FadenstackTelemetry.AgentsSource"/>). No exporter is bundled: the app wires OTLP or anything else, and until it does
    /// nothing leaves the process. No prompt or answer content unless <see cref="AgentOpenTelemetryOptions.EnableSensitiveData"/> is set and content logging is on. The
    /// GenAI conventions are in "Development" status and may change.
    /// </summary>
    public AgentBuilder UseOpenTelemetry(Action<AgentOpenTelemetryOptions>? configure = null)
    {
        var options = new AgentOpenTelemetryOptions();
        configure?.Invoke(options);
        _openTelemetry = options;
        return this;
    }

    /// <summary>
    /// A service each tool call gets (<see cref="AIFunctionArguments.Services"/>), made by <paramref name="factory"/> the
    /// first time the call or one of its stages asks for it, and the same instance for both. A tool method's
    /// parameter of a type marked <see cref="ToolServiceAttribute"/> is bound to it and left out of the tool's schema;
    /// any tool can also take an <see cref="IServiceProvider"/>. One factory per type: a later one replaces it.
    /// </summary>
    public AgentBuilder AddToolService<T>(Func<ToolInvocation, T> factory) where T : class
    {
        if (factory is null)
        {
            throw new ArgumentNullException(nameof(factory));
        }
        _toolServices[typeof(T)] = invocation => factory(invocation);
        return this;
    }

    /// <summary>
    /// Who marks what the person copies out of a chat (<see cref="FadenstackAgent.MarkCopyAsync"/>): <paramref name="create"/> is
    /// given the agent when it is first needed. <c>Fadenstack.Provenance</c> sets it; one set later replaces it. TS: <c>useAnswerCopyMarker</c>.
    /// </summary>
    public AgentBuilder UseAnswerCopyMarker(Func<FadenstackAgent, IAnswerCopyMarker> create)
    {
        _copyMarker = create ?? throw new ArgumentNullException(nameof(create));
        return this;
    }

    public AgentBuilder Use(IFadenstackModule module)
    {
        if (module is null)
        {
            throw new ArgumentNullException(nameof(module));
        }
        if (module.Name is { } name)
        {
            _modules.Add(name);
        }
        module.Configure(this);
        return this;
    }

    public FadenstackAgent Build()
    {
        var claimed = new Stack<Action>();
        try
        {
            foreach (var claim in _personClaims)
            {
                claimed.Push(claim(_endpoint is not null || _chatClient is not null ? OwnAiUserId : null));
            }
            return BuildAgent();
        }
        catch
        {
            // Refused for whatever reason: a module that was taken for this agent is free for the next one.
            while (claimed.Count > 0)
            {
                claimed.Pop()();
            }
            throw;
        }
    }

    private FadenstackAgent BuildAgent()
    {
        var standalone = _endpoint is not null || _chatClient is not null;
        if (standalone && (_client is not null || _options is not null))
        {
            throw new InvalidOperationException(
                "An agent talks to a Fadenstack server (UseServer, UseClient) or to an endpoint (UseEndpoint, UseChatClient), never both.");
        }
        IAgentBackend backend;
        string agent;
        string? instructions = null;
        ILoggerFactory? clientLogging = null;
        if (standalone)
        {
            if (_endpoint is not null && _chatClient is not null)
            {
                throw new InvalidOperationException("Give the agent one model: UseEndpoint or UseChatClient, not both.");
            }
            var definition = _definition ?? throw new InvalidOperationException(
                "An agent on an endpoint needs its definition: call UseLocalProfile(AgentDefinition.FromJson(...)).");
            if (_agent is not null && !string.Equals(_agent, definition.Slug, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"The definition is for '{definition.Slug}', not '{_agent}': in standalone mode the slug comes from the definition.");
            }
            agent = definition.Slug;
            if (_policy.Standalone != PolicyAccess.Allowed)
            {
                throw new MachinePolicyException("standalone",
                    "This computer's policy does not allow an agent on its own model endpoint: connect to the organisation's server.");
            }
            if (_endpoint is not null && !_policy.AllowsEndpoint(_endpoint.BaseUrl))
            {
                throw new MachinePolicyException("endpoints", "This computer's policy does not list this endpoint.");
            }
            if (_endpoint is not null && string.IsNullOrWhiteSpace(_endpoint.Model))
            {
                throw new InvalidOperationException("The endpoint needs a model (ModelEndpoint.Model): say which one the agent uses.");
            }
            if (_requireHostToolPolicyChecks)
            {
                throw new InvalidOperationException(
                    "RequireHostToolPolicyChecks needs a Fadenstack server: an agent on its own endpoint has no server to check with.");
            }
            if (_chatClient is not null && _policy.Endpoints is not null)
            {
                throw new MachinePolicyException("endpoints",
                    "This computer's policy allows only listed endpoints, and a host's own chat client names none.");
            }
            AssertNoDuplicateTools();
            var endpoint = _endpoint is null || _loggerFactory is null || _endpoint.LoggerFactory is not null
                ? _endpoint : _endpoint with { LoggerFactory = _loggerFactory };
            if (endpoint is not null && _policy.PlainHttp != PolicyAccess.Allowed)
            {
                endpoint = endpoint with { AllowPlainHttpInLan = false, PlainHttpForbidden = true };
            }
            // The check found that the model thinks although the off switch was sent: Off sends its lowest level (F10).
            if (endpoint is not null && _endpointReport?.ThinksWhenOff == true)
            {
                endpoint = endpoint with { Dialect = endpoint.Dialect with { ThinksWhenOff = true } };
            }
            // The check found that the model takes no thinking level (qwen3 on Ollama): a level sends no field.
            if (endpoint is not null && _endpointReport?.EffortLevels == false)
            {
                endpoint = endpoint with { Dialect = endpoint.Dialect with { EffortLevels = false } };
            }
            var local = _localOptions ?? new LocalProfileOptions();
            local = local with
            {
                LocalMcp = local.LocalMcp && _policy.Mcp.AllowsAny,
                LocalSkills = local.LocalSkills && _policy.Skills.AllowsAny,
            };
            // An endpoint's client is the agent's (disposed with it); a host's own chat client stays the host's.
            backend = new LocalAgentBackend(definition, _chatClient ?? new DirectChatClient(endpoint!), ownsChat: _chatClient is null,
                endpoint, _endpointReport, local);
            // Marking by default as far as the layering allows (owner, 14 Nov): the agent package cannot load the provenance
            // module, so it says so once, here, when a standalone agent goes without it.
            if (!_modules.Contains(ProvenanceModuleName))
            {
                Log.NoProvenanceModule((_loggerFactory ?? NullLoggerFactory.Instance).CreateLogger(Log.Category), agent);
            }
            // D7: the person's own instructions come after the definition's.
            instructions = string.Join("\n\n", new[] { definition.Instructions, _ownInstructions?.Trim() }.Where(s => !string.IsNullOrEmpty(s)));
        }
        else
        {
            if (_definition is not null)
            {
                throw new InvalidOperationException(
                    "UseLocalProfile is for an agent on an endpoint: with a server the agent's definition is the server's.");
            }
            agent = _agent ?? throw new InvalidOperationException("Call UseAgent(slug).");
            var client = _client;
            var ownsClient = false;
            if (client is null)
            {
                var options = _options ?? throw new InvalidOperationException("Call UseServer(...) or UseClient(...).");
                options.Agent = agent;
                if (_loggerFactory is not null)
                {
                    options.LoggerFactory = _loggerFactory;
                }
                client = new FadenstackClient(options);
                ownsClient = true;
            }
            else if (!string.Equals(client.Options.Agent, agent, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"The client is for '{client.Options.Agent ?? "(no agent)"}', not '{agent}': one agent per client.");
            }
            // The backend owns the client it was given when the builder made it (disposed with the agent).
            backend = new ServerAgentBackend(client, ownsClient);
            clientLogging = client.Options.LoggerFactory;
            AssertNoDuplicateTools();
        }
        var logs = _loggerFactory ?? clientLogging ?? NullLoggerFactory.Instance;
        var contentLogging = new ContentLoggingState(agent, _hookContent || _openTelemetry is { EnableSensitiveData: true },
            _policy.ContentLogging == PolicyAccess.Allowed, () => logs.CreateLogger(Log.Category), _contentLoggingClock, _contentLoggingSchedule);
        IChatClient chat = backend.ChatClient; // the model, under the chat stages
        if (_openTelemetry is { } telemetry)
        {
            // Innermost: it sees what goes out after the stages (masking, marking), not what they were given.
            // Whether the spans carry content follows the agent's content logging at each call (8.1), not the build-time flag.
            chat = new ContentFollowingChatClient(
                new OpenTelemetryChatClient(chat, sourceName: telemetry.ModelSourceName) { EnableSensitiveData = false }, contentLogging);
        }
        // Under every host stage: when a stage narrowed the tools so that read_result is gone, the history's read-back texts are
        // turned into texts without it, so the model is never pointed at a tool it does not have (rc.4, found by the Nextcloud kit).
        chat = new Sessions.ReadBackGuardChatClient(chat, logs.CreateLogger(Log.Category));
        var hooks = _hooks.Select((h, i) => (h.Order, Index: i, h.Hooks)).ToList();
        if (_openTelemetry is { } traced)
        {
            hooks.Add((int.MinValue, -1, new OpenTelemetryHooks(() => contentLogging.IsOn)));
        }
        foreach (var stage in _chatStages.OrderByDescending(s => s.Order))
        {
            chat = stage.Wrap(chat);
        }
        return new FadenstackAgent(new AgentSettings
        {
            Backend = backend,
            Agent = agent,
            Chat = chat,
            Instructions = string.IsNullOrEmpty(instructions) ? null : instructions,
            MachinePolicy = _policy,
            LoggerFactory = logs,
            Tools = _tools.ToList(),
            Sources = _sources.ToList(),
            ToolStages = _toolStages.OrderBy(s => s.Order).Select(s => s.Stage).ToList(),
            Hooks = hooks.OrderBy(h => h.Order).ThenBy(h => h.Index).Select(h => h.Hooks).ToList(),
            ContentLogging = contentLogging,
            ToolServices = new Dictionary<Type, Func<ToolInvocation, object>>(_toolServices),
            CopyMarker = _copyMarker,
            Modules = _modules.ToList(),
            Approvals = _approvals,
            Sessions = _sessions,
            ApprovalStore = _approvalStore,
            AuditLog = _auditLog,
            HostData = _hostData,
            HostDataRemoval = _hostDataRemoval,
            PersonFolders = _personFolders,
            ExportedFolders = _exportedFolders,
            BeforeDataRemoval = _beforeDataRemoval,
            Retention = _retention,
            PermissionMode = _permissionMode,
            RequireHostToolPolicyChecks = _requireHostToolPolicyChecks,
            KeepDestructiveApprovals = _keepDestructiveApprovals,
            StepUpHandler = _stepUp,
            DefaultMode = _defaultMode,
            MaxRounds = _maxRounds,
            HistoryTokens = _historyTokens,
            Report = _report,
            Reasoning = _reasoning,
            Pictures = _pictures,
            App = _app ?? new AppDescription { Name = "Fadenstack SDK app" },
            AppDescribed = _app is not null,
            Plugins = [.. _plugins],
        });
    }

    /// <summary>The name <c>Fadenstack.Provenance</c>'s module registers with (<c>ProvenanceModule.ModuleName</c>).</summary>
    internal const string ProvenanceModuleName = "provenance";

    private void AssertNoDuplicateTools()
    {
        var duplicate = _tools.GroupBy(t => t.Name).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidOperationException($"Two tools are named '{duplicate.Key}'.");
        }
    }
}

/// <summary>The app an agent runs in: what its manifest says besides the tools.</summary>
/// <summary>
/// One of an app's own folders in a person's folder (<see cref="AgentBuilder.UsePersonFolders(IEnumerable{AppFolder}, Func{HostDataRemoval, CancellationToken, Task}?)"/>):
/// its single name, and whether "Export my data" carries its files (false: it is named in the README only, as for a browser profile
/// with sign-ins and cookies). "Remove my data" takes it either way.
/// </summary>
public sealed record AppFolder(string Name, bool InExport = false);

public sealed record AppDescription
{
    /// <summary>"Word add-in", "Viewer add-in".</summary>
    public string Name { get; init; } = "";

    public string Version { get; init; } = "";

    /// <summary>
    /// The name as the panel's texts say it, per language (<c>en</c>, <c>de</c>, <c>fr</c>, <c>es</c>, <c>zh-Hans</c>; any may be
    /// missing, then <see cref="Name"/> is used; unknown keys and blank texts are dropped, the rest trimmed to 200 characters).
    /// Only the panel's texts use it (About, "Your data"): the manifest, the records and the record of tool calls keep
    /// <see cref="Name"/>. It is kept with the shared app list, so another app that lists the apps shows this one in its language.
    /// </summary>
    public IReadOnlyDictionary<string, string>? DisplayNames { get; init; }

    /// <summary>What the app offers the agent to read, by id.</summary>
    public IReadOnlyList<ManifestContext> Context { get; init; } = [];

    /// <summary>The greeting and suggestions the app would show.</summary>
    public ManifestUi? Ui { get; init; }
}

internal sealed class AgentSettings
{
    /// <summary>What the agent talks to (sdk/51 F02); it owns the client it connects with.</summary>
    public IAgentBackend Backend { get; init; } = null!;
    public string Agent { get; init; } = "";
    public IChatClient Chat { get; init; } = null!;

    /// <summary>
    /// A standalone agent's instructions, its definition's then the person's own (D7); null with a server, whose gateway adds
    /// the agent's own. The session sets them as the system message, above the chat stages.
    /// </summary>
    public string? Instructions { get; init; }

    /// <summary>What IT set for this machine; <see cref="MachinePolicy.None"/> when the app gave none.</summary>
    public MachinePolicy MachinePolicy { get; init; } = MachinePolicy.None;

    /// <summary>About how many tokens <see cref="Instructions"/> take (4 characters a token): the history budget leaves room.</summary>
    public int InstructionsTokens => Instructions is null ? 0 : (Instructions.Length + 3) / 4;

    /// <summary>The builder's, else the client's (a client made elsewhere logs to its own).</summary>
    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;
    public List<AgentTool> Tools { get; init; } = new();
    public List<IToolSource> Sources { get; init; } = new();
    /// <summary>The plugins the app declared (<see cref="AgentBuilder.DescribePlugins(IEnumerable{ManifestPlugin})"/>), for the manifest's device block.</summary>
    public IReadOnlyList<ManifestPlugin> Plugins { get; init; } = [];
    public List<IToolStage> ToolStages { get; init; } = new();
    public List<IAgentHooks> Hooks { get; init; } = new();
    public ContentLoggingState ContentLogging { get; init; } = null!;
    public Dictionary<Type, Func<ToolInvocation, object>> ToolServices { get; init; } = new();
    public Func<FadenstackAgent, IAnswerCopyMarker>? CopyMarker { get; init; }
    public List<string> Modules { get; init; } = new();
    public IApprovalHandler Approvals { get; init; } = DenyAllApprovals.Instance;

    /// <summary>Who draws the grant card: the approval handler, when it draws those too.</summary>
    public IGrantHandler? Grants => Approvals as IGrantHandler;

    /// <summary>Who opens the second sign-in for Bypass (sdk/41): the app's own, else the approval handler when it does.</summary>
    public IStepUpHandler? StepUpHandler { get; init; }

    public IStepUpHandler? StepUp => StepUpHandler ?? Approvals as IStepUpHandler;
    public ISessionStore? Sessions { get; init; }
    public IApprovalStore? ApprovalStore { get; init; }
    public IAuditLog? AuditLog { get; init; }
    public Func<DataScope, CancellationToken, Task<int>>? HostData { get; init; }
    public Func<HostDataRemoval, CancellationToken, Task<int>>? HostDataRemoval { get; init; }

    /// <summary>The app's own folders in a person's folder (<c>AgentBuilder.UsePersonFolders</c>), checked.</summary>
    public IReadOnlyList<string> PersonFolders { get; init; } = Array.Empty<string>();

    /// <summary>Those of <see cref="PersonFolders"/> that "Export my data" carries (<see cref="AppFolder.InExport"/>).</summary>
    public IReadOnlyList<string> ExportedFolders { get; init; } = Array.Empty<string>();

    /// <summary>What runs before a removal takes anything (<c>AgentBuilder.UsePersonFolders</c>).</summary>
    public Func<HostDataRemoval, CancellationToken, Task>? BeforeDataRemoval { get; init; }
    public SessionRetention Retention { get; init; } = SessionRetention.Default;
    public PermissionMode PermissionMode { get; init; }
    public bool RequireHostToolPolicyChecks { get; init; }

    /// <summary>The app asked for kept approvals of its own destructive tools (<see cref="AgentBuilder.KeepDestructiveApprovals"/>).</summary>
    public bool KeepDestructiveApprovals { get; init; }
    /// <summary>The app's cap on the server's default level; null: none.</summary>
    public ToolMode? DefaultMode { get; init; }
    public int MaxRounds { get; init; }
    public int HistoryTokens { get; init; }
    public bool Report { get; init; }
    public ReasoningEffort? Reasoning { get; init; }
    public bool Pictures { get; init; } = true;
    public AppDescription App { get; init; } = new();

    /// <summary>The host described <see cref="App"/> (<see cref="AgentBuilder.DescribeApp"/>); otherwise it is the SDK's default.</summary>
    public bool AppDescribed { get; init; }
}
