namespace Fadenstack.Agents;

/// <summary>
/// Linux and macOS: whether a policy file is IT's, by the owner and mode bits of the file and of each folder above it
/// (<see cref="PosixFileStatus"/>). What <see cref="PolicyFileTrust"/> is on Windows. Elsewhere it throws
/// <see cref="PlatformNotSupportedException"/>.
/// </summary>
internal static class PosixPolicyTrust
{
    /// <summary>
    /// Linux and macOS: why the object at <paramref name="name"/> is not IT's, by its owner (uid) and mode bits; null when it is:
    /// root owns it, and neither its group nor others may write it. A link's own mode bits say nothing (Linux gives every link
    /// 0777), so a link is judged by its owner only.
    /// </summary>
    public static string? Judge(string name, uint owner, uint mode)
    {
        if (owner != 0)
        {
            return $"{name} is owned by uid {owner}, not by root";
        }
        if ((mode & PosixType) != PosixLink && (mode & GroupOrOthersWrite) != 0)
        {
            return $"{name} can be written by its group or others";
        }
        return null;
    }

    /// <summary>
    /// Linux and macOS: why <paramref name="file"/> is not IT's, or null when it is: the file, and each folder above it up to
    /// <c>/</c> (of the path as given, each link judged as itself, and of the real path), as <see cref="Judge"/> judges them.
    /// <c>/etc</c>, <c>/Library/Application Support</c> and <c>/Library/Managed Preferences</c> pass as they come. A status that
    /// cannot be read throws (<see cref="IOException"/>, <see cref="PlatformNotSupportedException"/> elsewhere): the caller counts
    /// the file as not IT's.
    /// </summary>
    public static string? Check(string file)
    {
        var full = PosixFull(file);
        var real = PosixFileStatus.RealPath(full);
        var (owner, mode) = PosixFileStatus.Read(real, follow: true);
        if (Judge(real, owner, mode) is { } why)
        {
            return why;
        }
        if (CheckFolders(full) is { } folders)
        {
            return folders;
        }
        // A file that is a link: the folders it leads to are judged too.
        var realFolder = Path.GetDirectoryName(real);
        return realFolder is null ? null : Chain(realFolder, follow: true);
    }

    /// <summary>
    /// Linux and macOS: why the folders above <paramref name="file"/> are not IT's, or null when they are, as
    /// <see cref="Check"/> judges them, without the file. For a file that is there but cannot be read: in IT's folders it
    /// is IT's lock. Throws as <see cref="Check"/> does.
    /// </summary>
    public static string? CheckFolders(string file)
    {
        var folder = Path.GetDirectoryName(PosixFull(file)) ?? throw new ArgumentException("A policy file is needed.", nameof(file));
        return Chain(folder, follow: false) ?? Chain(PosixFileStatus.RealPath(folder), follow: true);
    }

    private static string? Chain(string start, bool follow)
    {
        for (var folder = start; ; )
        {
            var (owner, mode) = PosixFileStatus.Read(folder, follow);
            if (Judge(folder, owner, mode) is { } why)
            {
                return why;
            }
            var parent = Path.GetDirectoryName(folder);
            if (string.IsNullOrEmpty(parent) || parent == folder)
            {
                return null;
            }
            folder = parent;
        }
    }

    private static string PosixFull(string file)
    {
        if (string.IsNullOrWhiteSpace(file))
        {
            throw new ArgumentException("A policy file is needed.", nameof(file));
        }
        return Path.GetFullPath(file);
    }

    private const uint PosixType = 0xF000; // S_IFMT
    private const uint PosixLink = 0xA000; // S_IFLNK
    private const uint GroupOrOthersWrite = 0x12; // S_IWGRP | S_IWOTH
}
