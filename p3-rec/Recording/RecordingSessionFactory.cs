namespace p3_rec;

internal enum SessionStartStatus
{
    Started,
    Failed,
    Canceled
}

/// <summary>Outcome of <see cref="RecordingSessionFactory.StartAsync"/>.</summary>
internal sealed record SessionStartResult(SessionStartStatus Status, RecordingSession? Session, string? Error)
{
    public static SessionStartResult Canceled { get; } = new(SessionStartStatus.Canceled, null, null);

    public static SessionStartResult Started(RecordingSession session) => new(SessionStartStatus.Started, session, null);

    public static SessionStartResult Failed(string error) => new(SessionStartStatus.Failed, null, error);
}

/// <summary>
/// Opens the output (bounded, off-thread) and launches ffmpeg for a new <see cref="RecordingSession"/>,
/// translating every failure into a user-facing message that never contains the secret recording path.
/// </summary>
internal sealed class RecordingSessionFactory
{
    private readonly IRecordingStorage _storage;
    private readonly IFFmpegRunner _ffmpegRunner;
    private readonly IHostEnvironment _environment;
    private readonly RecorderOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IRecorderDiagnostics _diagnostics;

    public RecordingSessionFactory(
        IRecordingStorage storage,
        IFFmpegRunner ffmpegRunner,
        IHostEnvironment environment,
        RecorderOptions options,
        TimeProvider timeProvider,
        IRecorderDiagnostics diagnostics)
    {
        _storage = storage;
        _ffmpegRunner = ffmpegRunner;
        _environment = environment;
        _options = options;
        _timeProvider = timeProvider;
        _diagnostics = diagnostics;
    }

    public string? ValidateEnvironment() => _ffmpegRunner.ValidateEnvironment(_environment);

    public async Task<SessionStartResult> StartAsync(
        long sessionId,
        string recordingPath,
        Action<RecordingSession, SessionInterruption, Exception?> onInterrupted,
        CancellationToken cancellationToken)
    {
        (Stream? output, string? openError) = await OpenOutputAsync(recordingPath, cancellationToken).ConfigureAwait(false);
        if (output is null)
        {
            return openError is null ? SessionStartResult.Canceled : SessionStartResult.Failed(openError);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            await StreamTeardown.DisposeAsync(output, flushFirst: true, _options.FlushDisposeTimeout, _timeProvider, _diagnostics)
                .ConfigureAwait(false);
            return SessionStartResult.Canceled;
        }

        IFFmpegProcess process;
        try
        {
            process = _ffmpegRunner.Start(_environment);
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Failed to start ffmpeg.", ex);
            await StreamTeardown.DisposeAsync(output, flushFirst: true, _options.FlushDisposeTimeout, _timeProvider, _diagnostics)
                .ConfigureAwait(false);
            return SessionStartResult.Failed(DescribeStartFailure(ex));
        }

        var session = new RecordingSession(
            sessionId,
            process,
            output,
            _options,
            _timeProvider,
            _diagnostics,
            onInterrupted);

        try
        {
            if (!session.TryBegin())
            {
                string exitMessage = await session.DescribeExitAsync().ConfigureAwait(false);
                await session.StopAsync().ConfigureAwait(false);
                return SessionStartResult.Failed(exitMessage);
            }
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Failed to start ffmpeg.", ex);
            await session.StopAsync().ConfigureAwait(false);
            return SessionStartResult.Failed(DescribeStartFailure(ex));
        }

        return SessionStartResult.Started(session);
    }

    private static string DescribeStartFailure(Exception ex) =>
        ex is FFmpegStartException
            ? ex.Message
            : "Failed to start ffmpeg. Please tell your TA (details are in the log).";

    private async Task<(Stream? Output, string? Error)> OpenOutputAsync(
        string recordingPath,
        CancellationToken cancellationToken)
    {
        // Run on the thread pool and bound it: opening a file on a hung SMB/NFS share blocks synchronously.
        var timeoutCts = new CancellationTokenSource(_options.StorageOpenTimeout, _timeProvider);
        var openTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        CancellationToken openToken = openTimeoutCts.Token;

        Task<Stream> openTask = Task.Run(
            () => _storage.OpenWriteAsync(recordingPath, openToken),
            CancellationToken.None);
        AsyncCleanup.ObserveFaultAndDispose(openTask, openTimeoutCts);
        AsyncCleanup.ObserveFaultAndDispose(openTask, timeoutCts);
        try
        {
            Stream output = await openTask
                .WaitAsync(_options.StorageOpenTimeout, _timeProvider, cancellationToken)
                .ConfigureAwait(false);
            return (output, null);
        }
        catch (TimeoutException)
        {
            DisposeLateStream(openTask);
            _diagnostics.Warn("Opening recording storage timed out.");
            return (null, "Recording storage did not respond. Check that the network share is reachable.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DisposeLateStream(openTask);
            return (null, null);
        }
        catch (OperationCanceledException) when (openToken.IsCancellationRequested)
        {
            DisposeLateStream(openTask);
            _diagnostics.Warn("Opening recording storage timed out.");
            return (null, "Recording storage did not respond. Check that the network share is reachable.");
        }
        catch (RecordingStorageException ex)
        {
            _diagnostics.Error("Recording storage unavailable.", ex);
            return (null, ex.Message);
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Unexpected storage open error.", ex);
            // Sanitized: the recording path (secret filename) must never be shown.
            return (null, "Failed to open recording storage.");
        }
    }

    private static void DisposeLateStream(Task<Stream> openTask) =>
        _ = openTask.ContinueWith(
            static t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    try
                    {
                        t.Result.Dispose();
                    }
                    catch
                    {
                        // Ignore late dispose errors.
                    }
                }
                else
                {
                    _ = t.Exception;
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
}
