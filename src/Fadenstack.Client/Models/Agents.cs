using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Fadenstack.Tools;

namespace Fadenstack.Models;

/// <summary>What the SDK caches about its agent (<c>GET /v1/agents/{agent}/profile</c>): never its instructions.</summary>
public sealed record AgentProfile
{
    public string Id { get; init; } = "";
    public string Slug { get; init; } = "";
    public string Name { get; init; } = "";
    public int? Version { get; init; }

    /// <summary>A maintainer's draft, not the published version.</summary>
    public bool Draft { get; init; }

    public string? Model { get; init; }

    /// <summary>Whether the agent's model sees pictures: true, false, or null when nobody said.</summary>
    public bool? Vision { get; init; }

    /// <summary>
    /// The model's context window in tokens (core 0.7.2's <c>context_length</c>, the smallest over its instances; in standalone mode the
    /// endpoint check's), or null when nobody knows it. The history budget follows it (sdk 0.3.1-rc.4). TypeScript: <c>AgentProfile.contextLength</c>.
    /// </summary>
    public int? ContextLength { get; init; }

    /// <summary>
    /// The model reasons even when told not to (standalone: the endpoint check's <c>ThinksWhenOff</c>, gpt-oss for one), or null when
    /// nobody knows. The answer's reserve in the history budget is then the one for reasoning, 8,192 tokens (sdk 0.3.1-rc.4).
    /// TypeScript: <c>AgentProfile.thinksWhenOff</c>.
    /// </summary>
    public bool? ThinksWhenOff { get; init; }

    /// <summary>Whether the server has an image model the agent's tools can use.</summary>
    public bool Images { get; init; }

    /// <summary>
    /// Whether the organisation has the agent turned on (the profile's <c>enabled</c>, core 0.7.1). True when the key is missing, as from an
    /// older server. False: every other agent route is refused (<see cref="ErrorCodes.AgentDisabled"/>);
    /// <c>FadenstackAgent.TurnedOff</c> says it for the app. TypeScript: <c>AgentProfile.enabled</c>.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Whether the user can pick skills for a message (<see cref="Resources.AgentResource.ListSkillsAsync"/>): the server
    /// runs the skills module.
    /// </summary>
    public bool Skills { get; init; }

    public string? InstructionsSha256 { get; init; }

    /// <summary>The tools the host application may offer; any other tool is refused.</summary>
    public List<ToolContractEntry> HostToolContract { get; init; } = new();

    public List<string>? ServerTools { get; init; }

    /// <summary>
    /// The SDK's own tools the server knows for this tenant and agent (<c>sdk_tools</c>, core 0.7.5), with the server's class for each:
    /// core's defaults and what an administrator accepted. Empty from an older server. A class here never skips or answers a server's
    /// ask. TypeScript: <c>AgentProfile.sdkTools</c>.
    /// </summary>
    [JsonConverter(typeof(ProfileSdkToolsConverter))]
    public IReadOnlyList<ProfileSdkTool> SdkTools
    {
        get => _sdkTools;
        init => _sdkTools = value ?? Array.Empty<ProfileSdkTool>();
    }

    private readonly IReadOnlyList<ProfileSdkTool> _sdkTools = Array.Empty<ProfileSdkTool>();

    public LocalMcpSettings LocalMcp { get; init; } = new();

    /// <summary>
    /// Whether the agent may load skills kept on this device (<c>local_skills</c>, core 0.7.1 F01): <c>disable</c> unless the
    /// administrator allowed them.
    /// </summary>
    public LocalSkillsSettings LocalSkills { get; init; } = new();

    /// <summary>
    /// Whether the agent may use the skills its app ships with (<c>builtin_skills</c>, sdk 0.3.1; owner's decision O-6 of 25 Nov): on unless
    /// the administrator set <c>disable</c>, also on a server that does not send it yet. Separate from <see cref="LocalSkills"/>. TypeScript:
    /// <c>AgentProfile.builtinSkills</c>. <c>"builtin_skills": null</c> reads as absent (allow).
    /// </summary>
    public BuiltinSkillsSettings BuiltinSkills
    {
        get => _builtinSkills;
        init => _builtinSkills = value ?? new();
    }

    private readonly BuiltinSkillsSettings _builtinSkills = new();

    public ToolModeSettings ToolModes { get; init; } = new();

    /// <summary>
    /// What the agent's approval card may offer: its standing approvals, the longest grant, the classes a grant may
    /// cover. Null from a server without grants (no <c>approval_scopes.grant</c> in <see cref="Features"/>).
    /// </summary>
    public ApprovalSettings? Approvals { get; init; }

    public Dictionary<string, JsonElement>? Ui { get; init; }
    public Dictionary<string, JsonElement>? Extensions { get; init; }

    /// <summary>SDK modules the agent needs (e.g. <c>pii.local</c>, from an extension); the SDK refuses to run without them.</summary>
    public List<string> RequiredClientModules { get; init; } = new();

    public string Edition { get; init; } = "community";
    public List<string> Features { get; init; } = new();

    /// <summary>The signed-in user's own settings, shared by all their clients and the console.</summary>
    public UserSettings User { get; init; } = new();

    /// <summary>
    /// Who the agent's token is for. Null from an older gateway, or when it names no tenant, user and agent: the user is
    /// never inferred from the token.
    /// </summary>
    [JsonConverter(typeof(AgentPrincipalConverter))]
    public AgentPrincipal? Principal { get; init; }

    /// <summary>How long and how many sessions the server lets a device keep (<c>local_retention</c>); null when it sets none.</summary>
    [JsonConverter(typeof(LocalRetentionConverter))]
    public LocalRetention? LocalRetention { get; init; }
}

/// <summary>One of the SDK's own tools the server knows (the profile's <c>sdk_tools</c>): its class is the server's, never the declared one.</summary>
public sealed record ProfileSdkTool
{
    public string Name { get; init; } = "";

    /// <summary>The server's class; <see cref="ToolClass.Unknown"/> for a word this SDK does not know.</summary>
    public ToolClass Class { get; init; } = ToolClass.Unknown;

    /// <summary>Whether it reaches outside the organisation; null when the server does not say.</summary>
    public bool? OpenWorld { get; init; }

    /// <summary><c>default</c> (core's) or <c>accepted</c> (an administrator accepted the SDK's declaration); another word is kept as it is.</summary>
    public string Source { get; init; } = "";
}

/// <summary>
/// Reads <c>sdk_tools</c> defensively (OWASP ASVS 5.0 V2.2.1): at most <see cref="SdkToolLimits.Entries"/> entries are read, and one that
/// is not an object with a name of the server's form is left out. Anything that is not a list reads as none.
/// </summary>
internal sealed class ProfileSdkToolsConverter : JsonConverter<IReadOnlyList<ProfileSdkTool>>
{
    // \z, not $: $ would take a name with a line break at its end.
    private static readonly Regex Name = new("^[a-z][a-z0-9_]{0,63}\\z", RegexOptions.CultureInvariant);

    public override IReadOnlyList<ProfileSdkTool> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<ProfileSdkTool>();
        }
        var tools = new List<ProfileSdkTool>();
        foreach (var entry in root.EnumerateArray().Take(SdkToolLimits.Entries))
        {
            if (entry.ValueKind != JsonValueKind.Object || Text(entry, "name") is not { } name || !Name.IsMatch(name))
            {
                continue;
            }
            tools.Add(new ProfileSdkTool
            {
                Name = name,
                Class = ToolModes.ParseClass(Text(entry, "class")),
                OpenWorld = entry.TryGetProperty("open_world", out var open) && open.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? open.GetBoolean() : null,
                Source = Text(entry, "source") ?? "",
            });
        }
        return tools;
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<ProfileSdkTool> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var tool in value)
        {
            writer.WriteStartObject();
            writer.WriteString("name", tool.Name);
            writer.WriteString("class", tool.Class.ToWire());
            if (tool.OpenWorld is { } open)
            {
                writer.WriteBoolean("open_world", open);
            }
            writer.WriteString("source", tool.Source);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static string? Text(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>The limits on local sessions a server sets; a limit it leaves out, or states invalidly, is null (none).</summary>
public sealed record LocalRetention
{
    public int? MaxAgeDays { get; init; }
    public int? MaxSessions { get; init; }
}

/// <summary>Reads <c>local_retention</c>: only positive whole numbers count; null when no limit is left.</summary>
internal sealed class LocalRetentionConverter : JsonConverter<LocalRetention?>
{
    public override LocalRetention? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        int? Limit(string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number > 0
                ? number : null;
        var (days, sessions) = (Limit("max_age_days"), Limit("max_sessions"));
        return days is null && sessions is null ? null : new LocalRetention { MaxAgeDays = days, MaxSessions = sessions };
    }

    public override void Write(Utf8JsonWriter writer, LocalRetention? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartObject();
        if (value.MaxAgeDays is { } days)
        {
            writer.WriteNumber("max_age_days", days);
        }
        if (value.MaxSessions is { } sessions)
        {
            writer.WriteNumber("max_sessions", sessions);
        }
        writer.WriteEndObject();
    }
}

/// <summary>The tenant, user and agent a token stands for (<c>principal</c> in the profile), and the device it was issued to.</summary>
public sealed record AgentPrincipal
{
    public string TenantId { get; init; } = "";

    /// <summary>
    /// The user as the SDK keeps it on the device: for a server's user <c>s.&lt;server key&gt;.&lt;the id the server gave&gt;</c> once the SDK has
    /// read the profile or a check's answer (<see cref="Storage.FadenstackPaths.ServerUserId"/>), so two servers that give the same id keep
    /// apart; for the own AI <c>standalone</c> or <c>standalone:&lt;name&gt;</c>. An app passes it to the per-person stores
    /// (<c>McpServerStore.ForUser</c>, <c>WebSearchStore.ForUser</c>, <c>McpHost.UseUserAsync</c>, <see cref="Storage.FadenstackPaths.UserFolder"/>).
    /// </summary>
    public string UserId { get; init; } = "";

    /// <summary>The user id as the server gave it, for showing or for asking that server; null for the own AI. Never a folder's or a store's key.</summary>
    public string? ServerUserId { get; init; }

    public string AgentId { get; init; } = "";
    public string? DeviceId { get; init; }
}

/// <summary>Reads <c>principal</c>: null unless tenant, user and agent are all non-empty strings.</summary>
internal sealed class AgentPrincipalConverter : JsonConverter<AgentPrincipal?>
{
    public override AgentPrincipal? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        string? Text(string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
        var (tenant, user, agent) = (Text("tenant_id"), Text("user_id"), Text("agent_id"));
        return tenant is null || user is null || agent is null
            ? null
            : new AgentPrincipal { TenantId = tenant, UserId = Storage.FadenstackPaths.GovernedUserId(user), AgentId = agent, DeviceId = Text("device_id") };
    }

    public override void Write(Utf8JsonWriter writer, AgentPrincipal? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartObject();
        writer.WriteString("tenant_id", value.TenantId);
        writer.WriteString("user_id", value.UserId);
        writer.WriteString("agent_id", value.AgentId);
        writer.WriteString("device_id", value.DeviceId);
        writer.WriteEndObject();
    }
}

/// <summary>
/// What every client of a user shares (<c>user</c> in the profile; <see cref="Resources.AgentResource.SetUserLanguageAsync"/>
/// changes it).
/// </summary>
public sealed record UserSettings
{
    /// <summary>The language the user picked, in any client or the console (a BCP 47 tag); null: each client follows its host.</summary>
    public string? Language { get; init; }
}

/// <summary>One tool of an agent's host tool contract.</summary>
public sealed record ToolContractEntry
{
    public string Name { get; init; } = "";

    /// <summary><c>read</c>, <c>write</c> or <c>destructive</c>: the tool's class. Absent: unknown.</summary>
    public string? Risk { get; init; }

    [JsonPropertyName("schema_sha256")]
    public string? SchemaSha256 { get; init; }

    public string? Approval { get; init; }

    /// <summary>
    /// The JSON pointer (RFC 6901, e.g. <c>/path</c>) to the argument that names where a call acts; with
    /// <see cref="TargetType"/>. A grant for a stretch of work covers a tool's calls only in the places it names.
    /// </summary>
    public string? TargetArgument { get; init; }

    /// <summary><c>document</c>, <c>folder</c>, <c>site</c>, <c>app</c> or <c>desk</c>: what kind of place it names.</summary>
    public string? TargetType { get; init; }
}

/// <summary>What the agent's approval card may offer (the profile's <c>approvals</c>).</summary>
public sealed record ApprovalSettings
{
    /// <summary>
    /// The standing approvals the agent allows -- <c>chat</c>, <c>time</c>, <c>grant</c>, <c>always</c> -- or null:
    /// any of them.
    /// </summary>
    public List<string>? Standing { get; init; }

    /// <summary>The longest grant the agent allows, in minutes.</summary>
    public int LongestGrantMinutes { get; init; } = 120;

    /// <summary>The classes a grant may cover: <c>read</c>, <c>write</c>, or both.</summary>
    public List<string> GrantClasses { get; init; } = new() { "read", "write" };

    /// <summary>Whether the agent allows the standing approval <paramref name="kind"/> (<c>chat</c>, <c>time</c>...).</summary>
    public bool Allows(string kind) => Standing is null || Standing.Contains(kind);

    /// <summary>
    /// Bypass, as the server offers it to this client (sdk/40 A3): only to a client that announced it
    /// (<c>X-Faden-Client-Supports</c>); null from a server without Bypass.
    /// </summary>
    public BypassSettings? Bypass { get; init; }
}

/// <summary>Whether a person may choose Bypass with the agent now, and what its confirmation says (sdk/09 L-57, L-58).</summary>
public sealed record BypassSettings
{
    /// <summary>The organisation allows it, the agent's version goes up to it, and no ceiling is lower.</summary>
    public bool Allowed { get; init; }

    /// <summary>The longest a Bypass may run, in minutes.</summary>
    public int LongestMinutes { get; init; } = 120;

    /// <summary>
    /// What the server records of every call under it, as an administrator may set it (sdk/09 L-60): <c>decisions</c>
    /// (which tool ran, when, where), <c>calls</c> (also the arguments, after the PII masking; the default) or
    /// <c>results</c> (also a short summary of each result). The confirmation says it in plain words.
    /// </summary>
    public string Evidence { get; init; } = "calls";

    /// <summary>
    /// Switching it on needs a fresh sign-in in the browser (sdk/41): offered only to a client that announces
    /// <c>bypass.step_up</c>, so a server that sets <see cref="Allowed"/> sends this too.
    /// </summary>
    public StepUpSettings? StepUp { get; init; }
}

/// <summary>The second sign-in before Bypass (sdk/41; OWASP ASVS 5.0 7.5.3), as the server describes it.</summary>
public sealed record StepUpSettings
{
    /// <summary>Always true: no setting switches it off.</summary>
    public bool Required { get; init; } = true;

    /// <summary>How old the sign-in may be when the gateway makes the grant, in seconds (300).</summary>
    public int MaxAge { get; init; } = 300;

    /// <summary>Where the app starts one (the backend's <c>/api/agent-tokens/step-ups</c>).</summary>
    public string Start { get; init; } = "/api/agent-tokens/step-ups";
}

public sealed record LocalMcpSettings
{
    /// <summary><c>disable</c> (default) or <c>allow</c>; another mode needs a policy that knows it (<c>ILocalMcpPolicy</c> in Fadenstack.Mcp).</summary>
    public string Mode { get; init; } = "disable";

    /// <summary>The user's developer mode: any local MCP server, for themselves.</summary>
    public bool DeveloperMode { get; init; }

    /// <summary>
    /// Plain http to MCP servers on the local network (sdk/51 F05; core 0.7.1rc19): <c>allow</c>, or <c>deny</c> (the default).
    /// Only exactly <c>allow</c> allows; absent (an older core) or anything else denies, and developer mode does not override it.
    /// The person's switch per server is still needed.
    /// </summary>
    public string PlainHttp { get; init; } = "deny";
}

/// <summary>The profile's <c>builtin_skills</c>: the skills an app ships inside itself.</summary>
public sealed record BuiltinSkillsSettings
{
    /// <summary>
    /// <c>allow</c> (default, also when the server does not send it, and for <c>"mode": null</c>) or <c>disable</c>; any other text counts as
    /// <c>disable</c>.
    /// </summary>
    public string Mode
    {
        get => _mode;
        init => _mode = value ?? "allow";
    }

    private readonly string _mode = "allow";
}

/// <summary>The profile's <c>local_skills</c>: the same shape as <c>local_mcp</c>.</summary>
public sealed record LocalSkillsSettings
{
    /// <summary><c>disable</c> (default) or <c>allow</c>; anything else is <c>disable</c>.</summary>
    public string Mode { get; init; } = "disable";

    /// <summary>The user's developer mode: any local skill, for themselves.</summary>
    public bool DeveloperMode { get; init; }
}

public sealed record ToolModeSettings
{
    /// <summary>What a session starts in: the agent's default level (<c>ask</c> unless its author set another).</summary>
    public string Default { get; init; } = "ask";

    /// <summary>
    /// The most this user may pick for this agent, if the server sets a limit: the narrowest of the agent's highest level
    /// and the organisation's ceilings.
    /// </summary>
    public string? Ceiling { get; init; }

    /// <summary>The agent's highest level, as its author set it (<c>auto</c> unless set); null from an older server.</summary>
    public string? Max { get; init; }

    public bool OpenWorldEnforced { get; init; }
}

/// <summary><c>GET /v1/features</c>: the server's edition and features.</summary>
public sealed record ServerFeatures
{
    public string Edition { get; init; } = "community";
    public List<string> Features { get; init; } = new();
}
