using Fadenstack.Storage;

namespace Fadenstack.Agents;

/// <summary>
/// How often the data in a person's folder was removed while this process runs ("Remove my data", GDPR Art. 17). An answer that is still
/// running when its chat is removed goes on on the screen, but is not written any more: without this the chat came back with its next line,
/// after the person had been told that it is gone. The same holds for the entry of a tool call that was running then and for the record of an
/// AI mark that waited for its time-stamp. Kept for the process, by folder, so it also holds for a second agent of the same person and for the
/// agents of an identity that another agent removes.
/// </summary>
internal static class ChatRemovals
{
    /// <summary>How long a removal waits for lines that are being written at that moment.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private static readonly Dictionary<string, Chats> Folders = new(StringComparer.Ordinal);

    private sealed class Chats
    {
        /// <summary>Removals of every agent's chats, and of one agent's by its safe name.</summary>
        public int All;
        public readonly Dictionary<string, int> Agents = new(StringComparer.Ordinal);

        /// <summary>Lines being written now.</summary>
        public int Writing;

        public int Of(string? agent) => All + (agent is not null && Agents.TryGetValue(FadenstackPaths.SafeName(agent), out var own) ? own : 0);
    }

    /// <summary>
    /// How often the agent's data in <paramref name="folder"/> has been removed so far; without an agent, the data that no single app owns (the
    /// record of tool calls, the records of AI marks), which only goes with the whole folder. 0 without a folder.
    /// </summary>
    internal static int Count(string? folder, string? agent)
    {
        if (folder is null)
        {
            return 0;
        }
        lock (Folders)
        {
            return Of(folder).Of(agent);
        }
    }

    /// <summary>
    /// Writes what belongs to a time with <paramref name="removals"/> removals (<see cref="Count"/>); false, and nothing written, when it was
    /// removed since. Without a folder (a store of the host's own, which a removal leaves) it always writes.
    /// </summary>
    internal static async Task<bool> WriteAsync(string? folder, string? agent, int removals, Func<Task> write)
    {
        if (folder is not null && !Begin(folder, agent, removals))
        {
            return false;
        }
        try
        {
            await write().ConfigureAwait(false);
            return true;
        }
        finally
        {
            if (folder is not null)
            {
                End(folder);
            }
        }
    }

    /// <summary>The same for a write that does not wait.</summary>
    internal static bool Write(string? folder, string? agent, int removals, Action write)
    {
        if (folder is not null && !Begin(folder, agent, removals))
        {
            return false;
        }
        try
        {
            write();
            return true;
        }
        finally
        {
            if (folder is not null)
            {
                End(folder);
            }
        }
    }

    private static bool Begin(string folder, string? agent, int removals)
    {
        lock (Folders)
        {
            var chats = Of(folder);
            if (removals != chats.Of(agent))
            {
                return false;
            }
            chats.Writing++;
            return true;
        }
    }

    private static void End(string folder)
    {
        lock (Folders)
        {
            Of(folder).Writing--;
            Monitor.PulseAll(Folders);
        }
    }

    /// <summary>
    /// The chats of <paramref name="agents"/> (null: of all) in <paramref name="folder"/> are about to go: from here on nothing of a turn that
    /// already runs is written, and the lines being written now are finished first, so the removal takes them too.
    /// </summary>
    internal static void Removing(string folder, IEnumerable<string>? agents)
    {
        lock (Folders)
        {
            var chats = Of(folder);
            if (agents is null)
            {
                chats.All++;
            }
            else
            {
                foreach (var agent in agents.Select(FadenstackPaths.SafeName).Distinct(StringComparer.Ordinal))
                {
                    chats.Agents[agent] = (chats.Agents.TryGetValue(agent, out var own) ? own : 0) + 1;
                }
            }
            var until = DateTime.UtcNow + Patience;
            while (chats.Writing > 0 && until - DateTime.UtcNow is { } left && left > TimeSpan.Zero)
            {
                Monitor.Wait(Folders, left);
            }
        }
    }

    private static Chats Of(string folder)
    {
        var key = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Folders.TryGetValue(key, out var chats))
        {
            Folders[key] = chats = new Chats();
        }
        return chats;
    }
}
