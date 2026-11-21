namespace Fadenstack.Mcp;

/// <summary>Where a local server is, for a host's Tools page.</summary>
public enum McpServerState
{
    /// <summary>Switched off by the person. Nothing runs.</summary>
    Off,

    /// <summary>Starting (or starting again after a crash).</summary>
    Starting,

    /// <summary>Connected; its tools are known.</summary>
    Running,

    /// <summary>Could not start, or stopped for good; <see cref="McpServerStatus.Detail"/> is the last error.</summary>
    Failed,

    /// <summary>
    /// Not allowed here; never started. The agent's policy, with <see cref="McpServerStatus.Detail"/> its reason -- unless
    /// <see cref="McpServerStatus.PlainHttp"/> or <see cref="McpServerStatus.StartRefusal"/> is set: then that rule refused it, not
    /// the policy, and an app's own Tools page names the rule instead of the organisation.
    /// </summary>
    NotAllowed,

    /// <summary>
    /// The program (or its script) is not the one the person added (sdk/51 5.5): another file, other content, or gone. Never
    /// started. <see cref="McpServerStatus.ProgramChange"/> says which; it stays so until the person confirms the new program or
    /// removes the server.
    /// </summary>
    ProgramChanged,
}

/// <summary>
/// What a server says about one of its tools (annotations). A server's word about itself: shown to the person, never
/// used for the tool's class.
/// </summary>
public sealed record McpToolHints(string? Title, bool? ReadOnly, bool? Destructive, bool? Idempotent, bool? OpenWorld);

/// <summary>A tool a server brought, for a host's Tools page. The description is cleaned of hidden characters and capped.</summary>
public sealed record McpToolInfo(string Name, string Description, McpToolHints Hints);

/// <summary>A local server as a host shows it.</summary>
public sealed record McpServerStatus(string Label, McpServerState State)
{
    /// <summary>
    /// The last error (<see cref="McpServerState.Failed"/>), or with <see cref="McpServerState.NotAllowed"/> the policy's reason --
    /// or the refusal's message when <see cref="PlainHttp"/> or <see cref="StartRefusal"/> is set.
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>The first line of the server's instructions: at most 80 characters, hidden characters removed. Null when it has none.</summary>
    public string? Instructions { get; init; }

    /// <summary>The MCP revision the connection runs on (<c>2026-07-28</c>, or <c>2025-11-25</c> and older); null before it is attached.</summary>
    public string? ProtocolVersion { get; init; }

    public IReadOnlyList<McpToolInfo> Tools { get; init; } = Array.Empty<McpToolInfo>();

    /// <summary>The server changed its tools after it was attached (<c>notifications/tools/list_changed</c>), and the new list differs.</summary>
    public bool ToolsChanged { get; init; }

    /// <summary>How often it was started again after a crash.</summary>
    public int Reconnects { get; init; }

    /// <summary>
    /// Why plain http to it was refused (sdk/51 F05), with <see cref="McpServerState.NotAllowed"/>: the app shows its own words for
    /// it, such as "Plain http is not allowed here" for <see cref="McpPlainHttpRefusal.NotAllowed"/>. Null otherwise.
    /// </summary>
    public McpPlainHttpRefusal? PlainHttp { get; init; }

    /// <summary>
    /// Why the program was not started (sdk 0.3.1), with <see cref="McpServerState.NotAllowed"/>: the app shows its own words for it.
    /// Null otherwise.
    /// </summary>
    public McpStartRefusal? StartRefusal { get; init; }

    /// <summary>What differs about the program, with <see cref="McpServerState.ProgramChanged"/>; null otherwise.</summary>
    public McpProgramChange? ProgramChange { get; init; }

    /// <summary>
    /// What kind of failure it was, with <see cref="McpServerState.Failed"/> (sdk 0.3.1-rc.4): a panel names it in its own language,
    /// and <see cref="Detail"/> keeps the English for "Copy details". Null otherwise.
    /// </summary>
    public McpFailure? Failure { get; init; }
}

/// <summary>The kind of a failure to attach, from the error and the errors it was caused by.</summary>
internal static class McpFailures
{
    private static readonly System.Text.RegularExpressions.Regex StatusInMessage =
        new(@"\b([1-5][0-9]{2})\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static McpFailure Of(Exception error)
    {
        var e = error;
        for (var depth = 0; e is not null && depth < 8; e = e.InnerException, depth++)
        {
            switch (e)
            {
                case TimeoutException:
                case OperationCanceledException: // a time limit: the caller's own cancellation is a stop, not a failure
                    return McpFailure.NoAnswer;
                case FileNotFoundException:
                case DirectoryNotFoundException:
                case System.ComponentModel.Win32Exception { NativeErrorCode: 2 or 3 }:
                    return McpFailure.ProgramNotFound;
                case System.Net.Http.HttpRequestException http:
                    return StatusOf(http) switch
                    {
                        401 or 403 => McpFailure.SignInRefused,
                        null => McpFailure.Unreachable, // no answer at all: refused, not found, TLS
                        _ => McpFailure.Other,
                    };
                case System.Net.Sockets.SocketException:
                    return McpFailure.Unreachable;
            }
        }
        return McpFailure.Other;
    }

    private static int? StatusOf(System.Net.Http.HttpRequestException http)
    {
#if NET5_0_OR_GREATER
        if (http.StatusCode is { } status)
        {
            return (int)status;
        }
#endif
        // .NET Framework: EnsureSuccessStatusCode says "Response status code does not indicate success: 401 (Unauthorized)."
        var match = StatusInMessage.Match(http.Message);
        return match.Success && http.Message.IndexOf("status code", StringComparison.OrdinalIgnoreCase) >= 0 ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }
}

/// <summary>Why a server failed (<see cref="McpServerStatus.Failure"/>).</summary>
public enum McpFailure
{
    /// <summary>Something else went wrong; <see cref="McpServerStatus.Detail"/> says what, in English.</summary>
    Other,

    /// <summary>It did not answer in time.</summary>
    NoAnswer,

    /// <summary>Its program was not found (the command and the path).</summary>
    ProgramNotFound,

    /// <summary>It refused the sign-in: its key or token is wrong or missing (401, 403).</summary>
    SignInRefused,

    /// <summary>Its address could not be reached.</summary>
    Unreachable,

    /// <summary>It kept stopping, and was not started again.</summary>
    KeptStopping,

    /// <summary>The person or the app stopped it.</summary>
    Stopped,
}

/// <summary>Raised when a server's status changed, or it was added or removed.</summary>
public sealed class McpServerStatusEventArgs : EventArgs
{
    public McpServerStatusEventArgs(string label, McpServerStatus? status)
    {
        Label = label;
        Status = status;
    }

    public string Label { get; }

    /// <summary>The new status; null when the server was removed.</summary>
    public McpServerStatus? Status { get; }
}

/// <summary>
/// What the module found when it checked a program before a start (sdk/51 5.5): <see cref="Change"/> other than
/// <see cref="McpProgramChange.None"/> when the server was not started; <see cref="Pinned"/> when a server that had no pin has
/// started and was pinned as that start saw it (then <see cref="Change"/> is <see cref="McpProgramChange.None"/>).
/// </summary>
public sealed class McpProgramEventArgs : EventArgs
{
    public McpProgramEventArgs(string label, McpProgramChange change, McpProgramPin? pinned)
    {
        Label = label;
        Change = change;
        Pinned = pinned;
    }

    public string Label { get; }

    public McpProgramChange Change { get; }

    public McpProgramPin? Pinned { get; }
}

/// <summary>A folder (or other root) the host tells servers they may work in. A coordination hint, not a fence.</summary>
public sealed record McpRoot(string Uri, string? Name = null);

/// <summary>The kinds of field a server's question can have.</summary>
public enum McpFieldKind
{
    Text,
    Number,
    Integer,
    Boolean,
    Choice,
}

/// <summary>One option of a <see cref="McpFieldKind.Choice"/> field.</summary>
public sealed record McpChoice(string Value, string Title);

/// <summary>One field of a server's question. All texts are the server's words, cleaned of hidden characters and capped.</summary>
public sealed record McpQuestionField(string Name, string? Title, string? Description, McpFieldKind Kind, bool Required,
    IReadOnlyList<McpChoice> Choices);

/// <summary>
/// A question an MCP server asks the person (elicitation, form mode). <see cref="Server"/> is the label the person gave the
/// server; <see cref="Message"/> and the fields are the server's words. The session and turn are those of the call in flight
/// (empty when the server asks outside a call).
/// </summary>
public sealed record McpQuestion(string SessionId, string TurnId, string Server, string Message, IReadOnlyList<McpQuestionField> Fields);

/// <summary>How the person answered.</summary>
public enum McpAnswerKind
{
    /// <summary>They filled the form in; <see cref="McpAnswer.Values"/> are the values.</summary>
    Accept,

    /// <summary>They said no.</summary>
    Decline,

    /// <summary>They dismissed it without choosing.</summary>
    Cancel,
}

/// <summary>The person's answer to an <see cref="McpQuestion"/>. Values: strings, numbers, booleans, by field name.</summary>
public sealed record McpAnswer(McpAnswerKind Kind, IReadOnlyDictionary<string, object?>? Values = null)
{
    public static McpAnswer Accept(IReadOnlyDictionary<string, object?> values) => new(McpAnswerKind.Accept, values);

    public static McpAnswer Decline() => new(McpAnswerKind.Decline);

    public static McpAnswer Cancel() => new(McpAnswerKind.Cancel);
}

/// <summary>Progress of a running call, for the turn's step line. <see cref="Message"/> is the server's word.</summary>
public sealed record McpProgress(string SessionId, string TurnId, string Server, string Tool, string? Message, float Progress, float? Total);

/// <summary>
/// One call's progress on its way to the host, in order. The MCP specification says a call's progress only grows, but the MCP SDK
/// handles notifications concurrently, so a later one can arrive first: a value below the last one forwarded is dropped, so a
/// host's progress bar never steps back, and the host is called under the gate, so two values that pass it reach it in order.
/// </summary>
internal sealed class McpProgressGate
{
    private readonly object _gate = new();
    private float? _last;

    /// <summary>Calls <paramref name="host"/> with <paramref name="progress"/> unless a later value went on already; true when it did.</summary>
    public bool Forward(McpProgress progress, Action<McpProgress> host)
    {
        lock (_gate)
        {
            if (_last is { } last && progress.Progress < last)
            {
                return false;
            }
            _last = progress.Progress;
            host(progress);
            return true;
        }
    }
}
