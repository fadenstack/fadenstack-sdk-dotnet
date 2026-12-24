using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Fadenstack.Agents;

/// <summary>A call into the C library that failed; <see cref="Errno"/> says why.</summary>
internal sealed class PosixCallException : IOException
{
    public PosixCallException(string message, int errno) : base($"{message} (error {errno})") => Errno = errno;

    public int Errno { get; }
}

/// <summary>
/// A file's owner (uid) and mode bits on Linux and macOS, which .NET has no API for: <c>statx</c> on Linux (its layout is the
/// kernel's, the same on every architecture; through <c>syscall</c> where the C library has no <c>statx</c>, as glibc before
/// 2.28 and musl before 1.2.5), <c>lstat</c> with 64-bit inodes on macOS. Also a link's target and, on macOS, whether an ACL
/// lets anybody write. Any failure throws, so a caller counts the file as not trusted. For <see cref="PosixPolicyTrust"/>.
/// </summary>
internal static class PosixFileStatus
{
    public const int NoEntry = 2; // ENOENT, the same on Linux and macOS
    public const int AccessDenied = 13; // EACCES
    public const int NotADirectory = 20; // ENOTDIR

    private const int AtCurrentFolder = -100; // AT_FDCWD
    private const int AtNoFollow = 0x100; // AT_SYMLINK_NOFOLLOW
    private const uint Wanted = 0x1 | 0x2 | 0x8; // STATX_TYPE | STATX_MODE | STATX_UID
    private const int StatxSize = 256;
    private const int MacStatSize = 144;

    /// <summary>The owner and the mode (with the file type bits) of <paramref name="path"/> itself: a link is not followed.</summary>
    /// <exception cref="PosixCallException">The status could not be read.</exception>
    /// <exception cref="PlatformNotSupportedException">Neither Linux nor macOS, or a Linux architecture without a known statx number.</exception>
    public static (uint Owner, uint Mode) Read(string path)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            try
            {
                return ReadLinux(path, bySyscall: false);
            }
            catch (EntryPointNotFoundException)
            {
                return ReadLinux(path, bySyscall: true); // a C library without statx
            }
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            var buffer = new byte[MacStatSize];
            var result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? MacLstat(path, buffer) : MacLstat64(path, buffer);
            if (result != 0)
            {
                throw new PosixCallException($"The status of {path} could not be read", Marshal.GetLastWin32Error());
            }
            // struct stat (64-bit inodes): st_dev int32 at 0, st_mode uint16 at 4, st_nlink uint16 at 6, st_ino uint64 at 8, st_uid at 16.
            return (Native32(buffer, 16), Native16(buffer, 4));
        }
        throw new PlatformNotSupportedException("The owner of a file is read on Linux and macOS only.");
    }

    /// <summary>Linux: statx through the C library's wrapper, or through <c>syscall</c> (for a test, too).</summary>
    internal static (uint Owner, uint Mode) ReadLinux(string path, bool bySyscall)
    {
        var buffer = new byte[StatxSize];
        var result = bySyscall
            ? (long)LinuxSyscall(StatxNumber(), AtCurrentFolder, path, AtNoFollow, Wanted, buffer)
            : LinuxStatx(AtCurrentFolder, path, AtNoFollow, Wanted, buffer);
        if (result != 0)
        {
            throw new PosixCallException($"The status of {path} could not be read", Marshal.GetLastWin32Error());
        }
        if ((Native32(buffer, 0) & Wanted) != Wanted)
        {
            throw new IOException($"The status of {path} came without its owner or mode.");
        }
        return (Native32(buffer, 20), Native16(buffer, 28)); // struct statx: stx_mask at 0, stx_uid at 20, stx_mode at 28
    }

    /// <summary>What the link at <paramref name="path"/> points to, as written in it (<c>readlink</c>).</summary>
    /// <exception cref="PosixCallException">It could not be read.</exception>
    public static string ReadLink(string path)
    {
        for (var size = 1024; size <= 65536; size *= 4)
        {
            var buffer = new byte[size];
            var length = (long)readlink(path, buffer, (IntPtr)size);
            if (length < 0)
            {
                throw new PosixCallException($"The link {path} could not be read", Marshal.GetLastWin32Error());
            }
            if (length < size)
            {
                return Encoding.UTF8.GetString(buffer, 0, (int)length);
            }
        }
        throw new IOException($"The link {path} is too long.");
    }

    /// <summary>
    /// macOS: why an ACL of <paramref name="path"/> itself lets somebody change it (write, append or add, delete, delete what a
    /// folder holds, change its permissions or owner), or null when none does; deny entries take away and pass. The mode bits do
    /// not show an ACL. Linux: null, as a POSIX ACL that lets others write shows in the group bits (its mask).
    /// </summary>
    /// <exception cref="PosixCallException">The ACL could not be read.</exception>
    public static string? WritableByAcl(string path)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return null;
        }
        var acl = MacAclGetLink(path, MacAclTypeExtended);
        if (acl == IntPtr.Zero)
        {
            var errno = Marshal.GetLastWin32Error();
            return errno == NoEntry ? null : throw new PosixCallException($"The ACL of {path} could not be read", errno); // ENOENT: none
        }
        try
        {
            for (var id = MacAclFirstEntry; MacAclGetEntry(acl, id, out var entry) == 0; id = MacAclNextEntry)
            {
                if (MacAclGetTagType(entry, out var tag) != 0 || MacAclGetPermset(entry, out var permset) != 0)
                {
                    throw new PosixCallException($"An ACL entry of {path} could not be read", Marshal.GetLastWin32Error());
                }
                if (tag != MacAclAllow)
                {
                    continue;
                }
                foreach (var perm in MacAclChanges)
                {
                    var set = MacAclGetPerm(permset, perm);
                    if (set < 0)
                    {
                        throw new PosixCallException($"An ACL entry of {path} could not be read", Marshal.GetLastWin32Error());
                    }
                    if (set > 0)
                    {
                        return $"{path} has an ACL that lets somebody change it";
                    }
                }
            }
            return null;
        }
        finally
        {
            MacAclFree(acl);
        }
    }

    private static uint Native32(byte[] buffer, int at) => BitConverter.IsLittleEndian
        ? BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(at, 4)) : BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(at, 4));

    private static uint Native16(byte[] buffer, int at) => BitConverter.IsLittleEndian
        ? BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(at, 2)) : BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(at, 2));

    /// <summary>statx's system call number on this Linux architecture (the kernel's unistd tables).</summary>
    private static IntPtr StatxNumber() => RuntimeInformation.ProcessArchitecture.ToString() switch
    {
        "X64" => (IntPtr)332,
        "Arm64" or "RiscV64" or "LoongArch64" => (IntPtr)291,
        "Arm" or "Armv6" => (IntPtr)397,
        "X86" or "Ppc64le" => (IntPtr)383,
        "S390x" => (IntPtr)379,
        var other => throw new PlatformNotSupportedException($"No statx system call number is known for {other}."),
    };

    private const int MacAclTypeExtended = 0x100; // ACL_TYPE_EXTENDED
    private const int MacAclFirstEntry = 0; // ACL_FIRST_ENTRY
    private const int MacAclNextEntry = -1; // ACL_NEXT_ENTRY
    private const int MacAclAllow = 1; // ACL_EXTENDED_ALLOW

    // ACL_WRITE_DATA (ACL_ADD_FILE), ACL_DELETE, ACL_APPEND_DATA (ACL_ADD_SUBDIRECTORY), ACL_DELETE_CHILD, ACL_WRITE_SECURITY, ACL_CHANGE_OWNER
    private static readonly int[] MacAclChanges = { 1 << 2, 1 << 4, 1 << 5, 1 << 6, 1 << 12, 1 << 13 };

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatx(int folder, string path, int flags, uint mask, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern IntPtr LinuxSyscall(IntPtr number, int folder, string path, int flags, uint mask, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int MacLstat(string path, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int MacLstat64(string path, [Out] byte[] buffer);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr readlink(string path, [Out] byte[] buffer, IntPtr size);

    [DllImport("libc", EntryPoint = "acl_get_link_np", SetLastError = true)]
    private static extern IntPtr MacAclGetLink(string path, int type);

    [DllImport("libc", EntryPoint = "acl_get_entry", SetLastError = true)]
    private static extern int MacAclGetEntry(IntPtr acl, int entryId, out IntPtr entry);

    [DllImport("libc", EntryPoint = "acl_get_tag_type", SetLastError = true)]
    private static extern int MacAclGetTagType(IntPtr entry, out int tag);

    [DllImport("libc", EntryPoint = "acl_get_permset", SetLastError = true)]
    private static extern int MacAclGetPermset(IntPtr entry, out IntPtr permset);

    [DllImport("libc", EntryPoint = "acl_get_perm_np", SetLastError = true)]
    private static extern int MacAclGetPerm(IntPtr permset, int perm);

    [DllImport("libc", EntryPoint = "acl_free")]
    private static extern int MacAclFree(IntPtr acl);
}
