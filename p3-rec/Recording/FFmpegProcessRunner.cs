using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace p3_rec;

public sealed partial class FFmpegProcessRunner : IFFmpegRunner
{
    private const int MaxErrorLineLength = 512;
    private const int ReturnedErrorLineCount = 5;

    private static readonly string[] TrustedLinuxFFmpegPaths =
    [
        "/usr/bin/ffmpeg",
        "/usr/local/bin/ffmpeg",
        "/bin/ffmpeg"
    ];

    // Only admin-protected directories (never user-creatable C:\ffmpeg or C:\ProgramData\chocolatey).
    private static readonly string[] TrustedWindowsFFmpegPaths =
    [
        @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
        @"C:\Program Files (x86)\ffmpeg\bin\ffmpeg.exe"
    ];

    private static readonly string[] CommonEncodingArguments =
    [
        "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2",
        "-c:v", "libx264",
        "-pix_fmt", "yuv420p",
        "-crf", "28",
        "-tune", "zerolatency",
        "-g", "10",
        "-keyint_min", "10",
        "-preset", "fast",
        "-flush_packets", "1",
        "-f", "mpegts",
        "-loglevel", "error",
        "pipe:1"
    ];

    private readonly int _maxBufferedErrorLines;
    private readonly string? _configuredExecutablePath;

    public FFmpegProcessRunner(int maxBufferedErrorLines = 20, string? executablePath = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBufferedErrorLines);
        _maxBufferedErrorLines = maxBufferedErrorLines;
        _configuredExecutablePath = executablePath;
    }

    public string? ValidateEnvironment(IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        if (environment.Platform == OSPlatform.Linux)
        {
            try
            {
                ValidateLinuxSession(environment);
            }
            catch (InvalidOperationException ex)
            {
                return ex.Message;
            }
        }

        return null;
    }

    public IFFmpegProcess Start(IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        string[] ffmpegArgs;
        string executable;
        string? display = null;
        try
        {
            if (environment.Platform == OSPlatform.Linux)
            {
                display = ValidateLinuxSession(environment);
            }

            ffmpegArgs = BuildArguments(environment.Platform, display);
            executable = ResolveExecutablePath(environment.Platform, _configuredExecutablePath);
        }
        catch (FFmpegNotFoundException ex)
        {
            throw new FFmpegStartException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
        {
            throw new FFmpegStartException($"Failed to start ffmpeg: {ex.Message}", ex);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // Prevent ffmpeg report files and ANSI color sequences in captured stderr.
        startInfo.Environment.Remove("FFREPORT");
        startInfo.Environment["AV_LOG_FORCE_NOCOLOR"] = "1";
        if (display is not null)
        {
            startInfo.Environment["DISPLAY"] = display;
        }

        foreach (string arg in ffmpegArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }

        try
        {
            return SystemFFmpegProcess.StartNew(startInfo, _maxBufferedErrorLines);
        }
        catch (Win32Exception ex)
        {
            throw new FFmpegStartException("FFmpeg was not found or could not be started.", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new FFmpegStartException($"Failed to start ffmpeg: {ex.Message}", ex);
        }
    }

    internal static bool IsWaylandSession(IHostEnvironment environment)
    {
        if (environment.Platform != OSPlatform.Linux)
        {
            return false;
        }

        string? sessionType = environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
        if (string.Equals(sessionType, "wayland", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
    }

    internal static string ValidateDisplay(string? displayEnv)
    {
        string display = string.IsNullOrWhiteSpace(displayEnv) ? ":0.0" : displayEnv.Trim();
        if (!LocalX11DisplayRegex().IsMatch(display))
        {
            throw new InvalidOperationException(
                "Invalid Linux DISPLAY environment variable. Only local X11 displays (e.g., :0 or :0.0) are supported.");
        }

        return display;
    }

    /// <summary>
    /// Checks that a Linux session can be captured with x11grab (X11, not Wayland; a local DISPLAY)
    /// and returns the validated display. Throws <see cref="InvalidOperationException"/> with a user-facing message.
    /// </summary>
    internal static string ValidateLinuxSession(IHostEnvironment environment)
    {
        if (IsWaylandSession(environment))
        {
            throw new InvalidOperationException(
                "Wayland desktop session is not supported for screen recording. Please log out and select an X11 / Xorg session at the login screen.");
        }

        return ValidateDisplay(environment.GetEnvironmentVariable("DISPLAY"));
    }

    internal static string[] BuildArguments(IHostEnvironment environment) =>
        BuildArguments(
            environment.Platform,
            environment.Platform == OSPlatform.Linux ? ValidateLinuxSession(environment) : null);

    private static string[] BuildArguments(OSPlatform platform, string? linuxDisplay)
    {
        if (platform == OSPlatform.Linux && linuxDisplay is string display)
        {
            return
            [
                "-framerate", "1",
                "-f", "x11grab",
                "-i", display,
                .. CommonEncodingArguments
            ];
        }

        if (platform == OSPlatform.Windows)
        {
            return
            [
                "-framerate", "1",
                "-f", "gdigrab",
                "-i", "desktop",
                .. CommonEncodingArguments
            ];
        }

        throw new PlatformNotSupportedException("Unsupported operating system. Only Linux and Windows are supported.");
    }

    internal static string ResolveExecutablePath(
        OSPlatform platform,
        string? configuredPath,
        Func<string, bool>? fileExists = null,
        string? baseDirectory = null,
        string? machinePathEnv = null)
    {
        fileExists ??= File.Exists;
        baseDirectory ??= AppContext.BaseDirectory;

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return configuredPath;
        }

        if (platform == OSPlatform.Linux)
        {
            // Prefer trusted root-owned system locations before baseDirectory on Linux.
            foreach (string candidate in TrustedLinuxFFmpegPaths)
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
                "FFmpeg was not found in trusted system locations (/usr/bin/ffmpeg).");
        }

        if (platform == OSPlatform.Windows)
        {
            string bundled = baseDirectory.TrimEnd('\\', '/') + @"\ffmpeg.exe";
            if (fileExists(bundled))
            {
                return bundled;
            }

            foreach (string candidate in TrustedWindowsFFmpegPaths)
            {
                if (fileExists(candidate))
                {
                    return candidate;
                }
            }

            // Search only machine-wide PATH (never user PATH, CWD, or UNC shares).
            string? machinePath = machinePathEnv;
            if (machinePath is null && OperatingSystem.IsWindows())
            {
                machinePath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine);
            }

            if (!string.IsNullOrWhiteSpace(machinePath))
            {
                foreach (string rawEntry in machinePath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string entry = rawEntry.Trim('"').Trim();
                    if (!IsWindowsLocalDriveAbsolutePath(entry))
                    {
                        continue;
                    }

                    string candidate = entry.TrimEnd('\\') + @"\ffmpeg.exe";
                    if (fileExists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            throw new FFmpegNotFoundException(
                "FFmpeg (ffmpeg.exe) was not found in the application directory or system PATH.");
        }

        throw new PlatformNotSupportedException("Unsupported operating system. Only Linux and Windows are supported.");
    }

    private static bool IsWindowsLocalDriveAbsolutePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';

    [GeneratedRegex(@"\A:[0-9]{1,3}(\.[0-9]{1,2})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex LocalX11DisplayRegex();

    internal static string TruncateErrorLine(string line)
    {
        string trimmed = line.Trim();
        return trimmed.Length <= MaxErrorLineLength
            ? trimmed
            : trimmed[..MaxErrorLineLength] + "...";
    }

    internal static string? FormatRecentErrors(IEnumerable<string> lines)
    {
        string[] recent = lines.TakeLast(ReturnedErrorLineCount).ToArray();
        return recent.Length == 0 ? null : string.Join(Environment.NewLine, recent);
    }
}

/// <summary>ffmpeg executable could not be located; its message is already user-facing.</summary>
internal sealed class FFmpegNotFoundException(string message) : InvalidOperationException(message);

internal sealed class SystemFFmpegProcess : IFFmpegProcess
{
    private readonly Process _process;
    private readonly Queue<string> _errorLines = new();
    private readonly Lock _errorLock = new();
    private readonly int _maxBufferedErrorLines;
    private readonly TaskCompletionSource _stderrCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public Stream StandardOutput => _process.StandardOutput.BaseStream;

    public bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or Win32Exception)
            {
                return true;
            }
        }
    }

    public int ExitCode
    {
        get
        {
            try
            {
                return _process.ExitCode;
            }
            catch
            {
                return -1;
            }
        }
    }

    public event EventHandler? Exited;

    private SystemFFmpegProcess(Process process, int maxBufferedErrorLines)
    {
        _process = process;
        _maxBufferedErrorLines = maxBufferedErrorLines;
    }

    public static SystemFFmpegProcess StartNew(ProcessStartInfo startInfo, int maxBufferedErrorLines)
    {
        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        var wrapper = new SystemFFmpegProcess(process, maxBufferedErrorLines);

        // Attach Exited and ErrorDataReceived BEFORE Start() so fast exits are never missed.
        process.Exited += wrapper.OnProcessExited;
        process.ErrorDataReceived += wrapper.OnErrorDataReceived;

        bool started = false;
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start ffmpeg.");
            }

            started = true;
            process.BeginErrorReadLine();
            return wrapper;
        }
        catch
        {
            process.Exited -= wrapper.OnProcessExited;
            process.ErrorDataReceived -= wrapper.OnErrorDataReceived;

            if (started)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Ignore kill errors during startup failure cleanup.
                }
            }

            process.Dispose();
            throw;
        }
    }

    public void SendQuit()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.StandardInput.Write('q');
                _process.StandardInput.Flush();
                _process.StandardInput.Close();
            }
        }
        catch
        {
            // Process may already be exiting or stdin closed.
        }
    }

    public async Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (HasExited)
        {
            return true;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await _process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return HasExited;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            return true;
        }
    }

    public void KillTree()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore if already exited or disposed.
        }
    }

    public async Task<string?> GetLastErrorAsync(TimeSpan waitTimeout, CancellationToken cancellationToken = default)
    {
        try
        {
            await _stderrCompleted.Task.WaitAsync(waitTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Return whatever stderr lines were captured so far.
        }

        lock (_errorLock)
        {
            return FFmpegProcessRunner.FormatRecentErrors(_errorLines);
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _process.Exited -= OnProcessExited;
        _process.ErrorDataReceived -= OnErrorDataReceived;
        _stderrCompleted.TrySetResult();
        _process.Dispose();
        return ValueTask.CompletedTask;
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        Exited?.Invoke(this, e);
    }

    private void OnErrorDataReceived(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is null)
        {
            _stderrCompleted.TrySetResult();
            return;
        }

        if (string.IsNullOrWhiteSpace(e.Data))
        {
            return;
        }

        string line = FFmpegProcessRunner.TruncateErrorLine(e.Data);
        lock (_errorLock)
        {
            if (_errorLines.Count >= _maxBufferedErrorLines)
            {
                _errorLines.Dequeue();
            }
            _errorLines.Enqueue(line);
        }
    }
}
