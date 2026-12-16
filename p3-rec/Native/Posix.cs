using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace p3_rec;

/// <summary>Minimal Linux open(2)/statx(2) helpers with O_NOFOLLOW to eliminate symlink TOCTOU and non-regular file opens.</summary>
internal static partial class Posix
{
    private const int O_RDONLY = 0x0;
    private const int O_WRONLY = 0x1;
    private const int O_NONBLOCK = 0x800;
    private const int O_CLOEXEC = 0x80000;
    private const int O_SYNC = 0x101000;
    private const int O_PATH = 0x200000;

    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x0001;
    private const uint StatxUid = 0x0008;
    private const ushort FileTypeMask = 0xF000;
    private const ushort RegularFileMode = 0x8000;

    // Linux uapi/asm/fcntl.h differs between x86_64 and arm/arm64 for O_DIRECTORY and O_NOFOLLOW:
    //   x86_64:    O_DIRECTORY = 0200000 (0x10000), O_NOFOLLOW = 0400000 (0x20000)
    //   arm/arm64: O_DIRECTORY = 0040000 (0x04000), O_NOFOLLOW = 0100000 (0x08000)
    internal static int DirectoryFlagFor(Architecture arch) =>
        arch is Architecture.Arm64 or Architecture.Arm ? 0x4000 : 0x10000;

    internal static int NoFollowFlagFor(Architecture arch) =>
        arch is Architecture.Arm64 or Architecture.Arm ? 0x8000 : 0x20000;

    private static int O_DIRECTORY => DirectoryFlagFor(RuntimeInformation.ProcessArchitecture);
    private static int O_NOFOLLOW => NoFollowFlagFor(RuntimeInformation.ProcessArchitecture);

    private const int Enoent = 2;
    private const int Enxio = 6;
    private const int Eacces = 13;
    private const int Enotdir = 20;
    private const int Eisdir = 21;
    private const int Eloop = 40;

    // Fixed cross-architecture Linux UAPI struct statx (256 bytes, 8-byte aligned; stx_mask=0, stx_attributes=8, stx_uid=20, stx_mode=28).
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct StatxBuf
    {
        [FieldOffset(0)]
        public uint Mask;

        [FieldOffset(8)]
        public ulong Attributes;

        [FieldOffset(20)]
        public uint Uid;

        [FieldOffset(28)]
        public ushort Mode;
    }

    [SupportedOSPlatform("linux")]
    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags, uint mode);

    [SupportedOSPlatform("linux")]
    [LibraryImport("libc", EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenAt(int dirfd, string pathname, int flags, uint mode);

    [SupportedOSPlatform("linux")]
    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Statx(int dirfd, string pathname, int flags, uint mask, out StatxBuf statxbuf);

    [SupportedOSPlatform("linux")]
    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUid();

    /// <summary>Opens an existing directory without following symlinks (O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC).</summary>
    [SupportedOSPlatform("linux")]
    public static SafeFileHandle OpenDirectoryNoFollow(string path, bool requireCurrentUserOwner = false)
    {
        // Trim trailing '/' (except root "/") so Linux never resolves a leaf symlink before applying O_NOFOLLOW.
        string normalized = path == "/" ? "/" : path.TrimEnd('/');
        if (string.IsNullOrEmpty(normalized))
        {
            throw new UnauthorizedAccessException("Directory path is empty.");
        }

        int fd = Open(normalized, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC, 0);
        if (fd < 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            if (errno is Eloop or Enotdir or Eacces)
            {
                throw new UnauthorizedAccessException("Directory is inaccessible or a symlink.");
            }

            throw new IOException($"Unable to open directory (errno {errno}).", errno);
        }

        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (!requireCurrentUserOwner)
        {
            return handle;
        }

        try
        {
            if (Statx(fd, string.Empty, AtEmptyPath, StatxUid, out StatxBuf buf) != 0 ||
                (buf.Mask & StatxUid) == 0 ||
                buf.Uid != GetEffectiveUid())
            {
                handle.Dispose();
                throw new UnauthorizedAccessException("Directory is not owned by the current user.");
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens an existing file for write without following symlinks (O_WRONLY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK)
    /// and verifies via statx(2) on the open fd that it is a regular file (S_IFREG), atomically rejecting
    /// symlinks, directories, FIFOs (readerless or with active readers), sockets, and device nodes.
    /// When <paramref name="walkNoFollowFromDirectory"/> is provided, every intermediate directory segment beneath it
    /// is also opened atomically via openat(..., O_DIRECTORY | O_NOFOLLOW) to eliminate intermediate symlink TOCTOU.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static SafeFileHandle OpenRegularFileForWriteNoFollow(
        string path,
        bool writeThrough,
        string? walkNoFollowFromDirectory = null)
    {
        int flags = O_WRONLY | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK | (writeThrough ? O_SYNC : 0);
        int fd;
        if (walkNoFollowFromDirectory is not null)
        {
            // Fail closed when a validated walk root was requested so we never silently skip intermediate O_NOFOLLOW checks.
            if (!TryExtractRelativeSegments(path, walkNoFollowFromDirectory, out string startDir, out string[] segments))
            {
                throw new InvalidOperationException("Target path is outside the validated directory root.");
            }

            fd = OpenWithNoFollowWalk(startDir, segments, flags);
        }
        else
        {
            fd = OpenLeafOrThrow(Open(path, flags, 0));
        }

        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            if (Statx(fd, string.Empty, AtEmptyPath, StatxType, out StatxBuf buf) != 0 ||
                (buf.Mask & StatxType) == 0 ||
                (buf.Mode & FileTypeMask) != RegularFileMode)
            {
                handle.Dispose();
                throw new InvalidOperationException("Target path is not a regular file.");
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("linux")]
    private static int OpenWithNoFollowWalk(string startDir, string[] segments, int leafFlags)
    {
        // Use O_PATH so execute-only (e.g. 0711/0733) share directories can be traversed via openat(2)
        // without requiring read/list permission on the directory itself.
        int rootFd = Open(startDir, O_PATH | O_DIRECTORY | O_CLOEXEC, 0);
        if (rootFd < 0)
        {
            throw MapDirectoryOpenErrno(Marshal.GetLastPInvokeError());
        }

        SafeFileHandle currentDir = new(rootFd, ownsHandle: true);
        try
        {
            int dirFlags = O_PATH | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                int nextFd = OpenAt((int)currentDir.DangerousGetHandle(), segments[i], dirFlags, 0);
                if (nextFd < 0)
                {
                    throw MapDirectoryOpenErrno(Marshal.GetLastPInvokeError());
                }

                SafeFileHandle nextDir = new(nextFd, ownsHandle: true);
                currentDir.Dispose();
                currentDir = nextDir;
            }

            return OpenLeafOrThrow(OpenAt((int)currentDir.DangerousGetHandle(), segments[^1], leafFlags, 0));
        }
        finally
        {
            currentDir.Dispose();
        }
    }

    private static bool TryExtractRelativeSegments(
        string fullPath,
        string? walkNoFollowFromDirectory,
        out string startDir,
        out string[] segments)
    {
        startDir = string.Empty;
        segments = [];

        if (string.IsNullOrEmpty(walkNoFollowFromDirectory) || !fullPath.StartsWith('/'))
        {
            return false;
        }

        string normalizedStart = walkNoFollowFromDirectory == "/"
            ? "/"
            : walkNoFollowFromDirectory.TrimEnd('/');
        if (string.IsNullOrEmpty(normalizedStart))
        {
            normalizedStart = "/";
        }

        string relative;
        if (normalizedStart == "/")
        {
            relative = fullPath[1..];
        }
        else if (fullPath.StartsWith(normalizedStart + "/", StringComparison.Ordinal))
        {
            relative = fullPath[(normalizedStart.Length + 1)..];
        }
        else
        {
            return false;
        }

        string[] parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(static part => part is "." or ".."))
        {
            return false;
        }

        startDir = normalizedStart;
        segments = parts;
        return true;
    }

    private static int OpenLeafOrThrow(int fd)
    {
        if (fd >= 0)
        {
            return fd;
        }

        int errno = Marshal.GetLastPInvokeError();
        throw errno switch
        {
            Enoent => new FileNotFoundException("File not found."),
            Enotdir => new DirectoryNotFoundException("Directory not found."),
            Eacces => new UnauthorizedAccessException("Access denied."),
            Eloop or Eisdir or Enxio => new InvalidOperationException("Target path is not a regular file."),
            _ => new IOException($"Failed to open file (errno {errno}).", errno)
        };
    }

    private static Exception MapDirectoryOpenErrno(int errno) => errno switch
    {
        Enoent or Enotdir => new DirectoryNotFoundException("Directory not found."),
        Eacces => new UnauthorizedAccessException("Access denied."),
        Eloop => new InvalidOperationException("Recording storage directory contains an unsupported symlink."),
        _ => new IOException($"Failed to open directory (errno {errno}).", errno)
    };
}
