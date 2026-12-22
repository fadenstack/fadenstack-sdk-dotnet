using Fadenstack.Storage;
using Microsoft.Extensions.Logging;

namespace Fadenstack.Agents;

/// <summary>
/// Adopts the sessions, approvals and preferences (the thinking level) an older SDK kept in the shared data folder: the first
/// user the SDK learns of on a device, before any user has a folder of their own, gets them. Once any user folder exists nothing moves again --
/// one person's data must never go to another. The standalone principal (sdk/51 F02, the data guard) never adopts them, and
/// its folder does not count as a user's: a governed person signing in later still gets their older chats, and a standalone
/// start never takes them. A server's person (<see cref="FadenstackPaths.ServerUserId"/>) does not adopt them either: nothing records which
/// server they came from, so they go aside whole and unopened (<c>users/aside.&lt;time&gt;.shared</c>), the person is told, and "Remove my data"
/// offers them (OWASP ASVS 5.0 V8.2.2).
/// </summary>
internal static class UserDataMigration
{
    // The preferences last: they hold no content, so a move that fails there still leaves the chats and approvals moved.
    private static readonly string[] Folders = { "sessions", "approvals", "preferences" };

    /// <summary>Moves them for <paramref name="userId"/>, and logs the result (folder count or failure kind; never the user or a path).</summary>
    internal static void Adopt(string userId, ILogger logger)
    {
        if (FadenstackPaths.IsStandaloneUser(userId))
        {
            return;
        }
        try
        {
            var legacy = Folders.Select(f => Path.Combine(FadenstackPaths.DataRoot, f)).Where(Directory.Exists).ToList();
            var users = Path.Combine(FadenstackPaths.DataRoot, "users");
            if (legacy.Count == 0 || (Directory.Exists(users)
                && Directory.EnumerateDirectories(users).Any(d => !FadenstackPaths.IsStandaloneFolder(Path.GetFileName(d)))))
            {
                return;
            }
            if (FadenstackPaths.TryServerUser(userId, out _, out _))
            {
                PersonFolderPreparer.SetAsideShared(FadenstackPaths.Data("users"), legacy);
                PersonFolderPreparer.FlagNotice(FadenstackPaths.User(userId));
                Log.DataSetAside(logger, legacy.Count);
                return;
            }
            var partition = FadenstackPaths.User(userId);
            foreach (var folder in legacy)
            {
                Directory.Move(folder, Path.Combine(partition, Path.GetFileName(folder)));
            }
            Log.DataAdopted(logger, legacy.Count);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.DataAdoptionFailed(logger, e.GetType().Name);
        }
    }
}
