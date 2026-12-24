namespace Fadenstack.Agents;

/// <summary>What <see cref="PosixPolicyTrust.Look"/> found at a policy path.</summary>
internal enum PosixPolicyFind
{
    /// <summary>No file there (or a folder): no policy.</summary>
    None,

    /// <summary>A file that is not IT's: <see cref="PosixPolicyLook.Why"/> says why; read as if there were none.</summary>
    Ignored,

    /// <summary>A folder of IT's hides the file from this user: IT's lock.</summary>
    Hidden,

    /// <summary>IT's file, at <see cref="PosixPolicyLook.Path"/> (no link in that path).</summary>
    Found,
}

/// <summary>What <see cref="PosixPolicyTrust.Look"/> found, and why or where.</summary>
internal readonly struct PosixPolicyLook
{
    public PosixPolicyLook(PosixPolicyFind find, string? why = null, string? path = null)
    {
        Find = find;
        Why = why;
        Path = path;
    }

    public PosixPolicyFind Find { get; }

    public string? Why { get; }

    public string? Path { get; }
}

/// <summary>
/// Linux and macOS: whether a policy file is IT's, by the owner and mode bits (and on macOS the ACLs) of the file, of every
/// folder its path passes through and of every link on the way (<see cref="PosixFileStatus"/>). What
/// <see cref="PolicyFileTrust"/> is on Windows.
/// </summary>
internal static class PosixPolicyTrust
{
    private const int MaxLinks = 40; // as Linux's ELOOP

    /// <summary>
    /// Why the object at <paramref name="name"/> is not IT's, by its owner (uid) and mode bits; null when it is: root owns it,
    /// and neither its group nor others may write it. A link's own mode bits say nothing (Linux gives every link 0777), so a
    /// link is judged by its owner only. A folder whose group may write is refused even when the group is root's (gid 0):
    /// stricter than needed, never looser.
    /// </summary>
    public static string? Judge(string name, uint owner, uint mode)
    {
        if (owner != 0)
        {
            return $"{name} is owned by uid {owner}, not by root";
        }
        if ((mode & TypeBits) != Link && (mode & GroupOrOthersWrite) != 0)
        {
            return $"{name} can be written by its group or others";
        }
        return null;
    }

    /// <summary>
    /// Looks at the policy file before anything reads it. The path is walked from <c>/</c> one name at a time, each link
    /// followed by hand: every folder passed through, every link and the file itself must pass <see cref="Judge"/> and, on
    /// macOS, have no ACL that lets somebody change them. The file must be a regular file. A path that is not absolute is
    /// not IT's. Nobody but root can then swap what was judged before it is read. A status that cannot be read for another
    /// reason than "not there" or "hidden" throws: the caller counts the file as not IT's.
    /// </summary>
    public static PosixPolicyLook Look(string file)
    {
        if (string.IsNullOrWhiteSpace(file) || !file.StartsWith("/", StringComparison.Ordinal))
        {
            return new PosixPolicyLook(PosixPolicyFind.Ignored, $"{file}: a policy path must be absolute");
        }
        if (Refused("/") is { } top)
        {
            return Ignored(file, top);
        }
        var names = new List<string>(Split(file));
        var current = "/";
        var links = 0;
        while (names.Count > 0)
        {
            var name = names[0];
            names.RemoveAt(0);
            if (name == "..")
            {
                current = Parent(current); // judged on the way down: every folder above `current` was
                continue;
            }
            var next = current == "/" ? "/" + name : current + "/" + name;
            uint mode;
            string? why;
            try
            {
                (var owner, mode) = PosixFileStatus.Read(next);
                why = Judge(next, owner, mode) ?? PosixFileStatus.WritableByAcl(next);
            }
            catch (PosixCallException e) when (e.Errno is PosixFileStatus.NoEntry or PosixFileStatus.NotADirectory)
            {
                return new PosixPolicyLook(PosixPolicyFind.None);
            }
            catch (PosixCallException e) when (e.Errno == PosixFileStatus.AccessDenied)
            {
                return new PosixPolicyLook(PosixPolicyFind.Hidden, path: next); // `current`, judged IT's, lets this user not look in
            }
            if (why is not null)
            {
                return Ignored(file, why);
            }
            var type = mode & TypeBits;
            if (type == Link)
            {
                if (++links > MaxLinks)
                {
                    return Ignored(file, $"{file}: too many links");
                }
                var target = PosixFileStatus.ReadLink(next);
                names.InsertRange(0, Split(target));
                if (target.StartsWith("/", StringComparison.Ordinal))
                {
                    current = "/";
                }
                continue;
            }
            if (names.Count > 0)
            {
                if (type != Folder)
                {
                    return new PosixPolicyLook(PosixPolicyFind.None); // a file where a folder should be: nothing there
                }
                current = next;
                continue;
            }
            if (type == Folder)
            {
                return new PosixPolicyLook(PosixPolicyFind.None); // a folder is no file
            }
            return type == Regular
                ? new PosixPolicyLook(PosixPolicyFind.Found, path: next)
                : Ignored(file, $"{next} is not a regular file");
        }
        return new PosixPolicyLook(PosixPolicyFind.None); // the path ends in a folder
    }

    /// <summary>Not IT's, when there is something there; a path through a user's folder to no file is no policy, not a log line.</summary>
    private static PosixPolicyLook Ignored(string file, string why)
    {
        try
        {
            _ = PosixFileStatus.Read(file); // the link at the end, if it is one: something is there
            return new PosixPolicyLook(PosixPolicyFind.Ignored, why);
        }
        catch (PosixCallException e) when (e.Errno is PosixFileStatus.NoEntry or PosixFileStatus.NotADirectory)
        {
            return new PosixPolicyLook(PosixPolicyFind.None);
        }
        catch (IOException)
        {
            return new PosixPolicyLook(PosixPolicyFind.Ignored, why); // not known: the reason stays
        }
    }

    private static string? Refused(string path)
    {
        var (owner, mode) = PosixFileStatus.Read(path);
        return Judge(path, owner, mode) ?? PosixFileStatus.WritableByAcl(path);
    }

    private static IEnumerable<string> Split(string path) =>
        path.Split('/').Where(name => name.Length > 0 && name != ".");

    private static string Parent(string folder)
    {
        var cut = folder.LastIndexOf('/');
        return cut <= 0 ? "/" : folder.Substring(0, cut);
    }

    private const uint TypeBits = 0xF000; // S_IFMT
    private const uint Link = 0xA000; // S_IFLNK
    private const uint Folder = 0x4000; // S_IFDIR
    private const uint Regular = 0x8000; // S_IFREG
    private const uint GroupOrOthersWrite = 0x12; // S_IWGRP | S_IWOTH
}
