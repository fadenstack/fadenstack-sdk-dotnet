using System.Security.Cryptography;
using System.Text;
using Fadenstack.Auth;

namespace Fadenstack.Storage;

/// <summary>
/// Gets a person's folder (<c>DataRoot/users/&lt;segment&gt;</c>) ready, once per process for each data root and segment: a folder two ids
/// may share is set aside unopened, and the folder records whose it is. See <see cref="FadenstackPaths.UserSegment"/> for the names.
/// Nothing here reads, moves or deletes the contents of a folder: a folder is renamed whole or marked, never opened.
/// </summary>
internal static class PersonFolderPreparer
{
    /// <summary>The file in a folder that two ids may share. Its content names nobody.</summary>
    internal const string SharedMarkerName = "shared-folder.marker";

    /// <summary>The file in a person's folder that holds the SHA-256 of the exact id (64 lowercase hex characters).</summary>
    internal const string OwnerRecordName = "owner.sha256";

    /// <summary>The empty file in a person's folder that says earlier data was set aside (an app shows its notice once, then removes it).</summary>
    internal static readonly string[] NoticeParts = { "notices", "earlier-data-set-aside" };

    /// <summary>The prefix of a folder that was set aside whole.</summary>
    internal const string AsidePrefix = "aside.";

    private const string MarkerText = "This folder may hold data of more than one identity. The Fadenstack SDK leaves it unopened.\n";

    private static readonly object Gate = new();
    private static readonly HashSet<string> Done = new(StringComparer.Ordinal);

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
        }
    }

    /// <summary>The path of the notice flag in a person's folder.</summary>
    internal static string NoticeFile(string personFolder) => Path.Combine(personFolder, NoticeParts[0], NoticeParts[1]);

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
        // A further own-AI person (standalone:<name>) is new: no earlier SDK made a folder for it, so it has none to mark. The name an
        // earlier SDK would have given it (standalone_<name>) can be a server user's own folder, which stays untouched.
        if (!FadenstackPaths.IsPlainId(userId) && !FadenstackPaths.IsStandaloneUser(userId) && !Directory.Exists(folder))
        {
            var legacy = Path.Combine(users, FadenstackPaths.LegacyUserSegment(userId));
            if (MayBeMarked(FadenstackPaths.LegacyUserSegment(userId)) && IsListedExactly(users, FadenstackPaths.LegacyUserSegment(userId)) && !IsLink(legacy))
            {
                var marker = Path.Combine(legacy, SharedMarkerName);
                if (!File.Exists(marker))
                {
                    SecretProtection.WriteOwnerOnly(marker, Encoding.ASCII.GetBytes(MarkerText));
                }
                notice = true;
            }
        }
        var hash = Sha256Hex(userId);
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
            var flag = NoticeFile(folder);
            Directory.CreateDirectory(Path.GetDirectoryName(flag)!);
            SecretProtection.OwnerOnly(Path.GetDirectoryName(flag)!, directory: true);
            SecretProtection.WriteOwnerOnly(flag, Array.Empty<byte>());
        }
        var owner = Path.Combine(folder, OwnerRecordName);
        if (!File.Exists(owner))
        {
            SecretProtection.WriteOwnerOnly(owner, Encoding.ASCII.GetBytes(hash));
        }
    }

    private static bool OwnerDiffers(string folder, string hash)
    {
        var owner = Path.Combine(folder, OwnerRecordName);
        return File.Exists(owner) && !string.Equals(File.ReadAllText(owner, Encoding.ASCII).Trim(), hash, StringComparison.Ordinal);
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
