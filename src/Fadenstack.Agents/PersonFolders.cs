using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Fadenstack.Storage;

namespace Fadenstack.Agents;

/// <summary>
/// The folders an app keeps for itself in a person's folder (<c>AgentBuilder.UsePersonFolders</c>, sdk 0.3.1-rc.4; the
/// desktop session's Ask 3): single names, checked when the app declares them and again when a record names them, removed as that
/// app's part of "Remove my data" (GDPR Art. 17; OWASP ASVS 5.0 V14), never exported, never followed through a link.
/// </summary>
internal static class PersonFolders
{
    /// <summary>The most names one app declares.</summary>
    internal const int MaxNames = 16;

    private static readonly Regex Allowed = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);

    /// <summary>The names the SDK uses in a person's folder, now or for what it keeps there; compared without letter case.</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "sessions", "approvals", "preferences", "audit", "apps", "keys", "skills", "mcp", "provenance", "language", "logs",
        "users", "attachments", "files", "export", "cache", "tmp", "temp",
    };

    /// <summary>Whether <paramref name="name"/> may be a person folder of an app: the allowed letters, the same name on every OS, not the SDK's.</summary>
    internal static bool IsValid(string? name) =>
        name is not null && Allowed.IsMatch(name) && FadenstackPaths.SafeName(name) == name && !Reserved.Contains(name);

    /// <summary>The declared names, checked: <see cref="ArgumentException"/> for a name that may not be one, a repeat or too many.</summary>
    internal static IReadOnlyList<string> Check(IEnumerable<string> names)
    {
        var list = new List<string>();
        foreach (var name in names)
        {
            if (!IsValid(name))
            {
                throw new ArgumentException(
                    $"'{name}' cannot be a person folder: use 1 to 64 of A-Z, a-z, 0-9, '_' and '-', and none of the SDK's own folder names.", nameof(names));
            }
            if (list.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"'{name}' is named twice.", nameof(names));
            }
            list.Add(name);
        }
        if (list.Count > MaxNames)
        {
            throw new ArgumentException($"An app declares at most {MaxNames} person folders.", nameof(names));
        }
        return list;
    }

    /// <summary>The valid names of <paramref name="names"/> (a record on disk may hold anything), without repeats.</summary>
    internal static IEnumerable<string> Valid(IEnumerable<string>? names) =>
        (names ?? Enumerable.Empty<string>()).Where(IsValid).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Removes each of <paramref name="names"/> in <paramref name="personFolder"/>. A folder that is a link is never followed: only the
    /// link goes. A folder that cannot go (a file in use on Windows) is left and counted, so the rest of the removal still runs.
    /// </summary>
    internal static (int Removed, int Left) Remove(string personFolder, IEnumerable<string> names)
    {
        var removed = 0;
        var left = 0;
        foreach (var name in Valid(names))
        {
            var path = Path.Combine(personFolder, name);
            try
            {
                if (IsLink(path))
                {
                    RemoveLink(path);
                    removed++;
                }
                else if (Directory.Exists(path))
                {
                    FadenstackPaths.DeleteUnderData(path);
                    removed++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                left++;
            }
        }
        return (removed, left);
    }

    /// <summary>
    /// Removes the whole of <paramref name="personFolder"/>, the app folders in it first, each on its own: when one of them cannot go,
    /// everything else still goes and the folder itself stays with what is left in it. 1 when the folder went, else 0.
    /// </summary>
    internal static (int Removed, int Left) RemoveWhole(string personFolder, IEnumerable<string> appFolders)
    {
        ChatRemovals.Removing(personFolder, null);
        if (!Directory.Exists(personFolder))
        {
            return (0, 0);
        }
        if (IsLink(personFolder))
        {
            RemoveLink(personFolder); // what it leads to stays, and is said to
            return (0, 1);
        }
        var names = Valid(appFolders).ToList();
        var (_, left) = Remove(personFolder, names);
        if (left == 0)
        {
            return (FadenstackPaths.DeleteUnderData(personFolder) ? 1 : 0, 0);
        }
        var kept = new HashSet<string>(names.Where(n => Directory.Exists(Path.Combine(personFolder, n))), StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Directory.EnumerateFileSystemEntries(personFolder).ToList())
        {
            if (kept.Contains(Path.GetFileName(entry)))
            {
                continue;
            }
            if (File.Exists(entry) && !IsLink(entry))
            {
                File.Delete(entry);
            }
            else if (IsLink(entry))
            {
                RemoveLink(entry);
            }
            else
            {
                FadenstackPaths.DeleteUnderData(entry);
            }
        }
        return (0, left);
    }

    /// <summary>
    /// The first link on the way from <paramref name="personFolder"/> down to <paramref name="parts"/>, relative to it with <c>/</c>; null
    /// when there is none. What lies behind one may be another person's data: it is neither exported nor removed (OWASP ASVS 5.0 V5.3.2).
    /// </summary>
    internal static string? LinkOn(string personFolder, params string[] parts)
    {
        var path = personFolder;
        for (var i = 0; i < parts.Length; i++)
        {
            path = Path.Combine(path, parts[i]);
            if (IsLink(path))
            {
                return string.Join("/", parts.Take(i + 1));
            }
        }
        return null;
    }

    /// <summary>Whether a path is a link (a symbolic link or a junction), not what it leads to.</summary>
    internal static bool IsLink(string path)
    {
        try
        {
            return (File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // A junction or a link to a folder: on Windows RemoveDirectory takes the link, not what it points to; elsewhere unlink does.
    private static void RemoveLink(string path)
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
}
