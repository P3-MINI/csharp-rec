using System.Runtime.InteropServices;

namespace p3_rec;

/// <summary>ffmpeg executable could not be located; its message is already user-facing.</summary>
internal sealed class FFmpegNotFoundException(string message) : InvalidOperationException(message);

/// <summary>Named admin-protected Windows roots used for token expansion and allowlist checks.</summary>
internal sealed record TrustedWindowsRoots(
    string? ProgramFiles,
    string? ProgramFilesX86,
    string? System32,
    string WindowsDir)
{
    public static readonly TrustedWindowsRoots Default = new(
        @"C:\Program Files\",
        @"C:\Program Files (x86)\",
        @"C:\Windows\System32\",
        @"C:\Windows");

    public IReadOnlyList<string> AllowedRoots
    {
        get
        {
            var list = new List<string>(3);
            AddRoot(list, ProgramFiles);
            AddRoot(list, ProgramFilesX86);
            AddRoot(list, System32);
            return list;
        }
    }

    public IEnumerable<string> GetWellKnownFFmpegPaths()
    {
        if (!string.IsNullOrWhiteSpace(ProgramFiles))
        {
            yield return ProgramFiles.TrimEnd('\\') + @"\ffmpeg\bin\ffmpeg.exe";
        }

        if (!string.IsNullOrWhiteSpace(ProgramFilesX86))
        {
            yield return ProgramFilesX86.TrimEnd('\\') + @"\ffmpeg\bin\ffmpeg.exe";
        }
    }

    private static void AddRoot(List<string> roots, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            roots.Add(path.TrimEnd('\\') + '\\');
        }
    }
}

/// <summary>
/// Resolves the ffmpeg executable from trusted system paths first, then the application directory,
/// and (on Windows) an allowlisted set of admin-protected machine-wide PATH directories.
/// Never searches user PATH, CWD, UNC shares, or process-env-expanded paths.
/// </summary>
internal static class FFmpegExecutableResolver
{
    private static readonly string[] TrustedLinuxPaths =
    [
        "/usr/bin/ffmpeg",
        "/usr/local/bin/ffmpeg",
        "/bin/ffmpeg"
    ];

    public static string Resolve(
        OSPlatform platform,
        string? configuredPath,
        Func<string, bool>? fileExists = null,
        string? baseDirectory = null,
        string? machinePathEnv = null,
        TrustedWindowsRoots? trustedWindowsRoots = null)
    {
        bool checkSymlinks = fileExists is null;
        fileExists ??= File.Exists;
        baseDirectory ??= AppContext.BaseDirectory;

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return configuredPath;
        }

        if (platform == OSPlatform.Linux)
        {
            return ResolveLinux(fileExists, baseDirectory);
        }

        if (platform == OSPlatform.Windows)
        {
            return ResolveWindows(fileExists, checkSymlinks, baseDirectory, machinePathEnv, trustedWindowsRoots);
        }

        throw new PlatformNotSupportedException("Unsupported operating system. Only Linux and Windows are supported.");
    }

    private static string ResolveLinux(Func<string, bool> fileExists, string baseDirectory)
    {
        // Prefer trusted root-owned system locations before baseDirectory on Linux.
        foreach (string candidate in TrustedLinuxPaths)
        {
            if (fileExists(candidate))
            {
                return candidate;
            }
        }

        string bundled = baseDirectory.TrimEnd('/', '\\') + "/ffmpeg";
        if (fileExists(bundled))
        {
            return bundled;
        }

        throw new FFmpegNotFoundException(
            "FFmpeg was not found in trusted system locations (/usr/bin/ffmpeg, /usr/local/bin/ffmpeg, /bin/ffmpeg) or the application directory.");
    }

    private static string ResolveWindows(
        Func<string, bool> fileExists,
        bool checkSymlinks,
        string baseDirectory,
        string? machinePathEnv,
        TrustedWindowsRoots? trustedWindowsRoots)
    {
        TrustedWindowsRoots roots = trustedWindowsRoots ?? ResolveTrustedWindowsRoots();

        // Prefer local admin-protected system installs before baseDirectory (which may live on an SMB share).
        foreach (string candidate in roots.GetWellKnownFFmpegPaths())
        {
            if (IsUsableWindowsExecutable(candidate, fileExists, checkSymlinks))
            {
                return candidate;
            }
        }

        string bundled = baseDirectory.TrimEnd('\\', '/') + @"\ffmpeg.exe";
        if (IsUsableWindowsExecutable(bundled, fileExists, checkSymlinks))
        {
            return bundled;
        }

        // Read raw unexpanded HKLM Machine PATH on Windows so process env overrides (e.g., set SystemRoot=X:)
        // cannot redirect %SystemRoot%\System32 to a student-controlled folder.
        string? rawMachinePath = machinePathEnv;
        if (rawMachinePath is null && OperatingSystem.IsWindows())
        {
            rawMachinePath = Win32.ReadRawMachinePath();
        }

        if (!string.IsNullOrWhiteSpace(rawMachinePath))
        {
            IReadOnlyList<string> allowedRoots = roots.AllowedRoots;
            string programFiles = (roots.ProgramFiles ?? TrustedWindowsRoots.Default.ProgramFiles!).TrimEnd('\\');
            string programFilesX86 = (roots.ProgramFilesX86 ?? TrustedWindowsRoots.Default.ProgramFilesX86!).TrimEnd('\\');
            string windowsDir = roots.WindowsDir.TrimEnd('\\');

            foreach (string rawEntry in rawMachinePath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string expanded = ExpandTrustedWindowsTokens(rawEntry.Trim('"').Trim(), windowsDir, programFiles, programFilesX86);
                if (!IsSafeWindowsMachinePathEntry(expanded, allowedRoots))
                {
                    continue;
                }

                string candidate = expanded.TrimEnd('\\') + @"\ffmpeg.exe";
                if (IsUsableWindowsExecutable(candidate, fileExists, checkSymlinks))
                {
                    return candidate;
                }
            }
        }

        throw new FFmpegNotFoundException(
            "FFmpeg (ffmpeg.exe) was not found in Program Files, the application directory, or trusted system PATH.");
    }

    internal static string ExpandTrustedWindowsTokens(
        string entry,
        string windowsDir,
        string programFilesDir,
        string programFilesX86Dir)
    {
        if (!entry.Contains('%'))
        {
            return entry;
        }

        return entry
            .Replace("%SystemRoot%", windowsDir, StringComparison.OrdinalIgnoreCase)
            .Replace("%windir%", windowsDir, StringComparison.OrdinalIgnoreCase)
            .Replace("%ProgramFiles%", programFilesDir, StringComparison.OrdinalIgnoreCase)
            .Replace("%ProgramFiles(x86)%", programFilesX86Dir, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Strict allowlist for Windows Machine PATH entries: must be a local drive absolute path without
    /// unexpanded tokens or traversal segments, residing strictly under an admin-protected OS root.
    /// </summary>
    internal static bool IsSafeWindowsMachinePathEntry(string path, IReadOnlyList<string>? trustedRoots = null)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
        {
            return false;
        }

        if (path.Contains('%') || path.Contains('/'))
        {
            return false;
        }

        foreach (string segment in path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..")
            {
                return false;
            }
        }

        string padded = path.EndsWith('\\') ? path : path + '\\';
        IReadOnlyList<string> allowedRoots = trustedRoots ?? TrustedWindowsRoots.Default.AllowedRoots;
        foreach (string root in allowedRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string normalizedRoot = root.EndsWith('\\') ? root : root + '\\';
            if (padded.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static TrustedWindowsRoots ResolveTrustedWindowsRoots()
    {
        if (!OperatingSystem.IsWindows())
        {
            return TrustedWindowsRoots.Default;
        }

        string? pf = NullIfBlank(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        string? pf86 = NullIfBlank(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        string? sys32 = NullIfBlank(Environment.GetFolderPath(Environment.SpecialFolder.System));
        string? win = NullIfBlank(Environment.GetFolderPath(Environment.SpecialFolder.Windows));

        return new TrustedWindowsRoots(
            pf ?? TrustedWindowsRoots.Default.ProgramFiles,
            pf86 ?? TrustedWindowsRoots.Default.ProgramFilesX86,
            sys32 ?? TrustedWindowsRoots.Default.System32,
            win ?? TrustedWindowsRoots.Default.WindowsDir);
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.TrimEnd('\\') + '\\';

    private static bool IsUsableWindowsExecutable(string path, Func<string, bool> fileExists, bool checkSymlinks)
    {
        if (!fileExists(path))
        {
            return false;
        }

        if (!checkSymlinks)
        {
            return true;
        }

        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            return !attrs.HasFlag(FileAttributes.ReparsePoint) && new FileInfo(path).LinkTarget is null;
        }
        catch
        {
            return false;
        }
    }
}
