using System.Runtime.InteropServices;
using System.Text;

namespace p3_rec;

/// <summary>
/// Installs the platform-appropriate FairPlay desktop shortcut (<c>fairplay.desktop</c> on Linux,
/// <c>fairplay.bat</c> on Windows) from embedded assembly resources on first run without overwriting
/// existing files or failing app startup.
/// </summary>
public sealed class DesktopShortcutInstaller
{
    internal const string WindowsResourceName = "p3_rec.Shortcuts.fairplay.bat";
    internal const string LinuxResourceName = "p3_rec.Shortcuts.fairplay.desktop";

    private readonly OSPlatform _platform;
    private readonly string? _desktopDirectory;
    private readonly IRecorderDiagnostics _diagnostics;

    public DesktopShortcutInstaller(
        OSPlatform platform,
        string? desktopDirectory,
        IRecorderDiagnostics? diagnostics = null)
    {
        // No fallback to the real Desktop here: only CreateDefault resolves it, so tests can never write there.
        _platform = platform;
        _desktopDirectory = desktopDirectory;
        _diagnostics = diagnostics ?? NullRecorderDiagnostics.Instance;
    }

    public static DesktopShortcutInstaller CreateDefault(IHostEnvironment environment, IRecorderDiagnostics? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return new DesktopShortcutInstaller(environment.Platform, ResolveDesktopDirectory(), diagnostics);
    }

    public bool EnsureInstalled()
    {
        (string? resourceName, string? fileName, bool useCrlf, bool makeExecutable) = GetShortcutSpec(_platform);
        if (resourceName is null || fileName is null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(_desktopDirectory) || !Directory.Exists(_desktopDirectory))
        {
            return false;
        }

        try
        {
            if (new DirectoryInfo(_desktopDirectory).LinkTarget is not null)
            {
                _diagnostics.Warn("Desktop directory is a symlink; skipping shortcut installation.");
                return false;
            }

            string targetPath = Path.Combine(_desktopDirectory, fileName);

            // Fast-path check before reading resource (FileMode.CreateNew below enforces atomicity).
            if (File.Exists(targetPath) || Directory.Exists(targetPath) || new FileInfo(targetPath).LinkTarget is not null)
            {
                return false;
            }

            string? content = ReadEmbeddedResourceText(resourceName);
            if (string.IsNullOrWhiteSpace(content))
            {
                _diagnostics.Warn("Embedded desktop shortcut resource was not found.");
                return false;
            }

            string normalized = NormalizeLineEndings(content, useCrlf);
            byte[] bytes = Encoding.UTF8.GetBytes(normalized);

            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };

            if (makeExecutable && !OperatingSystem.IsWindows())
            {
                options.UnixCreateMode =
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            }

            using (var stream = new FileStream(targetPath, options))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }

            _diagnostics.Info($"Installed desktop shortcut ({fileName}).");
            return true;
        }
        catch (IOException)
        {
            // File already created concurrently or desktop unavailable; do not block app startup.
            return false;
        }
        catch (Exception ex)
        {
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

    private static (string? ResourceName, string? FileName, bool UseCrlf, bool MakeExecutable) GetShortcutSpec(OSPlatform platform)
    {
        if (platform == OSPlatform.Windows)
        {
            return (WindowsResourceName, "fairplay.bat", UseCrlf: true, MakeExecutable: false);
        }

        if (platform == OSPlatform.Linux)
        {
            return (LinuxResourceName, "fairplay.desktop", UseCrlf: false, MakeExecutable: true);
        }

        return (null, null, false, false);
    }

    private static string NormalizeLineEndings(string content, bool useCrlf)
    {
        string lf = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return useCrlf ? lf.Replace("\n", "\r\n", StringComparison.Ordinal) : lf;
    }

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
