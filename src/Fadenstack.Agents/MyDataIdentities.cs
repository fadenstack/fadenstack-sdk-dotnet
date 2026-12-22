using Fadenstack.Storage;

namespace Fadenstack.Agents;

/// <summary>
/// Another identity on this device, in this OS account, that keeps Fadenstack data: the person's own AI, or an account on a server
/// (owner, 20 Nov 2026: "Remove my data" also offers them, none ticked). <see cref="FadenstackAgent.MyDataIdentitiesAsync"/> lists
/// them; <see cref="FadenstackAgent.DeleteMyDataAsync(DataScope, IReadOnlyCollection{MyDataIdentity}, CancellationToken)"/> removes
/// the data of those the person ticked. A panel never names one by its user name or id: it says "Your own AI", the server's address
/// (<see cref="Server"/>), or "An earlier server connection" when no app recorded an address (data from before 0.3.1). The device
/// cannot tell whether another identity is the same person, so nothing of it goes without its tick.
/// </summary>
public sealed record MyDataIdentity
{
    internal MyDataIdentity(string folder) => Folder = folder;

    /// <summary>Its folder below the data root's <c>users</c> (derived from the user's id: never shown, never taken from outside a listing).</summary>
    internal string Folder { get; }

    /// <summary>The person's own AI (standalone mode): the folder of this OS account's own AI.</summary>
    public bool IsOwnAi { get; init; }

    /// <summary>
    /// Earlier data the SDK set aside unopened (<c>aside.*</c>) or leaves unopened (a folder more than one sign-in may share): it may belong
    /// to another sign-in, so the device cannot name whose it is. It is its own choice, never ticked when the list opens, and a removal takes
    /// the whole of it, in either scope. <see cref="Server"/> is null.
    /// </summary>
    public bool IsSetAside { get; init; }

    /// <summary>Which own-AI person it is (<see cref="LocalProfileOptions.Person"/>), so the app can show its own name for it; null for the first one and for a server's.</summary>
    public string? Person { get; init; }

    /// <summary>
    /// The server the identity uses, as an app on 0.3.1 or later recorded it (the address the app connects to; a host forgets that
    /// identity's kept sign-in with it, <see cref="Auth.AgentTokenProvider.ForgetAsync"/>). Null for the own AI and for older data.
    /// </summary>
    public Uri? Server { get; init; }

    /// <summary>Its chats in the scope it was listed for: this app's agents' (<see cref="DataScope.ThisApp"/>) or every app's.</summary>
    public int Chats { get; init; }

    /// <summary>When an app last started for it, as its records say; else when its chats were last written; null when neither is known.</summary>
    public DateTimeOffset? LastSeen { get; init; }

    /// <summary>
    /// This app's agents for that identity: those its records name and those with data there (their slugs). A host forgets their kept
    /// sign-ins with <see cref="Server"/>; an agent can be signed in without a chat, so the records count too.
    /// </summary>
    public IReadOnlyList<string> Agents { get; init; } = Array.Empty<string>();

    /// <summary>
    /// The identity's server is the one the identity in use connects to: a kept sign-in is keyed by the server and the agent, not by
    /// the person, so forgetting this identity's would sign the person out of the identity in use. A host skips its sign-ins.
    /// </summary>
    public bool SharesSignInWithCurrent { get; init; }
}

/// <summary>
/// What a host's own removal (<see cref="AgentBuilder.UseHostDataRemoval"/>) is told:
/// the scope, and the other identities the person ticked, whose data the SDK has just removed. A host that keeps something per
/// identity (a sign-in per server) removes theirs too: <see cref="Auth.AgentTokenProvider.ForgetAsync"/> with each one's
/// <see cref="MyDataIdentity.Server"/> and <see cref="MyDataIdentity.Agents"/>, but not for one that
/// <see cref="MyDataIdentity.SharesSignInWithCurrent"/>: that sign-in is the one in use.
/// </summary>
public sealed record HostDataRemoval(DataScope Scope, IReadOnlyList<MyDataIdentity> OtherIdentities);

/// <summary>
/// The other identities' folders below the data root's <c>users</c>: listed by what is on the disk, and removed only by a name that a
/// fresh listing still holds, so a removal never reaches outside <c>users</c>, never the identity in use, never a link.
/// </summary>
internal static class MyDataIdentities
{
    private static string Users => Path.Combine(FadenstackPaths.DataRoot, "users");

    /// <summary>
    /// The identities other than <paramref name="current"/> (the folder name of the identity in use; null when none) with data in
    /// <paramref name="scope"/>: <see cref="DataScope.ThisApp"/>, those where this app ran or its agent has data; <see cref="DataScope.AllApps"/>,
    /// every folder with anything in it. The own AI first, then by when they were last used, newest first.
    /// </summary>
    internal static IReadOnlyList<MyDataIdentity> List(string? current, DataScope scope, string thisApp, string thisAgent, Uri? currentServer = null)
    {
        if (!Directory.Exists(Users))
        {
            return Array.Empty<MyDataIdentity>();
        }
        var list = new List<MyDataIdentity>();
        foreach (var folder in Directory.EnumerateDirectories(Users))
        {
            var name = Path.GetFileName(folder);
            if (string.Equals(name, current, StringComparison.OrdinalIgnoreCase) || IsLink(folder) || !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                continue;
            }
            if (!PersonFolderPreparer.IsListable(folder))
            {
                // Set aside or left unopened: offered on its own in either scope, so earlier data never stays out of reach (GDPR Art. 17; OWASP ASVS 5.0 V14).
                list.Add(new MyDataIdentity(name) { IsSetAside = true, Chats = MyDataApps.Chats(folder, null), LastSeen = MyDataApps.LastWrite(folder) });
                continue;
            }
            var apps = MyDataApps.List(folder, thisApp, thisAgent);
            var own = apps.Where(a => a.IsThisApp).ToList();
            var withData = MyDataApps.AgentsWithData(folder);
            var ownAgents = own.SelectMany(a => a.Agents).Distinct(StringComparer.Ordinal)
                .Where(a => withData.Contains(FadenstackPaths.SafeName(a))).ToList();
            var ran = own.Any(a => a.Recorded);
            var signInAgents = own.Where(a => a.Recorded).SelectMany(a => a.Agents).Concat(ownAgents).Distinct(StringComparer.Ordinal).ToList();
            if (scope == DataScope.ThisApp && !ran && ownAgents.Count == 0)
            {
                continue; // this app never ran for that identity
            }
            var (server, lastSeen) = MyDataApps.Recorded(folder, thisApp);
            var isOwnAi = FadenstackPaths.IsStandaloneFolder(name);
            list.Add(new MyDataIdentity(name)
            {
                IsOwnAi = isOwnAi,
                Person = isOwnAi && name.Length > FadenstackPaths.StandaloneUserId.Length ? name.Substring(FadenstackPaths.StandaloneUserId.Length + 1) : null,
                Server = isOwnAi ? null : server,
                Chats = MyDataApps.Chats(folder, scope == DataScope.ThisApp ? ownAgents : null),
                LastSeen = lastSeen ?? MyDataApps.LastWrite(folder),
                Agents = signInAgents,
                SharesSignInWithCurrent = !isOwnAi && server is not null && currentServer is not null && SameSignInServer(server, currentServer),
            });
        }
        return list.OrderBy(i => i.IsOwnAi ? 0 : i.IsSetAside ? 2 : 1).ThenByDescending(i => i.LastSeen ?? DateTimeOffset.MinValue).ToList();
    }

    /// <summary>
    /// The folders of <paramref name="wanted"/> that a fresh listing in <paramref name="scope"/> still holds. Anything else is refused
    /// before anything is removed: an identity from another listing, the identity in use, a folder that went or became a link.
    /// </summary>
    internal static IReadOnlyList<MyDataIdentity> Confirm(IReadOnlyCollection<MyDataIdentity> wanted, string? current, DataScope scope, string thisApp, string thisAgent,
        Uri? currentServer = null)
    {
        if (wanted.Count == 0)
        {
            return Array.Empty<MyDataIdentity>();
        }
        var listed = List(current, scope, thisApp, thisAgent, currentServer).ToDictionary(i => i.Folder, StringComparer.OrdinalIgnoreCase);
        var confirmed = new List<MyDataIdentity>();
        foreach (var identity in wanted)
        {
            if (identity is null || !listed.TryGetValue(identity.Folder, out var fresh))
            {
                throw new ArgumentException("An identity to remove is not one this device lists now; nothing was removed.", nameof(wanted));
            }
            confirmed.Add(fresh);
        }
        return confirmed.Distinct().ToList();
    }

    /// <summary>
    /// Removes a confirmed identity's data in <paramref name="scope"/>, as for the identity in use: <see cref="DataScope.ThisApp"/>,
    /// this app's part (its shared data and folder only when no other app uses them, <see cref="MyDataApps.Plan"/>);
    /// <see cref="DataScope.AllApps"/>, its whole folder. Set-aside data (<see cref="MyDataIdentity.IsSetAside"/>) goes whole in either scope:
    /// nothing in it is opened to tell the apps' parts apart. Says how many items went.
    /// </summary>
    internal static (int Removed, int Left) Remove(MyDataIdentity identity, DataScope scope, string thisApp, string thisAgent,
        IReadOnlyCollection<string>? declaredFolders = null)
    {
        var folder = Path.Combine(Users, identity.Folder);
        if (!string.Equals(Path.GetFileName(folder), identity.Folder, StringComparison.Ordinal) || !Directory.Exists(folder) || IsLink(folder))
        {
            return (0, 0);
        }
        if (identity.IsSetAside)
        {
            return PersonFolders.RemoveWhole(folder, Array.Empty<string>());
        }
        if (scope == DataScope.AllApps)
        {
            return PersonFolders.RemoveWhole(folder, MyDataApps.AllAppFolders(folder, declaredFolders));
        }
        return MyDataApps.Remove(folder, thisApp, MyDataApps.Plan(folder, thisApp, thisAgent, declaredFolders));
    }

    /// <summary>The same server as a sign-in's key sees it (scheme, host, port and path, as <c>AgentTokenProvider</c> keys it).</summary>
    private static bool SameSignInServer(Uri a, Uri b) =>
        string.Equals(MyDataApps.StoredAddress(a).TrimEnd('/'), MyDataApps.StoredAddress(b).TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static bool IsLink(string folder)
    {
        try
        {
            return (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true; // unreadable: treated as not ours to touch
        }
    }
}
