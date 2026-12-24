using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Fadenstack.Agents;

/// <summary>
/// A file's owner (uid) and mode bits on Linux and macOS, which .NET has no API for: <c>statx</c> on Linux (its layout is the
/// kernel's, the same on x64 and arm64), <c>stat</c> and <c>lstat</c> with 64-bit inodes on macOS. Any failure throws, so a
/// caller counts the file as not trusted. For <see cref="PosixPolicyTrust.Check"/>.
/// </summary>
internal static class PosixFileStatus
{
    private const int AtCurrentFolder = -100; // AT_FDCWD
    private const int AtNoFollow = 0x100; // AT_SYMLINK_NOFOLLOW
    private const uint Wanted = 0x1 | 0x2 | 0x8; // STATX_TYPE | STATX_MODE | STATX_UID
    private const int StatxSize = 256;
    private const int MacStatSize = 144;

    /// <summary>The owner and the mode (with the file type bits) of <paramref name="path"/>; a link itself when not <paramref name="follow"/>.</summary>
    /// <exception cref="IOException">The status could not be read.</exception>
    /// <exception cref="PlatformNotSupportedException">Neither Linux nor macOS.</exception>
    public static (uint Owner, uint Mode) Read(string path, bool follow)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var buffer = new byte[StatxSize];
            if (LinuxStatx(AtCurrentFolder, path, follow ? 0 : AtNoFollow, Wanted, buffer) != 0)
            {
                throw new IOException($"The status of {path} could not be read (error {Marshal.GetLastWin32Error()}).");
            }
            if ((BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4)) & Wanted) != Wanted)
            {
                throw new IOException($"The status of {path} came without its owner or mode.");
            }
            return (BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(20, 4)), BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(28, 2)));
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            var buffer = new byte[MacStatSize];
            var arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
            var result = (follow, arm) switch
            {
                (true, true) => MacStat(path, buffer),
                (false, true) => MacLstat(path, buffer),
                (true, false) => MacStat64(path, buffer),
                (false, false) => MacLstat64(path, buffer),
            };
            if (result != 0)
            {
                throw new IOException($"The status of {path} could not be read (error {Marshal.GetLastWin32Error()}).");
            }
            // struct stat (64-bit inodes): st_dev int32 at 0, st_mode uint16 at 4, st_nlink uint16 at 6, st_ino uint64 at 8, st_uid at 16.
            return (BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(16, 4)), BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(4, 2)));
        }
        throw new PlatformNotSupportedException("The owner of a file is read on Linux and macOS only.");
    }

    /// <summary>The path with every link resolved (<c>realpath</c>).</summary>
    /// <exception cref="IOException">It could not be resolved.</exception>
    public static string RealPath(string path)
    {
        var resolved = realpath(path, IntPtr.Zero);
        if (resolved == IntPtr.Zero)
        {
            throw new IOException($"{path} could not be resolved (error {Marshal.GetLastWin32Error()}).");
        }
        try
        {
            return Marshal.PtrToStringAnsi(resolved) ?? throw new IOException($"{path} could not be resolved."); // UTF-8 on these systems
        }
        finally
        {
            free(resolved);
        }
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatx(int folder, string path, int flags, uint mask, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    private static extern int MacStat(string path, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int MacLstat(string path, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)]
    private static extern int MacStat64(string path, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int MacLstat64(string path, [Out] byte[] buffer);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr realpath(string path, IntPtr resolvedPath);

    [DllImport("libc")]
    private static extern void free(IntPtr pointer);
}
