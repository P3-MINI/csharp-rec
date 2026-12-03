using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace p3_rec;

public enum RecorderState
{
    Initializing,
    Recording,
    Stopping,
    Stopped,
    Error
}

public sealed class RecorderService : IAsyncDisposable
{
    private const string ApiBaseUrl = "https://sms.mini.pw.edu.pl";
    private const string AllowedLinuxPrefix = "/home2/samba/";
    private const string AllowedWindowsPrefix = @"\\nonus\teachers\";

    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly ConcurrentQueue<string> _ffmpegErrors = new();
    private readonly Stopwatch _stopwatch = new();

    private Process? _ffmpeg;
    private FileStream? _outputStream;
    private Task? _copyTask;
    private int _stopRequested;
    private int _disposed;

    public string Username { get; } = Environment.UserName;
    public string Hostname { get; private set; } = GetShortHostName();
    public RecorderState State { get; private set; } = RecorderState.Initializing;
    public string? ErrorMessage { get; private set; }
    public TimeSpan Elapsed => _stopwatch.Elapsed;

    public event Action? StateChanged;

    public async Task StartAsync()
    {
        SetState(RecorderState.Initializing);

        SmsCreateRecordingResponse recording;
        try
        {
            recording = await CreateRecordingAsync(_httpClient, Username);
        }
        catch (Exception ex)
        {
            SetError($"Failed to initialize recording: {ex.Message}");
            return;
        }

        if (!string.IsNullOrWhiteSpace(recording.Hostname))
        {
            Hostname = recording.Hostname;
        }

        string recordingPath;
        try
        {
            recordingPath = GetValidatedRecordingPath(recording.Path);
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
            return;
        }

        if (!File.Exists(recordingPath))
        {
            SetError("Recording storage is not accessible. Check that the network share is mounted.");
            return;
        }

        try
        {
            _outputStream = new FileStream(
                recordingPath,
                FileMode.Open,
                FileAccess.Write,
                FileShare.ReadWrite,
                bufferSize: 4096,
                useAsync: true);

            _ffmpeg = StartFFmpeg(_ffmpegErrors);
            _ffmpeg.EnableRaisingEvents = true;
            _ffmpeg.Exited += OnFFmpegExited;

            _copyTask = CopyAndFlushAsync(_ffmpeg.StandardOutput.BaseStream, _outputStream);
            _stopwatch.Start();
            SetState(RecorderState.Recording);
        }
        catch (Exception ex)
        {
            await CleanupAsync();
            SetError($"Failed to start ffmpeg: {ex.Message}");
        }
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopRequested, 1) != 0)
        {
            return;
        }

        if (State == RecorderState.Recording)
        {
            SetState(RecorderState.Stopping);
        }

        _stopwatch.Stop();
        await CleanupAsync();

        if (State != RecorderState.Error)
        {
            SetState(RecorderState.Stopped);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync();
        _httpClient.Dispose();
    }

    private void OnFFmpegExited(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _stopRequested) != 0)
        {
            return;
        }

        _stopwatch.Stop();
        int code = 0;
        try
        {
            code = _ffmpeg?.ExitCode ?? 0;
        }
        catch
        {
            // Ignore if process already disposed.
        }

        if (code != 0)
        {
            var err = _ffmpegErrors.TryDequeue(out string? first) ? first : $"Exit code {code}";
            SetError($"ffmpeg exited unexpectedly: {err}");
        }
        else
        {
            SetState(RecorderState.Stopped);
        }
    }

    private async Task CleanupAsync()
    {
        var proc = _ffmpeg;
        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    try
                    {
                        proc.StandardInput.Write('q');
                        proc.StandardInput.Flush();
                    }
                    catch
                    {
                        // Ignore stdin write error.
                    }

                    if (!proc.WaitForExit(3000))
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(2000);
                    }
                }
            }
            catch
            {
                // Ignore if already exited or disposed.
            }
        }

        if (_copyTask is not null)
        {
            try
            {
                await _copyTask;
            }
            catch
            {
                // Ignore stream copy errors during teardown.
            }
            _copyTask = null;
        }

        if (_outputStream is not null)
        {
            try
            {
                await _outputStream.FlushAsync();
                await _outputStream.DisposeAsync();
            }
            catch
            {
                // Ignore flush/close errors during teardown.
            }
            _outputStream = null;
        }

        if (_ffmpeg is not null)
        {
            _ffmpeg.Exited -= OnFFmpegExited;
            _ffmpeg.Dispose();
            _ffmpeg = null;
        }
    }

    private void SetState(RecorderState state)
    {
        State = state;
        StateChanged?.Invoke();
    }

    private void SetError(string message)
    {
        ErrorMessage = message;
        State = RecorderState.Error;
        StateChanged?.Invoke();
    }

    private static async Task CopyAndFlushAsync(Stream source, FileStream destination)
    {
        byte[] buffer = new byte[16 * 1024];
        int bytesRead;
        while ((bytesRead = await source.ReadAsync(buffer)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, bytesRead));
            await destination.FlushAsync();
        }
    }

    private static string GetShortHostName()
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

    private static string GetValidatedRecordingPath(SmsRecordingPaths? paths)
    {
        if (paths is null)
        {
            throw new InvalidOperationException("Server response did not include recording paths.");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            string? linuxPath = paths.Linux;
            if (string.IsNullOrWhiteSpace(linuxPath) ||
                !linuxPath.StartsWith(AllowedLinuxPrefix, StringComparison.Ordinal) ||
                linuxPath.Contains("..", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Server returned an invalid Linux recording path.");
            }
            return linuxPath;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            string? winPath = paths.Windows;
            if (string.IsNullOrWhiteSpace(winPath) ||
                !winPath.StartsWith(AllowedWindowsPrefix, StringComparison.OrdinalIgnoreCase) ||
                winPath.Contains("..", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Server returned an invalid Windows recording path.");
            }
            return winPath;
        }

        throw new PlatformNotSupportedException("Unsupported operating system. Only Linux and Windows are supported.");
    }

    private static Process StartFFmpeg(ConcurrentQueue<string> errorLines)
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
            UseShellExecute = false,
            CreateNoWindow = true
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

    private static async Task<SmsCreateRecordingResponse> CreateRecordingAsync(HttpClient client, string username)
    {
        string url = $"{ApiBaseUrl}/create?username={Uri.EscapeDataString(username)}";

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
