using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace p3_rec;

/// <summary>
/// Installs the platform-appropriate FairPlay desktop shortcut (<c>fairplay.desktop</c> on Linux,
/// <c>FairPlay Recorder.lnk</c> on Windows) on first run without overwriting existing files or failing app startup.
/// </summary>
public sealed class DesktopShortcutInstaller
{
    internal const string LinuxResourceName = "p3_rec.Shortcuts.fairplay.desktop";
    internal const string LinuxShortcutFileName = "fairplay.desktop";
    internal const string WindowsShortcutFileName = "FairPlay Recorder.lnk";
    internal const string WindowsTargetExecutable = @"\\nonus\teachers\hermant\public\p3-rec-windows\p3-rec.exe";
    internal const string WindowsShortcutDescription = "MINI FairPlay desktop screen recorder";
    private const string GioExecutable = "/usr/bin/gio";
    private static readonly TimeSpan GioTimeout = TimeSpan.FromSeconds(2);
    private static readonly UnixFileMode ExecutableDesktopFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly OSPlatform _platform;
    private readonly string? _desktopDirectory;
    private readonly IRecorderDiagnostics _diagnostics;
    private readonly Action<string, byte[]>? _markLinuxDesktopFileTrusted;
    private readonly Action<string, string, string?, string?>? _createWindowsShortcut;

    public DesktopShortcutInstaller(
        OSPlatform platform,
        string? desktopDirectory,
        IRecorderDiagnostics? diagnostics = null)
        : this(
            platform,
            desktopDirectory,
            diagnostics,
            markLinuxDesktopFileTrusted: null,
            createWindowsShortcut: OperatingSystem.IsWindows() ? CreateDefaultWindowsShortcut : null)
    {
    }

    internal DesktopShortcutInstaller(
        OSPlatform platform,
        string? desktopDirectory,
        IRecorderDiagnostics? diagnostics,
        Action<string, byte[]>? markLinuxDesktopFileTrusted,
        Action<string, string, string?, string?>? createWindowsShortcut = null)
    {
        // No fallback to the real Desktop here: only CreateDefault resolves it, so tests can never write there.
        _platform = platform;
        _desktopDirectory = desktopDirectory;
        _diagnostics = diagnostics ?? NullRecorderDiagnostics.Instance;
        _markLinuxDesktopFileTrusted = markLinuxDesktopFileTrusted;
        _createWindowsShortcut = createWindowsShortcut;
    }

    public static DesktopShortcutInstaller CreateDefault(IHostEnvironment environment, IRecorderDiagnostics? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return new DesktopShortcutInstaller(
            environment.Platform,
            ResolveDesktopDirectory(),
            diagnostics,
            TryMarkLinuxDesktopFileTrusted,
            CreateDefaultWindowsShortcut);
    }

    public bool EnsureInstalled()
    {
        if (_platform != OSPlatform.Windows && _platform != OSPlatform.Linux)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(_desktopDirectory) || !Directory.Exists(_desktopDirectory))
        {
            return false;
        }

        // Trim trailing separators so lstat inspects the desktop directory entry itself.
        string normalizedDesktopDir = _desktopDirectory.TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(normalizedDesktopDir) ||
            !Path.IsPathFullyQualified(normalizedDesktopDir) ||
            new DirectoryInfo(normalizedDesktopDir).LinkTarget is not null)
        {
            _diagnostics.Warn("Desktop directory is invalid or a symlink; skipping shortcut installation.");
            return false;
        }

        return _platform == OSPlatform.Windows
            ? EnsureWindowsShortcutInstalled(normalizedDesktopDir)
            : EnsureLinuxDesktopEntryInstalled(normalizedDesktopDir);
    }

    private bool EnsureWindowsShortcutInstalled(string normalizedDesktopDir)
    {
        if (_createWindowsShortcut is null)
        {
            return false;
        }

        string targetPath = Path.Combine(normalizedDesktopDir, WindowsShortcutFileName);
        if (File.Exists(targetPath) || Directory.Exists(targetPath) || new FileInfo(targetPath).LinkTarget is not null)
        {
            return false;
        }

        try
        {
            string? workingDirectory = ResolveWindowsWorkingDirectory();
            _createWindowsShortcut(targetPath, WindowsTargetExecutable, workingDirectory, WindowsShortcutDescription);
            _diagnostics.Info($"Installed desktop shortcut ({WindowsShortcutFileName}).");
            return true;
        }
        catch (Exception ex)
        {
            TryDeletePartialFile(targetPath);
            _diagnostics.Warn($"Could not install desktop shortcut ({ex.GetType().Name}).");
            return false;
        }
    }

    private bool EnsureLinuxDesktopEntryInstalled(string normalizedDesktopDir)
    {
        string? createdTargetPath = null;
        try
        {
            string targetPath = Path.Combine(normalizedDesktopDir, LinuxShortcutFileName);

            // Fast-path check before reading resource (FileMode.CreateNew below enforces atomicity).
            if (File.Exists(targetPath) || Directory.Exists(targetPath) || new FileInfo(targetPath).LinkTarget is not null)
            {
                return false;
            }

            string? content = ReadEmbeddedResourceText(LinuxResourceName);
            if (string.IsNullOrWhiteSpace(content))
            {
                _diagnostics.Warn("Embedded desktop shortcut resource was not found.");
                return false;
            }

            string normalized = NormalizeLineEndings(content);
            byte[] bytes = Encoding.UTF8.GetBytes(normalized);

            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };

            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = ExecutableDesktopFileMode;
            }

            using (var stream = new FileStream(targetPath, options))
            {
                createdTargetPath = targetPath;
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();

                if (!OperatingSystem.IsWindows())
                {
                    // Apply executable bit on the open fd (fchmod) so restrictive umasks never strip it.
                    try
                    {
                        File.SetUnixFileMode(stream.SafeFileHandle, ExecutableDesktopFileMode);
                    }
                    catch (Exception ex)
                    {
                        _diagnostics.Warn($"Could not set executable mode on desktop shortcut ({ex.GetType().Name}).");
                    }
                }
            }

            // Write and flush succeeded; never delete the shortcut if post-install desktop metadata fails.
            createdTargetPath = null;

            if (!OperatingSystem.IsWindows() && _markLinuxDesktopFileTrusted is not null)
            {
                _markLinuxDesktopFileTrusted(targetPath, bytes);
                // Touch mtime after gio writes GVfs metadata so GNOME DING / XFCE re-reads trust immediately.
                try
                {
                    File.SetLastWriteTimeUtc(targetPath, DateTime.UtcNow);
                }
                catch
                {
                    // Best effort only.
                }
            }

            _diagnostics.Info($"Installed desktop shortcut ({LinuxShortcutFileName}).");
            return true;
        }
        catch (IOException)
        {
            // If we created a partial/0-byte file before Write/Flush failed, remove it so the next launch can retry.
            TryDeletePartialFile(createdTargetPath);
            return false;
        }
        catch (Exception ex)
        {
            TryDeletePartialFile(createdTargetPath);
            _diagnostics.Warn($"Could not install desktop shortcut ({ex.GetType().Name}).");
            return false;
        }
    }

    internal static string? ReadEmbeddedResourceText(string resourceName)
    {
        using Stream? stream = typeof(DesktopShortcutInstaller).Assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static void TryMarkLinuxDesktopFileTrusted(string desktopFilePath, byte[] fileBytes)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(GioExecutable))
        {
            return;
        }

        // GNOME Desktop Icons (Ubuntu DING) require metadata::trusted=true; XFCE 4.16+ checks metadata::xfce-exe-checksum.
        RunGioMetadataSet(desktopFilePath, "metadata::trusted", "true");
        string sha256Hex = Convert.ToHexString(SHA256.HashData(fileBytes)).ToLowerInvariant();
        RunGioMetadataSet(desktopFilePath, "metadata::xfce-exe-checksum", sha256Hex);
    }

    private static void RunGioMetadataSet(string targetPath, string attribute, string value)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = GioExecutable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("set");
            startInfo.ArgumentList.Add("-t");
            startInfo.ArgumentList.Add("string");
            startInfo.ArgumentList.Add("--");
            startInfo.ArgumentList.Add(targetPath);
            startInfo.ArgumentList.Add(attribute);
            startInfo.ArgumentList.Add(value);

            using Process? process = Process.Start(startInfo);
            if (process is not null && !process.WaitForExit((int)GioTimeout.TotalMilliseconds))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Ignore kill errors.
                }
            }
        }
        catch
        {
            // Best effort only: desktop environments without GVfs ignore gio metadata.
        }
    }

    private static void TryDeletePartialFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private static void CreateDefaultWindowsShortcut(
        string shortcutPath,
        string targetPath,
        string? workingDirectory,
        string? description)
    {
        if (OperatingSystem.IsWindows())
        {
            Win32.CreateShortcut(shortcutPath, targetPath, workingDirectory, description);
        }
    }

    private static string? ResolveWindowsWorkingDirectory()
    {
        try
        {
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return string.IsNullOrWhiteSpace(dir) ? null : dir;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeLineEndings(string content) =>
        content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string? ResolveDesktopDirectory()
    {
        try
        {
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            return string.IsNullOrWhiteSpace(dir) ? null : dir;
        }
        catch
        {
            return null;
        }
    }
}
