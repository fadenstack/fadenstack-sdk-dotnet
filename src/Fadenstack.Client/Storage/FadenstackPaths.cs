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
    public static string User(string userId, params string[] parts) =>
        Ensure(DataRoot, new[] { "users", UserSegment(userId) }.Concat(parts));

    /// <summary>The log folder, or one user's below it; created, owner only.</summary>
    public static string Logs(string? userId) =>
        Ensure(LogRoot, userId is null ? Array.Empty<string>() : new[] { SafeName(userId) });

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

    /// <summary>One user's folder (<c>DataRoot/users/&lt;user&gt;</c>), not created.</summary>
    internal static string UserFolder(string userId) => Path.Combine(DataRoot, "users", UserSegment(userId));

    /// <summary>The user id of standalone mode, the person's own AI: its folder is <c>users/standalone/</c>, no governed person's.</summary>
    internal const string StandaloneUserId = "standalone";

    /// <summary>What <see cref="GovernedUserId"/> puts in front of a user id a server chose that would share the standalone folder.</summary>
    internal const string GovernedMarker = "governed:";

    /// <summary>
    /// The user id of a person a governed server named, as the SDK keeps it. The standalone folder is <c>users/standalone/</c>; a server
    /// that names a user <c>standalone</c> (any case: Windows and macOS do not tell them apart) would get it and the person's own
    /// AI's chats, keys and skills with it, and could delete them with "Remove my data". Such an id gets <see cref="GovernedMarker"/>
    /// in front, so its folder is <c>users/governed.standalone/</c> (see <see cref="UserSegment"/>). So does an id that already starts
    /// with the marker (sdk 0.3.1-rc.4; the lanes session's review, 21 Nov): a server id that is literally <c>governed:standalone</c>
    /// would otherwise get that same folder; it gets <c>users/governed.governed_standalone/</c>. Any other id stays as it is.
    /// </summary>
    internal static string GovernedUserId(string userId) =>
        string.Equals(SafeName(userId), StandaloneUserId, StringComparison.OrdinalIgnoreCase) || userId.StartsWith(GovernedMarker, StringComparison.Ordinal)
            ? GovernedMarker + userId
            : userId;

    /// <summary>
    /// The folder name of a user below <c>users/</c>: the safe name, but for an id that starts with <see cref="GovernedMarker"/> a
    /// <c>governed.</c> in front of the safe name of the rest. <see cref="SafeName"/> turns every dot into an underscore, so no safe
    /// name has one and this name cannot equal the folder of any other id, <c>standalone</c> included.
    /// </summary>
    private static string UserSegment(string userId) =>
        userId.StartsWith(GovernedMarker, StringComparison.Ordinal) ? "governed." + SafeName(userId.Substring(GovernedMarker.Length)) : SafeName(userId);

    /// <summary>
    /// Deletes a folder with all it holds, if it exists; true when it did. Only a folder strictly below <see cref="DataRoot"/>
    /// is deleted -- anything else, the root itself included, is refused.
    /// </summary>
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
        Directory.Delete(full, recursive: true);
        return true;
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
