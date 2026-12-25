using Fadenstack.Tools;

namespace Fadenstack.Agents;

/// <summary>
/// The one test of what a kept approval for a destructive tool covers (sdk/38 §4.2 and §4.3; owner, 24 and 25 Dec 2026). The keeping
/// (<see cref="FadenstackAgent.AllowWithoutAskingAsync"/>) and every call check the same facts here, so the rule can be changed in one
/// place. It covers a call only where all of these hold:
/// <list type="bullet">
/// <item>the app asked for it and the agent runs on the person's own AI, never with a Fadenstack server (<see cref="FadenstackAgent.KeepsDestructiveApprovals"/>),
/// the agent allows kept approvals at all, and the approvals are in one of the SDK's own stores, which seal them or live in the process;</item>
/// <item>the tool is the app's own (<c>host</c>), destructive, does not reach outside, and neither the tool nor the agent's contract
/// asks every time (any <c>approval</c> but <c>ask</c> and <c>never</c>, spelled so, counts as asking every time);</item>
/// <item>no other of the agent's tools or tool sources offers a tool of that name: the choice is kept by name and the first offer wins
/// it, so a plugin that takes the name of the app's tool can never reach the person's choice. Which host tools may have one is the
/// app's to say: the SDK cannot tell the app's own tools from those of plugins it runs as host tools;</item>
/// <item>nothing holds the call: no administrator's "Ask first", no hook's Ask, no call the gateway holds, no person's own command, and
/// no task another agent handed over (as Bypass, sdk/09 L-58);</item>
/// <item>the person chose it for this tool (<see cref="StoredApprovalKinds.Destructive"/>), before the tool is asked and again after;</item>
/// <item>the tool says this call can be undone (<see cref="AgentTool.Undoable"/>); no answer, a failure or a late answer means it
/// cannot, and the call asks. A deletion that cannot be undone always asks.</item>
/// </list>
/// OWASP Top 10 for LLM Applications 2025, LLM06: a person's approval stays for the calls that cannot be undone; ASVS 5.0 V8: the
/// decision is made in the SDK, from data the device seals, and a card can never create it.
/// </summary>
internal static class KeptDestructiveApprovals
{
    /// <summary>The source of the app's own tools.</summary>
    internal const string HostSource = "host";

    /// <summary>Whether an <c>approval</c> value asks every time: any value but none, <c>ask</c> and <c>never</c> (fail closed).</summary>
    internal static bool AsksEveryTime(string? approval) => approval is not null && approval != "ask" && approval != "never";

    /// <summary>
    /// Whether the store may hold this kind: the SDK's own, which seals it in the file (<see cref="FileApprovalStore"/>) or keeps it in
    /// the process (<see cref="MemoryApprovalStore"/>). A store of the app's own may not seal it, so it counts for nothing there.
    /// </summary>
    internal static bool Keeps(IApprovalStore store) => store is FileApprovalStore or MemoryApprovalStore;

    /// <summary>
    /// Why <paramref name="name"/> cannot have one, from the agent as it is now; null when it can. <paramref name="tool"/>: the tool the
    /// agent offers under that name; <paramref name="contractApproval"/>: what the agent's contract says for that name.
    /// </summary>
    internal static string? Refuses(bool keeps, bool offersAlways, IApprovalStore store, string name, AgentTool? tool, string? contractApproval,
        bool contested)
    {
        if (!keeps)
        {
            return "This agent does not keep approvals for destructive tools: the app did not ask for it, or the agent has a Fadenstack server.";
        }
        if (!offersAlways)
        {
            return "This agent does not allow approvals that are kept.";
        }
        if (!Keeps(store))
        {
            return "The app's own approval store cannot keep this choice: only the SDK's stores seal it.";
        }
        if (tool is null)
        {
            return $"'{name}' is not one of the agent's tools now.";
        }
        if (contested)
        {
            return $"More than one of the agent's tool sources offers '{name}', so a choice kept by its name could reach another tool.";
        }
        if (tool.Source != HostSource)
        {
            return $"'{name}' is not one of the app's own tools.";
        }
        if (tool.Class != ToolClass.Destructive)
        {
            return $"'{name}' is not destructive.";
        }
        if (tool.OpenWorld == true)
        {
            return $"'{name}' reaches outside the organisation.";
        }
        if (AsksEveryTime(tool.Approval) || AsksEveryTime(contractApproval))
        {
            return $"A rule asks before every call of '{name}'.";
        }
        if (tool.Undoable is null)
        {
            return $"'{name}' cannot say whether a call can be undone, and a call that cannot be undone always asks.";
        }
        return null;
    }

    /// <summary>
    /// Whether a kept approval answers this call. <paramref name="held"/>: a rule, a hook, the gateway, the person's own command or a
    /// handed-over task holds it. <paramref name="undoable"/> is asked last, only when everything else holds; null when the tool
    /// cannot say. The kept choice is read before and after it, so one taken back meanwhile does not count.
    /// </summary>
    internal static async Task<bool> CoversAsync(bool keeps, bool offersAlways, IApprovalStore store, string agent, AgentTool? tool,
        string? contractApproval, bool contested, ApprovalRequest request, bool held, Func<Task<bool>>? undoable)
    {
        if (held || undoable is null || request.ToolClass != ToolClass.Destructive || request.Source != HostSource || request.OpenWorld
            || Refuses(keeps, offersAlways, store, request.ToolName, tool, contractApproval, contested) is not null)
        {
            return false;
        }
        return await KeptAsync(store, agent, request.ToolName).ConfigureAwait(false)
            && await undoable().ConfigureAwait(false)
            && await KeptAsync(store, agent, request.ToolName).ConfigureAwait(false);
    }

    private static async Task<bool> KeptAsync(IApprovalStore store, string agent, string tool)
    {
        try
        {
            return (await store.ListAsync(agent).ConfigureAwait(false)).Any(a => a.CoversDestructive(tool));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false; // a store that cannot be read approves nothing
        }
    }
}
