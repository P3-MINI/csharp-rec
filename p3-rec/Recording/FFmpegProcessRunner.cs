using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace p3_rec;

public sealed partial class FFmpegProcessRunner : IFFmpegRunner
{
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
            executable = FFmpegExecutableResolver.Resolve(environment.Platform, _configuredExecutablePath);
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

        if (OperatingSystem.IsWindows())
        {
            // Prevent ffmpeg.exe from loading optional DLLs (vulkan/GPU/codecs) from user PATH or an untrusted CWD.
            string systemDir = Environment.SystemDirectory;
            string? exeDir = Path.GetDirectoryName(executable);
            startInfo.WorkingDirectory = !string.IsNullOrWhiteSpace(exeDir) ? exeDir : systemDir;
            startInfo.Environment["PATH"] = !string.IsNullOrWhiteSpace(exeDir)
                ? $"{exeDir};{systemDir}"
                : systemDir;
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
        if (environment.IsWaylandSession())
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

    [GeneratedRegex(@"\A:[0-9]{1,3}(\.[0-9]{1,2})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex LocalX11DisplayRegex();
}
