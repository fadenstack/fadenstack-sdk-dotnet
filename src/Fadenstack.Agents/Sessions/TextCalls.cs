using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Fadenstack.Agents.Sessions;

/// <summary>A tool call a model wrote as text instead of making it (sdk 0.3.1-rc.4; the .lb3 demo, gpt-oss in Ollama): how to tell, and the note it is asked again with.</summary>
internal static class TextCalls
{
    /// <summary>The note a round is asked again with when its reply was a tool's arguments written as text (rc.4; the .lb3 demo, gpt-oss).</summary>
    internal static string Note(string tool) =>
        $"[Note from the app, not from the person: your last reply was the arguments for {(tool.Length == 0 ? "a tool" : tool)} written as text, not a call. To use the tool, call it; to answer, write your answer for the person.]";

    /// <summary>
    /// Whether a reply is a tool call written as text (the .lb3 demo, 21 Nov: gpt-oss in Ollama wrote find_files' arguments as its answer):
    /// its whole text is one JSON object whose keys fit one offered tool's parameters (all its required ones, no others), or a call's
    /// envelope (<c>{"name": "&lt;an offered tool&gt;", "arguments": {...}}</c>). The tool's name, empty when two tools fit; null when it is no such call.
    /// </summary>
    internal static string? Find(string text, IList<AITool>? tools)
    {
        var trimmed = text.Trim();
        if (tools is not { Count: > 0 } || trimmed.Length < 2 || trimmed[0] != '{' || trimmed[trimmed.Length - 1] != '}')
        {
            return null;
        }
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(trimmed);
        }
        catch (JsonException)
        {
            return null;
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && (root.TryGetProperty("arguments", out var args) || root.TryGetProperty("parameters", out args))
                && args.ValueKind is JsonValueKind.Object or JsonValueKind.String
                && tools.FirstOrDefault(t => t.Name == name.GetString()) is { } named)
            {
                return named.Name;
            }
            var keys = new HashSet<string>(root.EnumerateObject().Select(p => p.Name), StringComparer.Ordinal);
            if (keys.Count == 0)
            {
                return null;
            }
            string? match = null;
            foreach (var tool in tools.OfType<AIFunction>())
            {
                var schema = tool.JsonSchema;
                if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var parameters = new HashSet<string>(properties.EnumerateObject().Select(p => p.Name), StringComparer.Ordinal);
                var required = schema.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.Array
                    ? r.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                    : new List<string>();
                if (keys.IsSubsetOf(parameters) && required.All(keys.Contains))
                {
                    if (match is not null)
                    {
                        return ""; // two tools fit: a call written as text, whose is unsure
                    }
                    match = tool.Name;
                }
            }
            return match;
        }
    }
}
