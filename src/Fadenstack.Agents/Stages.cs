using Fadenstack.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Fadenstack.Agents;

/// <summary>
/// Where a stage sits: the builder owns the order. Outgoing: context → local PII masking → content provenance →
/// transport. Tool call: approval (the loop) → unmask arguments → check the content the tool places is marked → run →
/// mask the result. A lower number is further from the transport; modules pick their slot, not their call order.
/// </summary>
public static class StageOrder
{
    public const int Context = 100;
    public const int Pii = 200;

    /// <summary>Content marking (<c>Fadenstack.Provenance</c>): the turn's receipts, and the check that tools mark what they place.</summary>
    public const int Provenance = 300;

    public const int Custom = 500;
}

/// <summary>One tool call on its way to the tool.</summary>
public sealed class ToolInvocation
{
    private readonly Func<string, object, Task>? _record;
    private readonly Func<Governance.GovernanceNotice, Task>? _notice;

    internal ToolInvocation(AgentTool tool, FunctionCallContent call, AIFunctionArguments arguments, string sessionId, string turnId,
        FadenstackAgent? agent = null, Func<string, object, Task>? record = null, Func<Governance.GovernanceNotice, Task>? notice = null,
        ChatSession? session = null, string? argumentsSha256 = null)
    {
        Tool = tool;
        Call = call;
        Arguments = arguments;
        SessionId = sessionId;
        TurnId = turnId;
        Agent = agent;
        Session = session;
        ArgumentsSha256 = argumentsSha256;
        _record = record;
        _notice = notice;
    }

    /// <summary>
    /// SHA-256, lowercase hex, of the call's arguments as the model sent them (sdk 0.3.1-rc.4): the same value the hooks get
    /// (<see cref="ToolCallContext.ArgumentsSha256"/>, <see cref="ToolApprovalContext.ArgumentsSha256"/>), the approval card
    /// (<see cref="ApprovalRequest.ArgumentsSha256"/>) and the record of tool calls, so a host ties what it looked at, what the person
    /// approved and what runs by one value. Taken before any stage changes <see cref="Arguments"/>. Null for a call the SDK makes
    /// itself (Copy). TS: <c>argumentsSha256</c>.
    /// </summary>
    public string? ArgumentsSha256 { get; }

    public AgentTool Tool { get; }

    public FunctionCallContent Call { get; }

    /// <summary>
    /// The arguments the tool gets; a stage may change them (e.g. put masked values back). Their
    /// <see cref="AIFunctionArguments.Services"/> are the call's tool services (<see cref="AgentBuilder.AddToolService{T}"/>).
    /// </summary>
    public AIFunctionArguments Arguments { get; }

    public ToolClass Class => Tool.Class;

    public string SessionId { get; }

    public string TurnId { get; }

    /// <summary>The agent the call runs in: its client, its profile; null outside a session.</summary>
    public FadenstackAgent? Agent { get; }

    /// <summary>The session the call belongs to; null outside a session.</summary>
    public ChatSession? Session { get; }

    /// <summary>A tool service of this call (<see cref="AgentBuilder.AddToolService{T}"/>): the same instance the tool gets; null when none is added.</summary>
    public T? GetService<T>() where T : class => Arguments.Services?.GetService(typeof(T)) as T;

    /// <summary>
    /// Writes an entry of <paramref name="type"/> (a name of the module's own, such as <c>provenance.placed</c>) into the
    /// session's transcript, in this call's turn: names, counts and outcomes, never more than the call itself carries.
    /// The SDK's own types (<see cref="Sessions.EntryTypes"/>) are not taken: they make the history the model gets.
    /// </summary>
    public Task RecordAsync(string type, object data)
    {
        if (string.IsNullOrWhiteSpace(type) || Sessions.EntryTypes.All.Contains(type))
        {
            throw new ArgumentException($"'{type}' is not an entry type a stage or tool service may write.", nameof(type));
        }
        return _record is null ? Task.CompletedTask : _record(type, data ?? throw new ArgumentNullException(nameof(data)));
    }

    /// <summary>Tells the user something about this call: the turn's notices, the transcript, a <see cref="NoticeRaised"/> event.</summary>
    public Task NoticeAsync(Governance.GovernanceNotice notice) =>
        _notice is null ? Task.CompletedTask : _notice(notice ?? throw new ArgumentNullException(nameof(notice)));
}

public delegate Task<object?> ToolInvoker(ToolInvocation invocation, CancellationToken cancellationToken);

/// <summary>Wraps a tool call: sees the arguments before, the result after.</summary>
public interface IToolStage
{
    Task<object?> InvokeAsync(ToolInvocation invocation, ToolInvoker next, CancellationToken cancellationToken);
}

/// <summary>Adds tools once the agent's profile is known, e.g. local MCP servers under the agent's policy.</summary>
public interface IToolSource
{
    Task<IReadOnlyList<AgentTool>> GetToolsAsync(AgentContext context, CancellationToken cancellationToken);
}

/// <summary>
/// One of the SDK's own tool sources (the local MCP module): the only kind that may bring a tool under a name the SDK keeps
/// for itself (<see cref="AgentTool.ToolSearchName"/>). An app's tools and sources never take those names.
/// </summary>
internal interface ICoreToolSource : IToolSource
{
}

/// <summary>
/// A tool source whose tools can change while the agent runs (a server that adds or drops a tool, a setting that switches
/// a group of tools on or off). The agent asks it again at the start of the next turn, never inside a turn, and settles its
/// tools by the same rules as at start; a tool that went away is refused with "(name) is no longer available."
/// </summary>
public interface IChangingToolSource : IToolSource
{
    /// <summary>Raised, from any thread, when <see cref="IToolSource.GetToolsAsync"/> would now answer differently.</summary>
    event EventHandler? Changed;
}

/// <summary>What a tool source or module can see of the running agent.</summary>
public sealed class AgentContext
{
    internal AgentContext(FadenstackClient? client, Models.AgentProfile profile, Func<IReadOnlyList<Models.AgentClientEvent>, Task> report,
        ILoggerFactory loggerFactory, MachinePolicy? machinePolicy = null, FadenstackAgent? agent = null)
    {
        MachinePolicy = machinePolicy ?? MachinePolicy.None;
        Agent = agent;
        ServerClient = client;
        Profile = profile;
        _report = report;
        LoggerFactory = loggerFactory;
    }

    private readonly Func<IReadOnlyList<Models.AgentClientEvent>, Task> _report;

    /// <summary>
    /// The agent's Fadenstack client. An agent on the person's own endpoint has none: this throws an
    /// <see cref="InvalidOperationException"/> there, and <see cref="ServerClient"/> is the way to ask (sdk/51 F02).
    /// </summary>
    public FadenstackClient Client => ServerClient
        ?? throw new InvalidOperationException("This agent has no Fadenstack server, so it has no server client (ServerClient is null).");

    /// <summary>The agent's Fadenstack client; null for an agent without a server.</summary>
    public FadenstackClient? ServerClient { get; }

    /// <summary>How the agent is connected: for showing or hiding the server's parts, never for deciding security.</summary>
    public AgentConnection Connection => ServerClient is null ? AgentConnection.Standalone : AgentConnection.Governed;

    public Models.AgentProfile Profile { get; }

    /// <summary>What IT set for this machine (<see cref="AgentBuilder.UseMachinePolicy"/>): a module reads its lists, such as the skill folders.</summary>
    public MachinePolicy MachinePolicy { get; }

    /// <summary>The agent itself, for the SDK's own modules that run a Microsoft Agent Framework part for it.</summary>
    internal FadenstackAgent? Agent { get; }

    /// <summary>The agent's logger factory (<see cref="AgentBuilder.UseLogging"/>); a tool source logs through it, content-free.</summary>
    public ILoggerFactory LoggerFactory { get; }

    /// <summary>Reports an event to the server (names and counts, never content).</summary>
    public Task ReportAsync(Models.AgentClientEvent clientEvent) => _report(new[] { clientEvent });
}

/// <summary>
/// A package that plugs into the agent, such as <c>Fadenstack.Mcp</c> or an extension's local PII masking. It is active
/// only when referenced and added to the builder, never by being installed.
/// </summary>
public interface IFadenstackModule
{
    /// <summary>The name an agent profile's <c>required_client_modules</c> uses (<c>pii.local</c>), or null.</summary>
    string? Name { get; }

    void Configure(AgentBuilder builder);
}
