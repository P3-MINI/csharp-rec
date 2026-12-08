using System.Runtime.InteropServices;

namespace p3_rec;

public enum RecorderState
{
    Initializing,
    Recording,
    Restarting,
    Stopping,
    Stopped,
    Error
}

public sealed record RecorderStateSnapshot(
    long Sequence,
    RecorderState State,
    string Hostname,
    int ConsecutiveRestartAttempt,
    int MaxRestartAttempts,
    int TotalRestartCount,
    string? ErrorMessage,
    bool IsPlannedRestart = false);

/// <summary>
/// Read side of a recorder, consumed by the UI. All state lives in <see cref="RecorderStateSnapshot"/>;
/// only values that change continuously or never are exposed separately.
/// </summary>
public interface IRecorderStatus
{
    string Username { get; }
    TimeSpan Elapsed { get; }

    event Action<RecorderStateSnapshot>? StateChanged;

    RecorderStateSnapshot GetSnapshot();
}

/// <summary>Command side of a recorder, consumed by the application shell.</summary>
public interface IRecorderControl : IAsyncDisposable
{
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync();

    /// <summary>
    /// Signals that the monitor layout changed. Implementations that capture the screen restart capture
    /// with the new geometry; others must accept and ignore the call.
    /// </summary>
    void NotifyDisplayConfigurationChanged();
}

public interface IRecorderService : IRecorderStatus, IRecorderControl;

public interface IHostEnvironment
{
    string Username { get; }
    string Hostname { get; }
    OSPlatform Platform { get; }
    string? GetEnvironmentVariable(string name);
}

public interface ISmsApiClient
{
    Task<SmsCreateRecordingResponse> CreateRecordingAsync(
        string username,
        CancellationToken cancellationToken = default);
}

public interface IRecordingStorage
{
    Task<Stream> OpenWriteAsync(string path, CancellationToken cancellationToken = default);
}

public interface IFFmpegProcess : IAsyncDisposable
{
    Stream StandardOutput { get; }
    bool HasExited { get; }
    int ExitCode { get; }

    event EventHandler? Exited;

    void SendQuit();
    Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
    void KillTree();
    Task<string?> GetLastErrorAsync(TimeSpan waitTimeout, CancellationToken cancellationToken = default);
}

public interface IFFmpegRunner
{
    string? ValidateEnvironment(IHostEnvironment environment) => null;
    IFFmpegProcess Start(IHostEnvironment environment);
}

public interface IRecorderDiagnostics
{
    string? LogFilePath => null;
    void Info(string message);
    void Warn(string message);
    void Error(string message, Exception? exception = null);
}
