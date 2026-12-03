using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Spectre.Console;

const string ApiBaseUrl = "https://sms.mini.pw.edu.pl";
const string AllowedLinuxPrefix = "/home2/samba/";
const string AllowedWindowsPrefix = @"\\nonus\teachers\";

string? course = ParseOptionalCourseArgument(args);
string username = Environment.UserName;
string localHostname = GetShortHostName();

using var httpClient = new HttpClient
{
    Timeout = TimeSpan.FromSeconds(15)
};

SmsCreateRecordingResponse recording;
try
{
    SafeMarkupLine("[grey]Initializing recording session...[/]");
    recording = await CreateRecordingAsync(httpClient, username, course);
}
catch (Exception ex)
{
    SafeMarkupLine($"[bold red]Failed to initialize recording:[/] {Markup.Escape(ex.Message)}");
    return 1;
}

string recordingPath;
try
{
    recordingPath = GetValidatedRecordingPath(recording.Path);
}
catch (Exception ex)
{
    SafeMarkupLine($"[bold red]{Markup.Escape(ex.Message)}[/]");
    return 1;
}

string displayHost = !string.IsNullOrWhiteSpace(recording.Hostname)
    ? recording.Hostname
    : localHostname;

int exitCode = 0;
using var shutdownComplete = new ManualResetEventSlim(false);
Process? ffmpeg = null;
int stopRequested = 0;

void RequestStop()
{
    if (Interlocked.Exchange(ref stopRequested, 1) != 0)
    {
        return;
    }

    var proc = ffmpeg;
    if (proc is null)
    {
        return;
    }

    try
    {
        if (!proc.HasExited)
        {
            proc.StandardInput.Write('q');
            proc.StandardInput.Flush();
        }
    }
    catch
    {
        // Process may already be exiting; fallback kill happens in EnsureFFmpegStopped.
    }
}

void EnsureFFmpegStopped()
{
    var proc = ffmpeg;
    if (proc is null)
    {
        return;
    }

    try
    {
        if (!proc.HasExited)
        {
            RequestStop();
            if (!proc.WaitForExit(3000))
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(2000);
            }
        }
    }
    catch
    {
        // Ignore if process already exited or was disposed.
    }
}

// Keep delegate rooted for the lifetime of the registration on Windows.
WindowsConsoleNative.ConsoleCtrlHandler? winCtrlHandler = null;
if (OperatingSystem.IsWindows())
{
    winCtrlHandler = ctrlType =>
    {
        // CTRL_CLOSE_EVENT (2), CTRL_LOGOFF_EVENT (5), CTRL_SHUTDOWN_EVENT (6)
        if (ctrlType is 2 or 5 or 6)
        {
            RequestStop();
            shutdownComplete.Wait(TimeSpan.FromSeconds(4.5));
            return true;
        }
        return false;
    };
    WindowsConsoleNative.SetConsoleCtrlHandler(winCtrlHandler, true);
}

FileStream? outputStream = null;
Task? copyTask = null;

try
{
    if (!File.Exists(recordingPath))
    {
        SafeMarkupLine("[bold red]Recording storage is not accessible.[/]");
        SafeMarkupLine("[yellow]Check that the Samba share is mounted and accessible.[/]");
        return 1;
    }

    // Open the pre-created file inside p3-rec and pipe ffmpeg stdout to it,
    // so the random filename is never exposed on screen or in process arguments.
    outputStream = new FileStream(
        recordingPath,
        FileMode.Open,
        FileAccess.Write,
        FileShare.ReadWrite,
        bufferSize: 4096,
        useAsync: true);

    var ffmpegErrors = new ConcurrentQueue<string>();
    ffmpeg = StartFFmpeg(ffmpegErrors);
    copyTask = CopyAndFlushAsync(ffmpeg.StandardOutput.BaseStream, outputStream);

    ConsoleCancelEventHandler cancelHandler = (_, e) =>
    {
        e.Cancel = true;
        RequestStop();
    };
    Console.CancelKeyPress += cancelHandler;

    using PosixSignalRegistration? sigTermReg = OperatingSystem.IsWindows()
        ? null
        : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            RequestStop();
        });

    using PosixSignalRegistration? sigHupReg = OperatingSystem.IsWindows()
        ? null
        : PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx =>
        {
            ctx.Cancel = true;
            RequestStop();
        });

    var stopwatch = Stopwatch.StartNew();

    try
    {
        try
        {
            AnsiConsole.Live(BuildStatusLayout(course, username, displayHost, TimeSpan.Zero, stopping: false))
                .Start(ctx =>
                {
                    DateTime? stopStartedAt = null;

                    while (!ffmpeg.HasExited)
                    {
                        bool stopping = Volatile.Read(ref stopRequested) != 0;
                        if (stopping)
                        {
                            stopStartedAt ??= DateTime.UtcNow;
                            if ((DateTime.UtcNow - stopStartedAt.Value) > TimeSpan.FromSeconds(3))
                            {
                                try
                                {
                                    ffmpeg.Kill(entireProcessTree: true);
                                }
                                catch
                                {
                                    // Ignore if process already exited.
                                }
                                break;
                            }
                        }

                        ctx.UpdateTarget(BuildStatusLayout(course, username, displayHost, stopwatch.Elapsed, stopping));
                        Thread.Sleep(500);
                    }
                });
        }
        catch (IOException)
        {
            // Terminal closed (e.g. SIGHUP on Linux); continue to stop ffmpeg and flush cleanly.
        }

        EnsureFFmpegStopped();
        if (copyTask is not null)
        {
            await copyTask;
        }
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }

    bool stoppedByUser = Volatile.Read(ref stopRequested) != 0;
    if (!stoppedByUser && ffmpeg.ExitCode != 0)
    {
        SafeMarkupLine($"[bold red]ffmpeg exited unexpectedly (code {ffmpeg.ExitCode}).[/]");
        while (ffmpegErrors.TryDequeue(out string? errLine))
        {
            SafeMarkupLine($"[red]{Markup.Escape(errLine)}[/]");
        }
        exitCode = 1;
    }
    else
    {
        SafeMarkupLine("[bold green]Recording finished![/]");
    }
}
catch (Exception ex)
{
    SafeMarkupLine($"[bold red]Recording error:[/] {Markup.Escape(ex.Message)}");
    exitCode = 1;
}
finally
{
    EnsureFFmpegStopped();
    if (copyTask is not null)
    {
        try
        {
            await copyTask;
        }
        catch
        {
            // Ignore stream copy errors during teardown.
        }
    }

    if (outputStream is not null)
    {
        try
        {
            await outputStream.FlushAsync();
            await outputStream.DisposeAsync();
        }
        catch
        {
            // Ignore flush/close errors during teardown.
        }
    }

    ffmpeg?.Dispose();
    shutdownComplete.Set();

    if (OperatingSystem.IsWindows() && winCtrlHandler is not null)
    {
        WindowsConsoleNative.SetConsoleCtrlHandler(winCtrlHandler, false);
    }
}

return exitCode;

static async Task CopyAndFlushAsync(Stream source, FileStream destination)
{
    byte[] buffer = new byte[16 * 1024];
    int bytesRead;
    while ((bytesRead = await source.ReadAsync(buffer)) > 0)
    {
        await destination.WriteAsync(buffer.AsMemory(0, bytesRead));
        await destination.FlushAsync();
    }
}

static void SafeMarkupLine(string markup)
{
    try
    {
        AnsiConsole.MarkupLine(markup);
    }
    catch (IOException)
    {
        // Ignore if stdout is already closed (e.g. terminal closed with X).
    }
}

static string? ParseOptionalCourseArgument(string[] args)
{
    for (int i = 0; i < args.Length; i++)
    {
        if ((args[i] is "--course" or "-c") && i + 1 < args.Length)
        {
            return args[i + 1].Trim().ToUpperInvariant();
        }

        if (!args[i].StartsWith('-'))
        {
            return args[i].Trim().ToUpperInvariant();
        }
    }

    return null;
}

static string GetShortHostName()
{
    string raw;
    try
    {
        raw = Dns.GetHostName();
    }
    catch
    {
        raw = Environment.MachineName;
    }

    if (string.IsNullOrWhiteSpace(raw))
    {
        raw = Environment.MachineName;
    }

    int dotIndex = raw.IndexOf('.');
    string shortName = dotIndex >= 0 ? raw[..dotIndex] : raw;
    return shortName.Trim().ToLowerInvariant();
}

static string GetValidatedRecordingPath(SmsRecordingPaths? paths)
{
    if (paths is null)
    {
        throw new InvalidOperationException("Server response did not include recording paths.");
    }

    string? selectedPath;
    if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
    {
        selectedPath = paths.Linux;
        if (string.IsNullOrWhiteSpace(selectedPath) ||
            !selectedPath.StartsWith(AllowedLinuxPrefix, StringComparison.Ordinal) ||
            selectedPath.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Server returned an invalid Linux recording path.");
        }
    }
    else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        selectedPath = paths.Windows;
        if (string.IsNullOrWhiteSpace(selectedPath) ||
            !selectedPath.StartsWith(AllowedWindowsPrefix, StringComparison.OrdinalIgnoreCase) ||
            selectedPath.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Server returned an invalid Windows recording path.");
        }
    }
    else
    {
        throw new PlatformNotSupportedException("Unsupported operating system. Only Linux and Windows are supported.");
    }

    return selectedPath;
}

static Process StartFFmpeg(ConcurrentQueue<string> errorLines)
{
    string[] ffmpegArgs;

    if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
    {
        string display = Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 } envDisplay
            ? envDisplay
            : ":0.0";

        ffmpegArgs =
        [
            "-framerate", "1",
            "-f", "x11grab",
            "-i", display,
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
    }
    else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        ffmpegArgs =
        [
            "-framerate", "1",
            "-f", "gdigrab",
            "-i", "desktop",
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
    }
    else
    {
        throw new PlatformNotSupportedException("Unsupported operating system. Only Linux and Windows are supported.");
    }

    var startInfo = new ProcessStartInfo
    {
        FileName = "ffmpeg",
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
    };

    foreach (string arg in ffmpegArgs)
    {
        startInfo.ArgumentList.Add(arg);
    }

    var process = new Process { StartInfo = startInfo };
    process.ErrorDataReceived += (_, e) =>
    {
        if (!string.IsNullOrWhiteSpace(e.Data))
        {
            errorLines.Enqueue(e.Data);
        }
    };

    if (!process.Start())
    {
        throw new InvalidOperationException("Failed to start ffmpeg.");
    }

    process.BeginErrorReadLine();
    return process;
}

static Spectre.Console.Rendering.IRenderable BuildStatusLayout(
    string? course,
    string username,
    string hostname,
    TimeSpan elapsed,
    bool stopping)
{
    var header = new FigletText(stopping ? "Stopping..." : "Recording in progress")
        .Centered()
        .Color(stopping ? Color.Yellow : Color.Green);

    var info = new Table()
        .Border(TableBorder.Rounded)
        .HideHeaders()
        .AddColumn("Key")
        .AddColumn("Value");

    if (!string.IsNullOrWhiteSpace(course))
    {
        info.AddRow("[grey]Course[/]", $"[bold]{Markup.Escape(course)}[/]");
    }

    info
        .AddRow("[grey]User[/]", Markup.Escape(username))
        .AddRow("[grey]Host[/]", Markup.Escape(hostname))
        .AddRow("[grey]Elapsed[/]", elapsed.ToString(@"hh\:mm\:ss"));

    var footer = new Markup(stopping
        ? "[bold yellow]Finalizing recording, please wait...[/]"
        : "[grey]Press [bold]Ctrl+C[/] to stop recording.[/]");

    return new Rows(header, Align.Center(info), Align.Center(footer));
}

static async Task<SmsCreateRecordingResponse> CreateRecordingAsync(
    HttpClient client,
    string username,
    string? course)
{
    string url = $"{ApiBaseUrl}/create?username={Uri.EscapeDataString(username)}";
    if (!string.IsNullOrWhiteSpace(course))
    {
        url += $"&course={Uri.EscapeDataString(course)}";
    }

    using HttpResponseMessage response = await client.GetAsync(url);
    string body = await response.Content.ReadAsStringAsync();

    SmsCreateRecordingResponse? payload;
    try
    {
        payload = JsonSerializer.Deserialize(body, RecordingJsonContext.Default.SmsCreateRecordingResponse);
    }
    catch (JsonException)
    {
        throw new InvalidOperationException($"Unexpected response from server (HTTP {(int)response.StatusCode}).");
    }

    if (!response.IsSuccessStatusCode)
    {
        string errorMessage = payload?.Error ?? $"HTTP {(int)response.StatusCode}";
        throw new InvalidOperationException(errorMessage);
    }

    if (payload is null || string.IsNullOrWhiteSpace(payload.Filename) || payload.Path is null)
    {
        throw new InvalidOperationException("Server returned an incomplete recording response.");
    }

    return payload;
}

sealed record SmsRecordingPaths(
    [property: JsonPropertyName("windows")] string? Windows,
    [property: JsonPropertyName("linux")] string? Linux);

sealed record SmsCreateRecordingResponse(
    [property: JsonPropertyName("ip")] string? Ip,
    [property: JsonPropertyName("hostname")] string? Hostname,
    [property: JsonPropertyName("filename")] string? Filename,
    [property: JsonPropertyName("path")] SmsRecordingPaths? Path,
    [property: JsonPropertyName("error")] string? Error);

[JsonSerializable(typeof(SmsCreateRecordingResponse))]
internal sealed partial class RecordingJsonContext : JsonSerializerContext;

internal static partial class WindowsConsoleNative
{
    internal delegate bool ConsoleCtrlHandler(uint ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler handler, [MarshalAs(UnmanagedType.Bool)] bool add);
}
