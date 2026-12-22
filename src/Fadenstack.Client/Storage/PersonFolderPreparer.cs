using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fadenstack.Auth;

namespace Fadenstack.Storage;

/// <summary>
/// Gets a person's folder (<c>DataRoot/users/&lt;segment&gt;</c>) ready, once per process for each data root and segment: a folder two ids
/// may share is set aside unopened, and the folder records whose it is. See <see cref="FadenstackPaths.UserSegment"/> for the names.
/// Nothing here reads, moves or deletes the contents of a folder: a folder is renamed whole or marked, never opened. The one thing read is
/// which server each app record of an earlier folder names (<c>apps/*.json</c>, its <c>server</c>), to decide whose folder it is.
/// </summary>
internal static class PersonFolderPreparer
{
    /// <summary>The file in a folder that two ids may share. Its content names nobody.</summary>
    internal const string SharedMarkerName = "shared-folder.marker";

    /// <summary>The file in a person's folder that holds the SHA-256 of the exact id (64 lowercase hex characters).</summary>
    internal const string OwnerRecordName = "owner.sha256";

    /// <summary>
    /// The empty file in a person's folder that says earlier data was set aside. It stays: each app shows its notice until the person says
    /// OK in that app (<see cref="ToldFile"/>), so no app loses data silently.
    /// </summary>
    internal static readonly string[] NoticeParts = { "notices", "earlier-data-set-aside" };

    /// <summary>The flag that earlier data for another address of a server is on the device (<see cref="OtherAddressNoticeFile"/>).</summary>
    internal static readonly string[] OtherAddressNoticeParts = { "notices", "earlier-data-other-address" };

    /// <summary>The folder beside the flags that holds each app's marks that it told the person (<see cref="ToldFile"/>).</summary>
    internal const string ToldFolder = "told";

    /// <summary>The prefix of a folder that was set aside whole.</summary>
    internal const string AsidePrefix = "aside.";

    private const string MarkerText = "This folder may hold data of more than one identity. The Fadenstack SDK leaves it unopened.\n";

    private static readonly object Gate = new();
    private static readonly HashSet<string> Done = new(StringComparer.Ordinal);

    /// <summary>The folder chosen for each server's person, by data root and id: decided once per process, so one run never splits a person's data.</summary>
    private static readonly Dictionary<string, string> Chosen = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, HashSet<string>> AlsoKeys = new(StringComparer.Ordinal);

    /// <summary>The folder of the app records in a person's folder (<c>MyDataApps.Folder</c> in Fadenstack.Agents).</summary>
    internal const string AppRecordsFolder = "apps";

    /// <summary>The most app records read in one folder, and the largest one read: a folder with more, or a larger one, is not kept in place.</summary>
    private const int MaxAppRecords = 256;

    private const int MaxAppRecordBytes = 64 * 1024;

    /// <summary>Whether a folder below <c>users</c> is one an app lists or opens: not a set-aside folder, not one that holds the shared marker.</summary>
    internal static bool IsListable(string folder)
    {
        var name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return !name.StartsWith(AsidePrefix, StringComparison.OrdinalIgnoreCase) && !File.Exists(Path.Combine(folder, SharedMarkerName));
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Done.Clear();
            Chosen.Clear();
            AlsoKeys.Clear();
        }
    }

    /// <summary>
    /// An app's record that names <paramref name="also"/> (the client's API address) counts as a record of <paramref name="server"/> (the
    /// gateway address that keys the person's folder): an app of an earlier version recorded the API address when one was set. Told before
    /// the person's folder is first decided (the profile is read first).
    /// </summary>
    internal static void AlsoThisServer(Uri server, Uri also)
    {
        var key = FadenstackPaths.ServerKey(server);
        var other = FadenstackPaths.ServerKey(also);
        if (string.Equals(key, other, StringComparison.Ordinal))
        {
            return;
        }
        lock (Gate)
        {
            if (!AlsoKeys.TryGetValue(key, out var keys))
            {
                AlsoKeys[key] = keys = new HashSet<string>(StringComparer.Ordinal);
            }
            keys.Add(other);
        }
    }

    /// <summary>Whether a record that names the server of <paramref name="recorded"/> is a record of the server keyed <paramref name="key"/>.</summary>
    private static bool IsThisServer(string recorded, string key)
    {
        if (string.Equals(recorded, key, StringComparison.Ordinal))
        {
            return true;
        }
        lock (Gate)
        {
            return AlsoKeys.TryGetValue(key, out var keys) && keys.Contains(recorded);
        }
    }

    /// <summary>
    /// Forgets the folder chosen for <paramref name="userId"/> under <paramref name="dataRoot"/>, after its data was removed: the next use
    /// decides again, so a person whose earlier folder went gets a new one instead of a folder with no record of its server.
    /// </summary>
    internal static void Forget(string dataRoot, string userId)
    {
        lock (Gate)
        {
            Chosen.Remove(dataRoot + "\n" + userId);
        }
    }

    /// <summary>
    /// The folder of the server's person <paramref name="userId"/> (key <paramref name="key"/>, the server's own id <paramref name="serverGiven"/>),
    /// decided once per process and data root. The folder an earlier version kept for the server's id stays in use, in place, when all of
    /// these hold: a listing of <c>users</c> holds it by its exact name, it is not a link, it has no shared marker, its owner record (if any)
    /// is the server's id's, it holds at least one app record and every one names this server, and neither the id nor the name starts with
    /// <c>s.</c>. Otherwise the new folder
    /// (<see cref="FadenstackPaths.NewServerSegment"/>) is used. Kept in place, never moved: an app of an earlier version on the device
    /// keeps finding it, and nothing moves while another app holds its files open. OWASP ASVS 5.0 V8.2.2.
    /// </summary>
    internal static string ServerSegment(string dataRoot, string userId, string key, string serverGiven)
    {
        var at = dataRoot + "\n" + userId;
        lock (Gate)
        {
            if (Chosen.TryGetValue(at, out var known))
            {
                return known;
            }
            var fresh = FadenstackPaths.NewServerSegment(key, serverGiven);
            string chosen;
            try
            {
                var users = Path.Combine(dataRoot, "users");
                var earlierId = FadenstackPaths.EarlierGovernedUserId(serverGiven);
                var earlier = FadenstackPaths.IdSegment(earlierId);
                // An earlier id or name that looks like a server's person's is never kept: no earlier version made one (none has a dot).
                var looksNew = earlierId.StartsWith(FadenstackPaths.ServerMarker, StringComparison.Ordinal) || earlier.StartsWith(FadenstackPaths.ServerMarker, StringComparison.Ordinal);
                chosen = !looksNew && !Directory.Exists(Path.Combine(users, fresh)) && Usable(users, earlier, earlierId)
                    && RecordsOf(Path.Combine(users, earlier), key) == EarlierRecords.ThisServer
                    ? earlier
                    : fresh;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                chosen = fresh; // the new folder: nothing of another server's can be in it
            }
            Chosen[at] = chosen;
            return chosen;
        }
    }

    /// <summary>Whose an earlier folder is, by the servers its app records name (<c>apps/*.json</c>).</summary>
    internal enum EarlierRecords
    {
        /// <summary>No app record: which server wrote it is unknown.</summary>
        None,

        /// <summary>Every record names this server.</summary>
        ThisServer,

        /// <summary>Every record names another server: it is theirs.</summary>
        OtherServers,

        /// <summary>Records of this server and another, or a record that names none or cannot be read.</summary>
        Mixed,
    }

    /// <summary>
    /// Which servers the app records in <paramref name="folder"/> name, measured against the key <paramref name="key"/> and the addresses
    /// that count as the same server (<see cref="AlsoThisServer"/>).
    /// </summary>
    internal static EarlierRecords RecordsOf(string folder, string key)
    {
        var apps = Path.Combine(folder, AppRecordsFolder);
        if (!Directory.Exists(apps))
        {
            return EarlierRecords.None;
        }
        if (IsLink(apps))
        {
            return EarlierRecords.Mixed;
        }
        bool mine = false, other = false, unknown = false;
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(apps, "*.json"))
        {
            if (++count > MaxAppRecords)
            {
                unknown = true;
                break;
            }
            if (ServerKeysOf(file) is not { } recorded)
            {
                unknown = true;
            }
            else if (recorded.Any(r => IsThisServer(r, key)))
            {
                mine = true;
            }
            else
            {
                other = true;
            }
        }
        return count == 0 ? EarlierRecords.None
            : unknown || (mine && other) ? EarlierRecords.Mixed
            : mine ? EarlierRecords.ThisServer
            : EarlierRecords.OtherServers;
    }

    /// <summary>
    /// The keys of the server an app record names: its <c>server</c> (the address the app connects to, its API address when one is set)
    /// and its <c>gateway</c> (0.3.5 and later), each an absolute http or https address as an SDK writes it. Null when it names none or
    /// cannot be read. A value with white space, a control character or a backslash names none: no SDK writes one, and URL parsers
    /// differ on it (OWASP ASVS 5.0 V2.2.1, V8.2.2). Nothing a record holds stops the person's folder from opening.
    /// </summary>
    private static IReadOnlyList<string>? ServerKeysOf(string file)
    {
        try
        {
            var info = new FileInfo(file);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxAppRecordBytes)
            {
                return null;
            }
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var keys = new[] { "server", "gateway" }.Select(name => KeyOf(document.RootElement, name)).OfType<string>().ToList();
            return keys.Count > 0 ? keys : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException
            or UriFormatException or NotSupportedException)
        {
            return null;
        }
    }

    // The key of the address in the string property <paramref name="name"/>; null when there is none or it is not one an SDK writes.
    private static string? KeyOf(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text && !text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\')
        && Uri.TryCreate(text, UriKind.Absolute, out var server) && (server.Scheme == Uri.UriSchemeHttps || server.Scheme == Uri.UriSchemeHttp)
            ? FadenstackPaths.ServerKey(server)
            : null;

    /// <summary>Whether an earlier folder may be used or set aside: listed by its exact name, not a link, no shared marker, no owner record of another id.</summary>
    private static bool Usable(string users, string earlier, string earlierId)
    {
        var folder = Path.Combine(users, earlier);
        return IsListedExactly(users, earlier) && !IsLink(folder) && !File.Exists(Path.Combine(folder, SharedMarkerName)) && !OwnerDiffers(folder, Sha256Hex(earlierId));
    }

    /// <summary>The path of the notice flag in a person's folder.</summary>
    internal static string NoticeFile(string personFolder) => Path.Combine(personFolder, NoticeParts[0], NoticeParts[1]);

    /// <summary>
    /// The flag a server's person's new folder gets when earlier data of the same user id is there for another server address: the folder
    /// an earlier version kept, whose records name only other servers, or a folder of the same id keyed by another address. The data is not
    /// opened or deleted, and the notice shows nothing of it; "Remove my data" offers it, named by its records' address.
    /// </summary>
    internal static string OtherAddressNoticeFile(string personFolder) => Path.Combine(personFolder, OtherAddressNoticeParts[0], OtherAddressNoticeParts[1]);

    /// <summary>
    /// Prepares the folder of <paramref name="userId"/> under <paramref name="dataRoot"/>, once per process. An I/O or access error
    /// leaves things as they are, throws nothing, and is tried again at the next process start.
    /// </summary>
    internal static void Prepare(string dataRoot, string userId)
    {
        var segment = FadenstackPaths.UserSegment(userId);
        var key = dataRoot + "\n" + segment;
        lock (Gate)
        {
            if (!Done.Add(key))
            {
                return;
            }
            try
            {
                Run(Path.Combine(dataRoot, "users"), userId, segment);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Left as it is; the next process start tries again. No logger is at hand here, and the error would name a path.
            }
        }
    }

    private static void Run(string users, string userId, string segment)
    {
        var folder = Path.Combine(users, segment);
        var notice = false;
        var otherAddress = false;
        var ownerId = userId;
        if (FadenstackPaths.TryServerUser(userId, out var key, out var serverGiven))
        {
            var earlierId = FadenstackPaths.EarlierGovernedUserId(serverGiven);
            var earlier = FadenstackPaths.IdSegment(earlierId);
            if (string.Equals(segment, earlier, StringComparison.Ordinal))
            {
                ownerId = earlierId; // kept in place: the folder an earlier version made for the server's id
            }
            else if (!Directory.Exists(folder))
            {
                // The name an earlier version gave a non-plain id may be another id's folder too: marked, as before the server key.
                notice |= !FadenstackPaths.IsPlainId(earlierId) && !Directory.Exists(Path.Combine(users, earlier)) && MarkEarlierName(users, earlierId);
                notice |= SetAsideUnclaimed(users, earlier, earlierId, key, folder, out var theirs);
                otherAddress = theirs || HasOtherAddressFolder(users, segment);
            }
        }
        // A further own-AI person (standalone:<name>) is new: no earlier SDK made a folder for it, so it has none to mark. The name an
        // earlier SDK would have given it (standalone_<name>) can be a server user's own folder, which stays untouched.
        else if (!FadenstackPaths.IsPlainId(userId) && !FadenstackPaths.IsStandaloneUser(userId) && !Directory.Exists(folder))
        {
            notice = MarkEarlierName(users, userId);
        }
        var hash = Sha256Hex(ownerId);
        if (Directory.Exists(folder))
        {
            if (IsLink(folder))
            {
                return;
            }
            if (File.Exists(Path.Combine(folder, SharedMarkerName)) || OwnerDiffers(folder, hash))
            {
                SetAside(users, folder, segment);
                notice = true;
            }
        }
        Directory.CreateDirectory(folder);
        SecretProtection.OwnerOnly(folder, directory: true);
        if (notice)
        {
            FlagNotice(folder);
        }
        if (otherAddress)
        {
            Flag(OtherAddressNoticeFile(folder));
        }
        var owner = Path.Combine(folder, OwnerRecordName);
        if (!File.Exists(owner))
        {
            SecretProtection.WriteOwnerOnly(owner, Encoding.ASCII.GetBytes(hash));
        }
    }

    /// <summary>Marks the folder an earlier SDK named <paramref name="id"/> by its safe name (<see cref="FadenstackPaths.LegacyUserSegment"/>) as one two ids may share; true when there is one.</summary>
    private static bool MarkEarlierName(string users, string id)
    {
        var name = FadenstackPaths.LegacyUserSegment(id);
        var legacy = Path.Combine(users, name);
        if (!MayBeMarked(name) || !IsListedExactly(users, name) || IsLink(legacy))
        {
            return false;
        }
        var marker = Path.Combine(legacy, SharedMarkerName);
        if (!File.Exists(marker))
        {
            SecretProtection.WriteOwnerOnly(marker, Encoding.ASCII.GetBytes(MarkerText));
        }
        return true;
    }

    /// <summary>
    /// A server's person starts in a new folder: the folder an earlier version kept for the server's id is set aside unopened when no app
    /// record in it names a server, or one names none, or records of this server and another are there (the person is told). A marked
    /// folder, or one with another id's owner record, goes aside unread, as an earlier version did with it. One whose records name only
    /// other servers is theirs and stays untouched; so does a link (OWASP ASVS 5.0 V8.2.2).
    /// </summary>
    /// <remarks>
    /// The person is told before the folder moves (the flag in <paramref name="personFolder"/>, made owner only): should the move fail,
    /// as when another program holds a file in it open, the folder stays where it is, unopened, and the notice still shows.
    /// </remarks>
    private static bool SetAsideUnclaimed(string users, string earlier, string earlierId, string key, string personFolder, out bool theirs)
    {
        theirs = false;
        var folder = Path.Combine(users, earlier);
        if (!IsListedExactly(users, earlier) || IsLink(folder))
        {
            return false;
        }
        var records = Usable(users, earlier, earlierId) ? RecordsOf(folder, key) : EarlierRecords.Mixed;
        if (records is EarlierRecords.OtherServers or EarlierRecords.ThisServer)
        {
            theirs = records == EarlierRecords.OtherServers;
            return false;
        }
        Directory.CreateDirectory(personFolder);
        SecretProtection.OwnerOnly(personFolder, directory: true);
        FlagNotice(personFolder);
        SetAside(users, folder, earlier);
        return true;
    }

    /// <summary>
    /// Whether a folder of the same user id keyed by another server address is there (<c>s.&lt;other key&gt;.&lt;the same name&gt;</c>): the
    /// same person may have used the same server under another address. Neither folder is opened.
    /// </summary>
    private static bool HasOtherAddressFolder(string users, string segment)
    {
        if (!Directory.Exists(users))
        {
            return false; // the first person on this device
        }
        var rest = segment.Substring(FadenstackPaths.ServerMarker.Length + FadenstackPaths.ServerKeyLength);
        foreach (var path in Directory.EnumerateDirectories(users, FadenstackPaths.ServerMarker + "*"))
        {
            var name = Path.GetFileName(path);
            if (name.Length == segment.Length && !string.Equals(name, segment, StringComparison.Ordinal)
                && name.EndsWith(rest, StringComparison.Ordinal) && name.StartsWith(FadenstackPaths.ServerMarker, StringComparison.Ordinal)
                && name.Substring(FadenstackPaths.ServerMarker.Length, FadenstackPaths.ServerKeyLength).All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
                && !IsLink(path))
            {
                return true;
            }
        }
        return false;
    }

    private static bool OwnerDiffers(string folder, string hash)
    {
        var owner = Path.Combine(folder, OwnerRecordName);
        return File.Exists(owner) && !string.Equals(File.ReadAllText(owner, Encoding.ASCII).Trim(), hash, StringComparison.Ordinal);
    }

    /// <summary>
    /// The mark in a person's folder that the app <paramref name="app"/> (its name as the app records give it) told the person of the
    /// notice whose flag is <paramref name="flag"/>: <c>notices/told/&lt;app&gt;/&lt;flag name&gt;</c>. It lives as long as the flag.
    /// </summary>
    internal static string ToldFile(string flag, string app) =>
        Path.Combine(Path.GetDirectoryName(flag)!, ToldFolder, FadenstackPaths.SafeName(app), Path.GetFileName(flag));

    /// <summary>Notes that the app <paramref name="app"/> told the person of the notice <paramref name="flag"/> (<see cref="ToldFile"/>).</summary>
    internal static void MarkTold(string flag, string app) => Flag(ToldFile(flag, app));

    /// <summary>
    /// Whether set-aside data is still below <paramref name="users"/>: a folder set aside whole (<c>aside.*</c>) or one marked as shared, not a
    /// link. Once "Remove my data" took the last of it, no app tells of it any more. True when the folder cannot be read: the notice stays.
    /// </summary>
    internal static bool SetAsideLeft(string users)
    {
        try
        {
            return Directory.Exists(users) && Directory.EnumerateDirectories(users).Any(d => !IsLink(d) && !IsListable(d));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether data of the server's person <paramref name="userId"/> for another address of a server is still under
    /// <paramref name="dataRoot"/>: the folder an earlier version kept for the same id, whose records name only other servers, or a folder
    /// of the same id under another server key. Once "Remove my data" took it, no app tells of it any more. True when it cannot be read.
    /// </summary>
    internal static bool OtherAddressLeft(string dataRoot, string userId)
    {
        if (!FadenstackPaths.TryServerUser(userId, out var key, out var serverGiven))
        {
            return false;
        }
        var users = Path.Combine(dataRoot, "users");
        try
        {
            var segment = FadenstackPaths.NewServerSegment(key, serverGiven); // the s. name, also when the earlier folder is kept in place
            if (HasOtherAddressFolder(users, segment))
            {
                return true;
            }
            var earlierId = FadenstackPaths.EarlierGovernedUserId(serverGiven);
            var earlier = FadenstackPaths.IdSegment(earlierId);
            var folder = Path.Combine(users, earlier);
            return !string.Equals(segment, earlier, StringComparison.Ordinal) && IsListedExactly(users, earlier) && !IsLink(folder)
                && Usable(users, earlier, earlierId) && RecordsOf(folder, key) == EarlierRecords.OtherServers;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Leaves the flag that tells each app to show the person that earlier data was set aside (<see cref="NoticeFile"/>).</summary>
    internal static void FlagNotice(string personFolder) => Flag(NoticeFile(personFolder));

    private static void Flag(string flag)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(flag)!);
        SecretProtection.OwnerOnly(Path.GetDirectoryName(flag)!, directory: true);
        SecretProtection.WriteOwnerOnly(flag, Array.Empty<byte>());
    }

    /// <summary>
    /// Moves <paramref name="folders"/> (the shared folders an older SDK kept in the data root) whole and unopened into one new folder
    /// <c>users/aside.&lt;UTC time&gt;.shared</c>, which "Remove my data" offers. The path of that folder.
    /// </summary>
    internal static string SetAsideShared(string users, IReadOnlyList<string> folders)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var target = Path.Combine(users, AsidePrefix + stamp + ".shared");
        for (var n = 2; Directory.Exists(target) || File.Exists(target); n++)
        {
            target = Path.Combine(users, AsidePrefix + stamp + ".shared." + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        Directory.CreateDirectory(target);
        SecretProtection.OwnerOnly(target, directory: true);
        foreach (var folder in folders)
        {
            Directory.Move(folder, Path.Combine(target, Path.GetFileName(folder)));
        }
        return target;
    }

    /// <summary>Renames the whole folder to <c>aside.&lt;UTC time&gt;.&lt;segment&gt;</c> (with <c>.2</c>, <c>.3</c>... when that name is taken). Nothing is opened or deleted.</summary>
    private static void SetAside(string users, string folder, string segment)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var target = Path.Combine(users, AsidePrefix + stamp + "." + segment);
        for (var n = 2; Directory.Exists(target) || File.Exists(target); n++)
        {
            target = Path.Combine(users, AsidePrefix + stamp + "." + segment + "." + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        Directory.Move(folder, target);
    }

    /// <summary>No marker goes into the own AI's folder or into any folder whose name starts with <c>governed.</c>.</summary>
    private static bool MayBeMarked(string segment) =>
        !string.Equals(segment, FadenstackPaths.StandaloneUserId, StringComparison.Ordinal) && !segment.StartsWith("governed.", StringComparison.Ordinal);

    /// <summary>
    /// Whether a listing of <c>users</c> holds a folder named exactly <paramref name="name"/> (ordinal). A path lookup is not used: case
    /// folding and Windows short names can make it open another folder (<c>users/STANDA~1</c> can open <c>users/standalone</c>).
    /// </summary>
    private static bool IsListedExactly(string users, string name) =>
        Directory.Exists(users) && Directory.EnumerateDirectories(users).Any(d => string.Equals(Path.GetFileName(d), name, StringComparison.Ordinal));

    private static bool IsLink(string folder) => (new DirectoryInfo(folder).Attributes & FileAttributes.ReparsePoint) != 0;

    internal static string Hex(byte[] hash)
    {
        var text = new StringBuilder(hash.Length * 2);
        foreach (var b in hash)
        {
            text.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return text.ToString();
    }

    internal static string Sha256Hex(string text)
    {
        using var sha = SHA256.Create();
        return Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));
    }
}
