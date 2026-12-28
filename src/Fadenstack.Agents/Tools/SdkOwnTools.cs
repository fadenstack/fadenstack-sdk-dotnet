using System.Text;
using System.Text.Json;
using Fadenstack.Models;
using Fadenstack.Tools;
using Microsoft.Extensions.AI;

namespace Fadenstack.Agents;

/// <summary>
/// What the SDK says about one of its own tools in the manifest's <c>sdk_tools</c>: its class and a constant English description and
/// schema. The server's manifest hash covers them, so they never follow the servers or agents a computer has, and are never translated.
/// </summary>
internal sealed record SdkDeclaration(ToolClass Class, string Description, JsonElement Parameters)
{
    /// <summary>The tool's own description and schema, for a tool whose text does not change.</summary>
    internal static SdkDeclaration Of(AIFunction function, ToolClass toolClass = ToolClass.Read) =>
        new(toolClass, function.Description, function.JsonSchema);
}

/// <summary>
/// The SDK's own tools the manifest declares (<c>sdk_tools</c>). A declaration gives a tool no class: the server classifies, and only its
/// administrators accept one (OWASP ASVS 5.0 V8.3.1). TS: <c>declareSdkTools</c>.
/// </summary>
internal static class SdkOwnTools
{
    /// <summary>
    /// The names a declaration may carry: only names the SDK keeps for itself (<see cref="AgentTool.ReservedNames"/>). The server gives an
    /// accepted name its class for this agent, whoever sends a tool of that name; a reserved name only ever reaches the SDK's own tool, as the
    /// builder refuses it for an app's tool and app sources and local MCP servers leave it out (OWASP ASVS 5.0 V8.3.1). A tool also has to
    /// be one the SDK made (<see cref="AgentTool.Declaration"/>), and a name the SDK offers no tool under is never declared. <c>delegate</c>,
    /// <c>update_plan</c> and <c>ask_person</c> are declared once they are reserved too.
    /// </summary>
    internal static IReadOnlyList<string> Names => AgentTool.ReservedNames;

    /// <summary>Scripts of skills stay off: never declared (the server refuses the whole manifest with it).</summary>
    private const string Never = "run_skill_script";

    /// <summary>
    /// The manifest's <c>sdk_tools</c>: the SDK's own tools among <paramref name="tools"/>, sorted by name, without one that is also a tool
    /// of the app (<paramref name="appTools"/>: the server refuses a name in both). Nothing is filtered by what the server already knows. A
    /// tool over the server's limits is left out and reported by name and reason, so one entry never costs the whole manifest. Null when
    /// there is none.
    /// </summary>
    internal static IReadOnlyList<ManifestSdkTool>? Declare(IReadOnlyList<AgentTool> tools, IEnumerable<string> appTools,
        Action<string, string> leftOut)
    {
        var app = new HashSet<string>(appTools, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<ManifestSdkTool>(); // at most one per name of Names, so far below the server's 50
        foreach (var tool in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            if (tool.Declaration is not { } declared || tool.Name == Never || !Names.Contains(tool.Name, StringComparer.Ordinal)
                || app.Contains(tool.Name) || !seen.Add(tool.Name))
            {
                continue;
            }
            if (Problem(declared) is { } reason)
            {
                leftOut(tool.Name, reason);
                continue;
            }
            entries.Add(new ManifestSdkTool
            {
                Name = tool.Name, Class = declared.Class, OpenWorld = tool.OpenWorld, Description = declared.Description,
                Parameters = declared.Parameters.ValueKind == JsonValueKind.Object ? declared.Parameters : null,
            });
        }
        return entries.Count == 0 ? null : entries;
    }

    /// <summary>Why a declaration is over the server's limits; null when it fits.</summary>
    internal static string? Problem(SdkDeclaration declared) =>
        declared.Description.Length > SdkToolLimits.Description ? "description_too_long"
        : declared.Parameters.ValueKind == JsonValueKind.Object
            && Encoding.UTF8.GetByteCount(CommandJson.Of(declared.Parameters)) > SdkToolLimits.ParametersBytes ? "parameters_too_large"
        : null;
}
