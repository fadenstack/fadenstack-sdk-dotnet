using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fadenstack.Agents;
using Fadenstack.Auth;
using Fadenstack.Http;
using Fadenstack.Models;
using Fadenstack.Storage;

namespace Fadenstack.Provenance;

/// <summary>
/// The last marking rule each server gave, as it gave it, by server address and agent, in the person's own folder
/// (<c>provenance/policies.json</c>): used when the rule cannot be read, so an organisation's rule holds while its server does not
/// answer (056). "Remove my data" takes it with the person's folder, "Export my data" carries it. Device data stays per user
/// (ASVS 5.0 V8.2.2): a person a server names no user for keeps no rule on the device. TS: <c>KeptPolicies</c>.
/// </summary>
internal static class KeptPolicies
{
    /// <summary>The file in the person's <c>provenance</c> folder.</summary>
    internal const string FileName = "policies.json";

    /// <summary>At most this many servers and agents are kept; the earliest go first.</summary>
    private const int MaxKept = 64;

    /// <summary>
    /// The server a rule is kept for: the address its sign-in is kept under (the API's address, else the server's), normalised (scheme
    /// and host in lower case, the host in ASCII, no default port, no trailing slash), and the agent. Null without an address. The
    /// TypeScript SDK's <c>policyServerKey</c> gives the same.
    /// </summary>
    internal static string? ServerKey(FadenstackClientOptions options, string agent)
    {
        if ((options.ApiUrl ?? options.ServerUrl) is not { IsAbsoluteUri: true } url)
        {
            return null;
        }
        var port = url.IsDefaultPort ? "" : ":" + url.Port.ToString(CultureInfo.InvariantCulture);
        return url.Scheme.ToLowerInvariant() + "://" + url.IdnHost.ToLowerInvariant() + port + url.AbsolutePath.TrimEnd('/') + "|" + (options.Agent ?? agent);
    }

    /// <summary>The rule kept for <paramref name="server"/> in the person's folder; null when there is none, or it cannot be read.</summary>
    internal static ProvenancePolicy? Read(string userId, string server)
    {
        try
        {
            return ReadAll(PathOf(userId)) is { } all && all[server] is JsonObject kept
                ? kept.Deserialize<ProvenancePolicy>(FadenstackJson.Options)
                : null;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null; // what was kept is read as the server's answer is: a damaged one is as if none was kept
        }
    }

    /// <summary>
    /// Keeps <paramref name="policy"/> for <paramref name="server"/>, unless the person's data was removed since it was read (their count of
    /// removals was <paramref name="removals"/> then): a removed person's rule does not come back (GDPR Art. 17). Never throws.
    /// </summary>
    internal static void Keep(string userId, int removals, string server, ProvenancePolicy policy)
    {
        try
        {
            ChatRemovals.Write(FadenstackPaths.UserFolder(userId), null, removals, () =>
            {
                var path = PathOf(userId);
                var all = ReadAll(path) ?? new JsonObject();
                all.Remove(server); // the latest goes last, so the earliest go first
                all[server] = JsonNode.Parse(JsonSerializer.Serialize(policy, FadenstackJson.Options));
                while (all.Count > MaxKept)
                {
                    all.Remove(all.First().Key);
                }
                var folder = FadenstackPaths.User(userId, "provenance");
                SecretProtection.WriteOwnerOnly(Path.Combine(folder, FileName), Encoding.UTF8.GetBytes(all.ToJsonString()));
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // not kept: the rule in use is still the one read
        }
    }

    private static string PathOf(string userId) => Path.Combine(FadenstackPaths.UserFolder(userId), "provenance", FileName);

    private static JsonObject? ReadAll(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
