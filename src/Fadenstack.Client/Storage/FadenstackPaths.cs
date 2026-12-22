using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Fadenstack.Auth;

namespace Fadenstack.Storage;

/// <summary>
/// Where the SDK keeps things on a device: always in the OS user's own folders, never in a machine-wide one, and
/// personal content apart per Fadenstack user (<see cref="User"/>). The one place that knows these paths.
/// </summary>
public static class FadenstackPaths
{
    private const string Name = "Fadenstack";

    internal enum Os
    {
        Windows,
        MacOs,
        Unix,
    }

    /// <summary>The three roots of one device and user.</summary>
    internal sealed record Roots(string Data, string Settings, string Logs);

    private static readonly Lazy<Roots> Real = new(() => Resolve(CurrentOs(), Environment.GetEnvironmentVariable, Environment.GetFolderPath));

    /// <summary>The tests point all roots at a temporary folder (<c>data</c>, <c>settings</c> and <c>logs</c> below it).</summary>
    internal static string? RootForTests { get; set; }

    /// <summary>
    /// What a test assembly's module initializer sets: the root in force while no test has set <see cref="RootForTests"/> (a test that sets it
    /// and then clears it falls back to this), so no test ever writes into the OS user's own folders.
    /// </summary>
    internal static string? FallbackRootForTests { get; set; }

    /// <summary>
    /// For an app's own tests: points every root (<see cref="DataRoot"/>, <see cref="SettingsRoot"/>, <see cref="LogRoot"/>) at
    /// <c>data</c>, <c>settings</c> and <c>logs</c> below <paramref name="folder"/> until the returned scope is disposed, so a test
    /// never writes into the OS user's own folders (the standalone language, sessions, approvals, keys, logs). The roots are
    /// process-wide: set it once for a test assembly (a module initializer, or a fixture), or keep the tests that use it from
    /// running beside tests that expect another root. Never for a shipped app: the person's data belongs in their own folders.
    /// </summary>
    /// <param name="folder">An absolute folder; it is created when something is written.</param>
    /// <returns>A scope that puts back the roots there were before.</returns>
    /// <exception cref="ArgumentException">The folder is empty or not absolute.</exception>
    public static IDisposable UseRootForTests(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathRooted(folder))
        {
            throw new ArgumentException("An absolute folder is required.", nameof(folder));
        }
        var scope = new TestRootScope(RootForTests);
        RootForTests = Path.GetFullPath(folder);
        return scope;
    }

    private sealed class TestRootScope : IDisposable
    {
        private readonly string? _previous;
        private bool _disposed;

        public TestRootScope(string? previous) => _previous = previous;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            RootForTests = _previous;
        }
    }

    private static Roots Current => (RootForTests ?? FallbackRootForTests) is { } root
        ? new Roots(Path.Combine(root, "data"), Path.Combine(root, "settings"), Path.Combine(root, "logs"))
        : Real.Value;

    /// <summary>Personal data: sessions, approvals, tokens. <c>%LOCALAPPDATA%\Fadenstack</c> on Windows (local, never roamed).</summary>
    public static string DataRoot => Current.Data;

    /// <summary>Preferences, which hold no personal content. <c>%APPDATA%\Fadenstack</c> on Windows.</summary>
    public static string SettingsRoot => Current.Settings;

    /// <summary>Logs (<see cref="Logging.FadenstackFileLoggerProvider"/>); <c>DataRoot\logs</c> on Windows.</summary>
    public static string LogRoot => Current.Logs;

    /// <summary>A folder under <see cref="DataRoot"/>, created, readable by its owner only (Unix).</summary>
    public static string Data(params string[] parts) => Ensure(DataRoot, parts);

    /// <summary>A folder of one user's own content (<c>DataRoot/users/&lt;user&gt;/...</c>), created, owner only.</summary>
    public static string User(string userId, params string[] parts)
    {
        PersonFolderPreparer.Prepare(DataRoot, userId);
        return Ensure(DataRoot, new[] { "users", UserSegment(userId) }.Concat(parts));
    }

    /// <summary>The log folder, or one user's below it; created, owner only.</summary>
    public static string Logs(string? userId) =>
        Ensure(LogRoot, userId is null ? Array.Empty<string>() : new[] { UserSegment(userId) });

    /// <summary>
    /// A log folder a host chose: <see cref="LogRoot"/> itself or a folder below it, created, owner only. Anywhere else is
    /// refused -- logs stay in the OS user's own folder, never in a machine-wide one.
    /// </summary>
    public static string LogFolder(string folder)
    {
        var full = Path.GetFullPath(folder);
        var root = Path.GetFullPath(LogRoot);
        if (!IsWithin(root, full))
        {
            throw new ArgumentException($"A log folder must lie under the user's log root ({root}).", nameof(folder));
        }
        Own(root);
        Own(full);
        return full;
    }

    /// <summary>
    /// The person's folder (<c>DataRoot/users/&lt;name&gt;</c>), not created. The name follows the SDK's own rule: a server's person
    /// (<see cref="ServerUserId"/>) has <c>s.&lt;server key&gt;.&lt;name&gt;</c>, or the folder an earlier version kept when every app record in
    /// it names this server; for the name, an id of 1 to 64 lowercase letters, digits, <c>-</c> and <c>_</c> is its own name, any other id
    /// gets a name with a hash of the exact id, and a further own-AI person's folder is <c>standalone.&lt;name&gt;</c>. An app asks here
    /// instead of keeping its own copy of the rule.
    /// </summary>
    /// <param name="userId">The person's id as the SDK keeps it: the profile's <c>Principal.UserId</c>.</param>
    public static string UserFolder(string userId) => Path.Combine(DataRoot, "users", UserSegment(userId));

    /// <summary>The user id of standalone mode, the person's own AI: its folder is <c>users/standalone/</c>, no governed person's.</summary>
    internal const string StandaloneUserId = "standalone";

    /// <summary>
    /// What stands in front of the name of a further own-AI person on this device (<c>LocalProfileOptions.Person</c>): the user id is
    /// <c>standalone:&lt;name&gt;</c>, its folder <c>users/standalone.&lt;name&gt;/</c>.
    /// </summary>
    internal const string StandaloneMarker = "standalone:";

    /// <summary>The user id of the own AI's person; null is the first one, whose id and folder stay <c>standalone</c>.</summary>
    internal static string StandaloneUser(string? person) => person is null ? StandaloneUserId : StandaloneMarker + person;

    /// <summary>Whether <paramref name="userId"/>, as the SDK keeps it, is an own-AI person's.</summary>
    internal static bool IsStandaloneUser(string userId) =>
        string.Equals(userId, StandaloneUserId, StringComparison.Ordinal) || userId.StartsWith(StandaloneMarker, StringComparison.Ordinal);

    /// <summary>
    /// Whether a folder name below <c>users</c> is an own-AI person's. A plain id has no dot, and any other server user's folder starts
    /// with <c>s.</c>, <c>h.</c> or <c>governed.</c>, so no server's user has one.
    /// </summary>
    internal static bool IsStandaloneFolder(string name) =>
        string.Equals(name, StandaloneUserId, StringComparison.Ordinal) || name.StartsWith(StandaloneUserId + ".", StringComparison.Ordinal);

    /// <summary>What <see cref="GovernedUserId"/> puts in front of a user id a server chose that would share the standalone folder.</summary>
    internal const string GovernedMarker = "governed:";

    /// <summary>
    /// The user id of a person a governed server named, as the SDK keeps it. The standalone folder is <c>users/standalone/</c>; a server
    /// that names a user <c>standalone</c> (any case: Windows and macOS do not tell them apart) would get it and the person's own
    /// AI's chats, keys and skills with it, and could delete them with "Remove my data". Such an id gets <see cref="GovernedMarker"/>
    /// in front, so its folder is <c>users/governed.standalone/</c> (see <see cref="UserSegment"/>). So does an id that already starts
    /// with the marker (sdk 0.3.1-rc.4; the lanes session's review, 21 Nov): a server id that is literally <c>governed:standalone</c>
    /// would otherwise get that same folder; it gets <c>users/governed.governed_standalone/</c>. So does an id that starts with
    /// <see cref="ServerMarker"/>, which only the SDK puts in front of a server's id (<see cref="ServerUserId"/>). Any other id stays as it is.
    /// </summary>
    internal static string GovernedUserId(string userId) =>
        userId.StartsWith(ServerMarker, StringComparison.Ordinal) ? GovernedMarker + userId : EarlierGovernedUserId(userId);

    /// <summary>
    /// <see cref="GovernedUserId"/> as versions before the server key had it: the id an earlier version kept for a server's user, whose
    /// folder (<see cref="IdSegment"/>) a server's person may keep in place. Ids that start with <see cref="ServerMarker"/> were not marked then.
    /// </summary>
    internal static string EarlierGovernedUserId(string userId) =>
        string.Equals(SafeName(userId), StandaloneUserId, StringComparison.OrdinalIgnoreCase) || userId.StartsWith(GovernedMarker, StringComparison.Ordinal)
            || userId.StartsWith(StandaloneMarker, StringComparison.OrdinalIgnoreCase)
            ? GovernedMarker + userId
            : userId;

    /// <summary>The server's own user id from one the profile's reader kept (<see cref="GovernedUserId"/> puts one marker in front, or none).</summary>
    internal static string ServerGivenUserId(string keptByReader) =>
        keptByReader.StartsWith(GovernedMarker, StringComparison.Ordinal) ? keptByReader.Substring(GovernedMarker.Length) : keptByReader;

    /// <summary>What stands in front of a server's person's id as the SDK keeps it: <c>s.&lt;server key&gt;.&lt;user id&gt;</c> (<see cref="ServerUserId"/>).</summary>
    internal const string ServerMarker = "s.";

    /// <summary>The length of a server key: 24 lowercase hex characters, 96 bits of a SHA-256.</summary>
    internal const int ServerKeyLength = 24;

    /// <summary>
    /// The key of a server on this device, the same in the TypeScript and Python SDKs: the first 24 lowercase hex characters of the SHA-256
    /// of its address as <see cref="NormalServer"/> writes it (UTF-8). Two servers that give a person the same user id get separate folders
    /// by it (OWASP ASVS 5.0 V8.2.2: a person's data stays apart per identity, and a server chooses the user ids it gives).
    /// </summary>
    /// <param name="server">The gateway address that gives the profile and so names the person: the client's <c>ServerUrl</c>, never its <c>ApiUrl</c>.</param>
    /// <exception cref="ArgumentException">Not an absolute http or https address.</exception>
    public static string ServerKey(Uri server) => PersonFolderPreparer.Sha256Hex(NormalServer(server)).Substring(0, ServerKeyLength);

    /// <summary>
    /// A server's address as its key reads it: scheme and host in lower case (a name in ASCII, as <see cref="Uri.IdnHost"/> gives it; an IPv6
    /// address in brackets), the port only when it is not the scheme's default, the path without trailing slashes; no user info, query or
    /// fragment. <c>https://Example.COM:443/</c> reads <c>https://example.com</c>.
    /// </summary>
    /// <exception cref="ArgumentException">Not an absolute http or https address.</exception>
    internal static string NormalServer(Uri server)
    {
        if (server is null)
        {
            throw new ArgumentNullException(nameof(server));
        }
        if (!server.IsAbsoluteUri || (server.Scheme != Uri.UriSchemeHttps && server.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("A server's absolute http or https address is required.", nameof(server));
        }
        var host = server.HostNameType == UriHostNameType.IPv6 ? server.Host : server.IdnHost;
        var port = server.IsDefaultPort ? "" : ":" + server.Port.ToString(CultureInfo.InvariantCulture);
        return server.Scheme.ToLowerInvariant() + "://" + host.ToLowerInvariant() + port + server.AbsolutePath.TrimEnd('/');
    }

    /// <summary>
    /// The id the SDK keeps for the user <paramref name="userId"/> of <paramref name="server"/>: <c>s.&lt;server key&gt;.&lt;user id&gt;</c>. A profile's
    /// <c>Principal.UserId</c> holds it once the SDK has read the profile, and an app passes it to <c>McpServerStore.ForUser</c>,
    /// <c>WebSearchStore.ForUser</c> and <c>McpHost.UseUserAsync</c>. An app that knows only the server's own id (a sign-in without a profile)
    /// makes it here: the server's id alone would open the folder an earlier version kept for that id, whichever server gave it.
    /// </summary>
    /// <param name="server">The gateway address that gives the profile and so names the person: the client's <c>ServerUrl</c>, never its <c>ApiUrl</c>.</param>
    /// <param name="userId">The user id the server gave.</param>
    /// <exception cref="ArgumentException">No user id, or not an absolute http or https address.</exception>
    public static string ServerUserId(Uri server, string userId)
    {
        if (string.IsNullOrEmpty(userId))
        {
            throw new ArgumentException("A user id is required.", nameof(userId));
        }
        return ServerMarker + ServerKey(server) + "." + userId;
    }

    /// <summary>Whether <paramref name="userId"/> is a server's person's id as the SDK keeps it (<see cref="ServerUserId"/>); then its key and the server's own id.</summary>
    internal static bool TryServerUser(string userId, out string key, out string serverGiven)
    {
        key = serverGiven = "";
        var dot = ServerMarker.Length + ServerKeyLength;
        if (userId is null || userId.Length <= dot + 1 || !userId.StartsWith(ServerMarker, StringComparison.Ordinal) || userId[dot] != '.')
        {
            return false;
        }
        for (var i = ServerMarker.Length; i < dot; i++)
        {
            var c = userId[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            {
                return false;
            }
        }
        key = userId.Substring(ServerMarker.Length, ServerKeyLength);
        serverGiven = userId.Substring(dot + 1);
        return true;
    }

    /// <summary>The longest id that keeps its own name as its folder: 64 characters of <c>a-z</c>, <c>0-9</c>, <c>-</c> and <c>_</c>.</summary>
    private const int PlainIdMaxLength = 64;

    /// <summary>
    /// Whether an id is plain: 1 to 64 characters, only <c>a-z</c>, <c>0-9</c>, <c>-</c> and <c>_</c>, and <see cref="SafeName"/> leaves it as it is
    /// (so a device name such as <c>con</c> is not plain). A plain id is its own folder name. A server's ids are lowercase UUIDs, so they
    /// are plain, and so is <c>standalone</c>.
    /// </summary>
    internal static bool IsPlainId(string userId)
    {
        if (userId is null || userId.Length == 0 || userId.Length > PlainIdMaxLength)
        {
            return false;
        }
        foreach (var c in userId)
        {
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
            {
                return false;
            }
        }
        return SafeName(userId) == userId;
    }

    /// <summary>
    /// The folder name of a user below <c>users/</c>. A server's person (<see cref="ServerUserId"/>) gets <see cref="NewServerSegment"/>, or the
    /// folder an earlier version kept for the server's id when every app record in it names this server (decided once per process,
    /// <see cref="PersonFolderPreparer.ServerSegment"/>). Any other id: <see cref="IdSegment"/>.
    /// </summary>
    internal static string UserSegment(string userId) =>
        TryServerUser(userId, out var key, out var serverGiven) ? PersonFolderPreparer.ServerSegment(DataRoot, userId, key, serverGiven) : IdSegment(userId);

    /// <summary>The folder of a server's person that no earlier version made: <c>s.&lt;server key&gt;.</c> and the server's id by <see cref="IdSegment"/>'s rule for a name.</summary>
    internal static string NewServerSegment(string key, string serverGiven) => ServerMarker + key + "." + HashedOrPlain(serverGiven);

    /// <summary>
    /// The folder name of an id that is not a server's person's as the SDK keeps it now. A plain id (<see cref="IsPlainId"/>) is its own name. Any other id gets
    /// <c>h.</c>, the first 20 lowercase hex characters of the SHA-256 of the id exactly as given (UTF-8), a dot, and its
    /// <see cref="SafeName"/> cut to 64 characters (a space left at the end becomes <c>_</c>): one folder per exact id, so ids that differ only in
    /// letter case, or in a dot against an underscore, never share one. An id that starts with <see cref="GovernedMarker"/> gets
    /// <c>governed.</c> and the same rule applied to the rest; one that starts with <see cref="StandaloneMarker"/> (a further own-AI
    /// person) gets <c>standalone.</c> and the same rule. No plain id has a dot, so no name here equals another id's.
    /// </summary>
    internal static string IdSegment(string userId) =>
        userId.StartsWith(GovernedMarker, StringComparison.Ordinal) ? "governed." + HashedOrPlain(userId.Substring(GovernedMarker.Length))
        : userId.StartsWith(StandaloneMarker, StringComparison.Ordinal) ? "standalone." + HashedOrPlain(userId.Substring(StandaloneMarker.Length))
        : HashedOrPlain(userId);

    private static string HashedOrPlain(string id)
    {
        if (IsPlainId(id))
        {
            return id;
        }
        var tail = SafeName(id);
        var cut = 0;
        var kept = 0;
        while (cut < tail.Length && kept < PlainIdMaxLength)
        {
            cut += char.IsHighSurrogate(tail[cut]) && cut + 1 < tail.Length ? 2 : 1;
            kept++;
        }
        tail = tail.Substring(0, cut);
        if (tail[tail.Length - 1] == ' ')
        {
            tail = tail.Substring(0, tail.Length - 1) + "_";
        }
        return "h." + PersonFolderPreparer.Sha256Hex(id).Substring(0, 20) + "." + tail;
    }

    /// <summary>The folder name an earlier SDK gave a user: the safe name (<c>governed.</c> and the safe name of the rest for a governed id). Not one-to-one; used only to find a folder two ids may share.</summary>
    internal static string LegacyUserSegment(string userId) =>
        userId.StartsWith(GovernedMarker, StringComparison.Ordinal) ? "governed." + SafeName(userId.Substring(GovernedMarker.Length)) : SafeName(userId);

    /// <summary>
    /// Deletes a folder with all it holds, if it exists; true when it did. Only a folder strictly below <see cref="DataRoot"/>
    /// is deleted -- anything else, the root itself included, is refused. A link in it (a symbolic link, or a junction on
    /// Windows) goes by itself and what it leads to stays: the walk never enters one (OWASP ASVS 5.0 V5.3.2). Everything else is
    /// tried before the first failure is thrown (a file in use on Windows), so as much as can go has gone.
    /// </summary>
    /// <remarks>
    /// Not <see cref="Directory.Delete(string, bool)"/> with recursion: on .NET Framework and .NET it throws at a junction after
    /// taking the link, and leaves the rest of the folder.
    /// </remarks>
    internal static bool DeleteUnderData(string folder)
    {
        var full = Path.GetFullPath(folder);
        var root = Path.GetFullPath(DataRoot);
        if (!IsWithin(root, full) || string.Equals(root.TrimEnd(Path.DirectorySeparatorChar), full.TrimEnd(Path.DirectorySeparatorChar), Comparison))
        {
            throw new ArgumentException($"Only a folder below the data root ({root}) can be deleted.", nameof(folder));
        }
        if (!Directory.Exists(full))
        {
            return false;
        }
        DeleteTree(full);
        return true;
    }

    // Depth first; a link is taken by itself and never followed. The first failure is thrown once the rest was tried.
    private static void DeleteTree(string folder)
    {
        if (IsLink(folder))
        {
            DeleteLink(folder);
            return;
        }
        ExceptionDispatchInfo? failure = null;
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos().ToList())
        {
            try
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    DeleteLink(entry.FullName);
                }
                else if (entry is DirectoryInfo)
                {
                    DeleteTree(entry.FullName);
                }
                else
                {
                    File.Delete(entry.FullName);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failure ??= ExceptionDispatchInfo.Capture(e);
            }
        }
        failure?.Throw();
        Directory.Delete(folder, recursive: false);
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    // A junction or a link to a folder: on Windows RemoveDirectory takes the link, not what it leads to; elsewhere unlink does.
    private static void DeleteLink(string path)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && Directory.Exists(path))
        {
            Directory.Delete(path, recursive: false);
        }
        else
        {
            File.Delete(path);
        }
    }

    /// <summary>Whether <paramref name="full"/> is <paramref name="root"/> or lies below it (both full paths).</summary>
    private static bool IsWithin(string root, string full)
    {
        var separator = Path.DirectorySeparatorChar.ToString();
        return (full.TrimEnd(Path.DirectorySeparatorChar) + separator).StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + separator, Comparison);
    }

    private static StringComparison Comparison =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// A name that is safe as one file or folder name, and the same on every OS: control characters, the characters
    /// Windows refuses in a name (<c>\ / : * ? " &lt; &gt; |</c>) and dots become underscores, whatever OS this runs on
    /// (<see cref="Path.GetInvalidFileNameChars"/> holds only <c>/</c> and NUL off Windows). A trailing space, which
    /// Windows drops, becomes an underscore, and a Windows device name (<c>CON</c>, <c>NUL</c>, <c>COM1</c>...) gets
    /// one in front. So a person's folders have the same names on Windows, macOS and Linux.
    /// </summary>
    public static string SafeName(string name)
    {
        if (name is null)
        {
            throw new ArgumentNullException(nameof(name));
        }
        var safe = new string(name.Select(c => c < ' ' || c == '.' || NotInNames.IndexOf(c) >= 0 ? '_' : c).ToArray());
        if (safe.Length == 0)
        {
            return "_";
        }
        if (safe[safe.Length - 1] == ' ')
        {
            safe = safe.Substring(0, safe.Length - 1) + "_";
        }
        return DeviceNames.Contains(safe) ? "_" + safe : safe;
    }

    /// <summary>The characters Windows refuses in a file or folder name, refused on every OS.</summary>
    private const string NotInNames = "\\/:*?\"<>|";

    /// <summary>Windows' device names, which no file or folder may have (any case).</summary>
    private static readonly HashSet<string> DeviceNames = new(
        new[] { "CON", "PRN", "AUX", "NUL" }
            .Concat(Enumerable.Range(1, 9).Select(n => "COM" + n))
            .Concat(Enumerable.Range(1, 9).Select(n => "LPT" + n)),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>The roots for an OS, given its environment and special folders (the real ones, or a test's).</summary>
    internal static Roots Resolve(Os os, Func<string, string?> env, Func<Environment.SpecialFolder, string> folder)
    {
        var profile = folder(Environment.SpecialFolder.UserProfile);
        if (os == Os.Windows)
        {
            var local = Folder(folder, Environment.SpecialFolder.LocalApplicationData, profile, "AppData", "Local");
            var roaming = Folder(folder, Environment.SpecialFolder.ApplicationData, profile, "AppData", "Roaming");
            var data = Path.Combine(local, Name);
            return new Roots(data, Path.Combine(roaming, Name), Path.Combine(data, "logs"));
        }
        var home = env("HOME") is { Length: > 0 } h ? h : profile;
        if (os == Os.MacOs)
        {
            var data = Path.Combine(home, "Library", "Application Support", Name);
            return new Roots(data, data, Path.Combine(home, "Library", "Logs", Name));
        }
        return new Roots(
            Path.Combine(Xdg(env, "XDG_DATA_HOME", home, ".local", "share"), Name),
            Path.Combine(Xdg(env, "XDG_CONFIG_HOME", home, ".config"), Name),
            Path.Combine(Xdg(env, "XDG_STATE_HOME", home, ".local", "state"), Name, "logs"));
    }

    private static Os CurrentOs() =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? Os.Windows
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? Os.MacOs
        : Os.Unix;

    private static string Folder(Func<Environment.SpecialFolder, string> folder, Environment.SpecialFolder which, string profile, params string[] fallback)
    {
        var path = folder(which);
        return string.IsNullOrEmpty(path) ? Path.Combine(new[] { profile }.Concat(fallback).ToArray()) : path;
    }

    /// <summary>An XDG base directory: the variable when it is an absolute path (the specification ignores others), else the default below home.</summary>
    private static string Xdg(Func<string, string?> env, string variable, string home, params string[] fallback) =>
        env(variable) is { Length: > 0 } value && (value[0] == '/' || Path.IsPathRooted(value))
            ? value
            : Path.Combine(new[] { home }.Concat(fallback).ToArray());

    private static string Ensure(string root, IEnumerable<string> parts)
    {
        var path = root;
        Own(path);
        foreach (var part in parts)
        {
            path = Path.Combine(path, part);
            Own(path);
        }
        return path;
    }

    private static void Own(string directory)
    {
        Directory.CreateDirectory(directory);
        SecretProtection.OwnerOnly(directory, directory: true);
    }
}
