using Microsoft.Win32.SafeHandles;

namespace p3_rec;

/// <summary>
/// Shared policy for user-private local state (single-instance lock/socket, diagnostic log):
/// rejects shared temp dirs and symlinked bases, and creates/restricts directories as 0700 on Unix.
/// </summary>
internal static class UserPrivatePaths
{
    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static bool IsSafeUnixBaseDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('/'))
        {
            return false;
        }

        string normalized = NormalizeUnixPath(path);
        bool isSharedTemp =
            normalized.Equals("/tmp", StringComparison.Ordinal) ||
            normalized.StartsWith("/tmp/", StringComparison.Ordinal) ||
            normalized.Equals("/var/tmp", StringComparison.Ordinal) ||
            normalized.StartsWith("/var/tmp/", StringComparison.Ordinal) ||
            normalized.Equals("/dev/shm", StringComparison.Ordinal) ||
            normalized.StartsWith("/dev/shm/", StringComparison.Ordinal);

        if (isSharedTemp)
        {
            return false;
        }

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                if (new DirectoryInfo(normalized).LinkTarget is not null)
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    public static string NormalizeUnixPath(string path)
    {
        var stack = new List<string>();
        foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (stack.Count > 0)
                {
                    stack.RemoveAt(stack.Count - 1);
                }
                continue;
            }

            stack.Add(part);
        }

        return "/" + string.Join('/', stack);
    }

    /// <summary>
    /// Creates <paramref name="directory"/> (0700 on Unix) or tightens an existing one.
    /// Rejects symlinks/reparse points on both platforms. On Linux, opens the directory fd with
    /// O_DIRECTORY | O_NOFOLLOW and applies fchmod/fstat on the open handle to eliminate TOCTOU races.
    /// </summary>
    public static void EnsurePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            string normalizedWin = directory.TrimEnd('\\', '/');
            if (string.IsNullOrEmpty(normalizedWin))
            {
                throw new UnauthorizedAccessException("Private state directory cannot be empty.");
            }

            Directory.CreateDirectory(normalizedWin);
            var dirInfo = new DirectoryInfo(normalizedWin);
            if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint) || dirInfo.LinkTarget is not null)
            {
                throw new UnauthorizedAccessException("Private state directory must not be a symlink or junction.");
            }

            return;
        }

        // Trim trailing slashes so open/lstat checks the directory entry itself rather than following a symlink.
        string normalized = directory.TrimEnd('/');
        if (string.IsNullOrEmpty(normalized))
        {
            throw new UnauthorizedAccessException("Private state directory cannot be the filesystem root.");
        }

        Directory.CreateDirectory(normalized, PrivateDirectoryMode);

        if (OperatingSystem.IsLinux())
        {
            // Atomic O_DIRECTORY | O_NOFOLLOW + uid ownership check + fd-based fchmod/fstat eliminates TOCTOU and foreign-owned dirs.
            using SafeFileHandle dirHandle = Posix.OpenDirectoryNoFollow(normalized, requireCurrentUserOwner: true);
            File.SetUnixFileMode(dirHandle, PrivateDirectoryMode);
            if (File.GetUnixFileMode(dirHandle) != PrivateDirectoryMode)
            {
                throw new UnauthorizedAccessException("Private state directory permissions could not be restricted.");
            }

            return;
        }

        if (new DirectoryInfo(normalized).LinkTarget is not null)
        {
            throw new UnauthorizedAccessException("Private state directory must not be a symlink.");
        }

        File.SetUnixFileMode(normalized, PrivateDirectoryMode);
        if (File.GetUnixFileMode(normalized) != PrivateDirectoryMode)
        {
            throw new UnauthorizedAccessException("Private state directory permissions could not be restricted.");
        }
    }

    /// <summary>
    /// The per-user folder for diagnostic logs inside the system temp directory: <c>%TEMP%\FairPlay</c> on Windows
    /// (already per-user), <c>${TMPDIR:-/tmp}/fairplay-&lt;user&gt;</c> on Linux. /tmp is shared, so on Linux the
    /// folder must be ours, 0700 and not a symlink; if another user planted that name, a fresh random folder is used.
    /// Returns null when no safe folder can be made.
    /// </summary>
    public static string? ResolveTempLogDirectory(string? tempRoot = null, string? userName = null)
    {
        bool customTempRoot = tempRoot is not null;
        tempRoot ??= Path.GetTempPath();
        if (OperatingSystem.IsWindows())
        {
            string windowsDir = Path.Combine(tempRoot, "FairPlay");
            try
            {
                EnsurePrivateDirectory(windowsDir);
                return windowsDir;
            }
            catch
            {
                return null;
            }
        }

        string preferred = Path.Combine(tempRoot, $"fairplay-{SanitizeName(userName ?? Environment.UserName)}");
        try
        {
            EnsurePrivateDirectory(preferred);
            return preferred;
        }
        catch
        {
            // Name taken by another user, or not restrictable: fall through to a unique private folder.
        }

        try
        {
            if (customTempRoot)
            {
                string fallback = Path.Combine(tempRoot, $"fairplay-{Guid.NewGuid():N}");
                EnsurePrivateDirectory(fallback);
                return fallback;
            }

            // mkdtemp-style: unique name, created 0700 atomically.
            return Directory.CreateTempSubdirectory("fairplay-").FullName;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeName(string name)
    {
        var chars = name.Where(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-').ToArray();
        return chars.Length == 0 ? "user" : new string(chars);
    }
}
