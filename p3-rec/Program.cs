using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Spectre.Console;

const string ApiBaseUrl = "https://pages.mini.pw.edu.pl/~hermant";
const string LinuxRecordingsDir = "/home2/samba/hermant/recordings";
const string WindowsRecordingsDir = @"Z:\hermant\recordings";
string[] allowedCourses = ["P3A", "P3Z"];

string? course = ParseCourseArgument(args, allowedCourses);
if (course is null)
{
    SafeMarkupLine("[bold red]Invalid or missing course argument.[/]");
    SafeMarkupLine("Usage: [bold]p3-rec <P3A|P3Z>[/] or [bold]p3-rec --course <P3A|P3Z>[/]");
    return 1;
}

string username = Environment.UserName;
string hostname = GetShortHostName();

using var httpClient = new HttpClient
{
    Timeout = TimeSpan.FromSeconds(15)
};

CreateRecordingResponse recording;
try
{
    SafeMarkupLine("[grey]Initializing recording session...[/]");
    recording = await CreateRecordingAsync(httpClient, username, course, hostname);
}
catch (Exception ex)
{
    SafeMarkupLine($"[bold red]Failed to initialize recording:[/] {Markup.Escape(ex.Message)}");
    return 1;
}

string recordingPath;
try
{
    recordingPath = GetRecordingPath(recording.Filename);
}
catch (PlatformNotSupportedException ex)
{
    SafeMarkupLine($"[bold red]{Markup.Escape(ex.Message)}[/]");
    await TryFinalizeRecordingAsync(httpClient, recording.Filename, recording.Token);
    return 1;
}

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
            // Windows terminates the process shortly after this handler returns,
            // so wait briefly for ffmpeg to stop and finalize_recording.php to complete.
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
            AnsiConsole.Live(BuildStatusLayout(course, username, hostname, TimeSpan.Zero, stopping: false))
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

                        ctx.UpdateTarget(BuildStatusLayout(course, username, hostname, stopwatch.Elapsed, stopping));
                        Thread.Sleep(500);
                    }
                });
        }
        catch (IOException)
        {
            // Terminal closed (e.g. SIGHUP on Linux); continue to stop ffmpeg and finalize cleanly.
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
    await TryFinalizeRecordingAsync(httpClient, recording.Filename, recording.Token);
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

static string? ParseCourseArgument(string[] args, string[] allowedCourses)
{
    string? rawCourse = null;

    for (int i = 0; i < args.Length; i++)
    {
        if ((args[i] is "--course" or "-c") && i + 1 < args.Length)
        {
            rawCourse = args[i + 1];
            break;
        }

        if (!args[i].StartsWith('-'))
        {
            rawCourse = args[i];
            break;
        }
    }

    if (string.IsNullOrWhiteSpace(rawCourse))
    {
        return null;
    }

    string normalized = rawCourse.Trim().ToUpperInvariant();
    return allowedCourses.Contains(normalized) ? normalized : null;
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

static string GetRecordingPath(string filename)
{
    if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
    {
        return Path.Combine(LinuxRecordingsDir, filename);
    }

    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
        return Path.Combine(WindowsRecordingsDir, filename);
    }

    throw new PlatformNotSupportedException("Unsupported operating system. Only Linux and Windows are supported.");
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
    string course,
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
        .AddColumn("Value")
        .AddRow("[grey]Course[/]", $"[bold]{Markup.Escape(course)}[/]")
        .AddRow("[grey]User[/]", Markup.Escape(username))
        .AddRow("[grey]Host[/]", Markup.Escape(hostname))
        .AddRow("[grey]Elapsed[/]", elapsed.ToString(@"hh\:mm\:ss"));

    var footer = new Markup(stopping
        ? "[bold yellow]Finalizing recording, please wait...[/]"
        : "[grey]Press [bold]Ctrl+C[/] to stop recording.[/]");

    return new Rows(header, Align.Center(info), Align.Center(footer));
}

static async Task<CreateRecordingResponse> CreateRecordingAsync(
    HttpClient client,
    string username,
    string course,
    string hostname)
{
    using var content = new FormUrlEncodedContent(
    [
        new KeyValuePair<string, string>("username", username),
        new KeyValuePair<string, string>("course", course),
        new KeyValuePair<string, string>("hostname", hostname)
    ]);

    using HttpResponseMessage response = await client.PostAsync($"{ApiBaseUrl}/create_recording.php", content);
    string body = await response.Content.ReadAsStringAsync();

    CreateRecordingResponse? payload;
    try
    {
        payload = JsonSerializer.Deserialize(body, RecordingJsonContext.Default.CreateRecordingResponse);
    }
    catch (JsonException)
    {
        throw new InvalidOperationException($"Unexpected response from server (HTTP {(int)response.StatusCode}).");
    }

    if (!response.IsSuccessStatusCode || payload?.Status != "success")
    {
        string errorMessage = payload?.Error ?? $"HTTP {(int)response.StatusCode}";
        throw new InvalidOperationException(errorMessage);
    }

    if (string.IsNullOrWhiteSpace(payload.Filename) || string.IsNullOrWhiteSpace(payload.Token))
    {
        throw new InvalidOperationException("Server returned an incomplete recording response.");
    }

    if (Path.GetFileName(payload.Filename) != payload.Filename || payload.Filename.Contains(".."))
    {
        throw new InvalidOperationException("Server returned an invalid filename.");
    }

    return payload;
}

static async Task TryFinalizeRecordingAsync(HttpClient client, string filename, string token)
{
    try
    {
        using var content = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("filename", filename),
            new KeyValuePair<string, string>("token", token)
        ]);

        using HttpResponseMessage response = await client.PostAsync($"{ApiBaseUrl}/finalize_recording.php", content);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync();
            FinalizeRecordingResponse? payload = null;
            try
            {
                payload = JsonSerializer.Deserialize(body, RecordingJsonContext.Default.FinalizeRecordingResponse);
            }
            catch (JsonException)
            {
                // Ignore parse failure on error body.
            }

            string err = payload?.Error ?? $"HTTP {(int)response.StatusCode}";
            SafeMarkupLine($"[yellow]Warning: failed to finalize recording on server ({Markup.Escape(err)}).[/]");
        }
    }
    catch (Exception ex)
    {
        SafeMarkupLine($"[yellow]Warning: could not reach server to finalize recording ({Markup.Escape(ex.Message)}).[/]");
    }
}

sealed record CreateRecordingResponse(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("filename")] string Filename,
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("error")] string? Error);

sealed record FinalizeRecordingResponse(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("error")] string? Error);

[JsonSerializable(typeof(CreateRecordingResponse))]
[JsonSerializable(typeof(FinalizeRecordingResponse))]
internal sealed partial class RecordingJsonContext : JsonSerializerContext;

internal static partial class WindowsConsoleNative
{
    internal delegate bool ConsoleCtrlHandler(uint ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler handler, [MarshalAs(UnmanagedType.Bool)] bool add);
}
