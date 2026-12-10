namespace p3_rec;

/// <summary>Why a running <see cref="RecordingSession"/> must be replaced.</summary>
internal enum SessionInterruption
{
    FFmpegExited,
    StorageWriteFailed,
    Stalled,
    DisplayChanged
}

/// <summary>
/// One recording segment: a single ffmpeg process piping into a single output stream.
/// Owns the copy loop, progress tracking, failure detection and bounded teardown.
/// Reports unexpected ends through the interruption callback; never decides about restarts.
/// </summary>
internal sealed class RecordingSession : IProgressTracked
{
    private static readonly TimeSpan CancelGraceWindow = TimeSpan.FromMilliseconds(250);

    private readonly IFFmpegProcess _process;
    private readonly Stream _output;
    private readonly RecorderOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IRecorderDiagnostics _diagnostics;
    private readonly Action<RecordingSession, SessionInterruption, Exception?> _onInterrupted;
    private readonly CancellationTokenSource _copyCts = new();
    private readonly Lock _stopLock = new();

    private Task? _copyTask;
    private Task<bool>? _stopTask;
    private long _lastProgressTimestamp;
    private int _stopping;

    internal RecordingSession(
        long id,
        IFFmpegProcess process,
        Stream output,
        RecorderOptions options,
        TimeProvider timeProvider,
        IRecorderDiagnostics diagnostics,
        Action<RecordingSession, SessionInterruption, Exception?> onInterrupted)
    {
        Id = id;
        _process = process;
        _output = output;
        _options = options;
        _timeProvider = timeProvider;
        _diagnostics = diagnostics;
        _onInterrupted = onInterrupted;
        StartedTimestamp = timeProvider.GetTimestamp();
        _lastProgressTimestamp = StartedTimestamp;
    }

    public long Id { get; }

    public long StartedTimestamp { get; }

    public TimeSpan Uptime => _timeProvider.GetElapsedTime(StartedTimestamp);

    public TimeSpan IdleTime => _timeProvider.GetElapsedTime(Interlocked.Read(ref _lastProgressTimestamp));

    public int ExitCode => _process.ExitCode;

    /// <summary>Completes when the copy loop and its failure monitor finish (bounded-drain target at shutdown).</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    public void ResetIdleTimer() =>
        Interlocked.Exchange(ref _lastProgressTimestamp, _timeProvider.GetTimestamp());

    /// <summary>
    /// Subscribes to process exit and starts pumping. Returns false when ffmpeg already exited,
    /// in which case the caller should read <see cref="DescribeExitAsync"/> and stop the session.
    /// </summary>
    internal bool TryBegin()
    {
        // Subscribe BEFORE checking HasExited so a fast exit is never missed.
        _process.Exited += OnProcessExited;
        if (_process.HasExited)
        {
            return false;
        }

        ResetIdleTimer();
        _copyTask = CopyAndFlushAsync(_process.StandardOutput, _output, _copyCts.Token);
        Completion = MonitorCopyAsync(_copyTask, _copyCts.Token);
        return true;
    }

    public async Task<string> DescribeExitAsync()
    {
        string? lastError = await _process
            .GetLastErrorAsync(_options.StderrDrainTimeout, CancellationToken.None)
            .ConfigureAwait(false);
        return FormatUnexpectedExitMessage(_process.ExitCode, lastError);
    }

    /// <summary>
    /// Stops ffmpeg (graceful 'q', or kill when <paramref name="forceKill"/> or the copy already faulted),
    /// drains the copy loop and closes the output, every step bounded. Idempotent: concurrent callers
    /// await the same in-flight teardown task.
    /// Returns true when draining the copy loop timed out.
    /// </summary>
    public Task<bool> StopAsync(bool forceKill = false)
    {
        TaskCompletionSource<bool> tcs;
        lock (_stopLock)
        {
            if (_stopTask is not null)
            {
                return _stopTask;
            }

            Volatile.Write(ref _stopping, 1);
            tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopTask = tcs.Task;
        }

        _ = RunStopAsync(forceKill, tcs);
        return tcs.Task;
    }

    private async Task RunStopAsync(bool forceKill, TaskCompletionSource<bool> tcs)
    {
        try
        {
            bool timedOut = await StopCoreAsync(forceKill).ConfigureAwait(false);
            tcs.TrySetResult(timedOut);
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
        }
    }

    private async Task<bool> StopCoreAsync(bool forceKill)
    {
        _process.Exited -= OnProcessExited;
        Task? copyTask = _copyTask;
        bool killImmediately = forceKill || copyTask is { IsFaulted: true };

        bool wasKilled = await StopProcessAsync(killImmediately).ConfigureAwait(false);

        bool copyTimedOut = false;
        if (copyTask is not null)
        {
            try
            {
                // A killed/stalled ffmpeg has nothing worth waiting for; a normally ended one may still be draining its tail.
                TimeSpan drainTimeout = (killImmediately || wasKilled)
                    ? _options.CopyDrainTimeout
                    : _options.ExitDrainTimeout;
                await copyTask.WaitAsync(drainTimeout, _timeProvider).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                copyTimedOut = true;
                _diagnostics.Warn("Timed out draining ffmpeg output stream during teardown.");
                try
                {
                    await _copyCts.CancelAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Ignore cancellation errors.
                }

                // Give the copy loop a brief grace window to observe cancellation before touching the stream.
                try
                {
                    await copyTask.WaitAsync(CancelGraceWindow, _timeProvider).ConfigureAwait(false);
                }
                catch
                {
                    // Proceed with teardown after grace window.
                }
            }
            catch
            {
                // Copy task already faulted or canceled.
            }
        }

        try
        {
            await _process.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore process dispose errors.
        }

        bool flushOutput = copyTask is null || copyTask.IsCompletedSuccessfully;
        await StreamTeardown.DisposeAsync(_output, flushFirst: flushOutput, _options.FlushDisposeTimeout, _timeProvider, _diagnostics)
            .ConfigureAwait(false);

        // Dispose _copyCts only once MonitorCopyAsync (Completion) is done reading its token.
        AsyncCleanup.ObserveFaultAndDispose(Completion, _copyCts);

        return copyTimedOut;
    }

    internal static string FormatUnexpectedExitMessage(int exitCode, string? lastErrorLine) =>
        !string.IsNullOrWhiteSpace(lastErrorLine)
            ? $"ffmpeg exited unexpectedly:{Environment.NewLine}{lastErrorLine}"
            : $"ffmpeg exited unexpectedly (exit code {exitCode}).";

    private async Task<bool> StopProcessAsync(bool killImmediately)
    {
        try
        {
            if (_process.HasExited)
            {
                return false;
            }

            if (killImmediately)
            {
                _process.KillTree();
                await _process.WaitForExitAsync(_options.KillTimeout).ConfigureAwait(false);
                return true;
            }

            _process.SendQuit();
            if (!await _process.WaitForExitAsync(_options.GracefulStopTimeout).ConfigureAwait(false))
            {
                _process.KillTree();
                await _process.WaitForExitAsync(_options.KillTimeout).ConfigureAwait(false);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            _diagnostics.Warn($"Error stopping ffmpeg process ({ex.GetType().Name}).");
            return killImmediately;
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _stopping) == 0)
        {
            _onInterrupted(this, SessionInterruption.FFmpegExited, null);
        }
    }

    private async Task MonitorCopyAsync(Task copyTask, CancellationToken copyToken)
    {
        try
        {
            await copyTask.ConfigureAwait(false);
            if (!copyToken.IsCancellationRequested && Volatile.Read(ref _stopping) == 0)
            {
                // Clean stdout EOF while still running: wait briefly for process exit so ExitCode populates,
                // then report FFmpegExited (or Stalled/forceKill if ffmpeg closed stdout but stayed alive).
                bool exited = _process.HasExited ||
                    await _process.WaitForExitAsync(CancelGraceWindow, copyToken).ConfigureAwait(false);

                if (!copyToken.IsCancellationRequested && Volatile.Read(ref _stopping) == 0)
                {
                    _onInterrupted(
                        this,
                        exited ? SessionInterruption.FFmpegExited : SessionInterruption.Stalled,
                        null);
                }
            }
        }
        catch (OperationCanceledException) when (copyToken.IsCancellationRequested || Volatile.Read(ref _stopping) != 0)
        {
            // Expected during bounded teardown.
        }
        catch (Exception ex)
        {
            if (!copyToken.IsCancellationRequested && Volatile.Read(ref _stopping) == 0)
            {
                _onInterrupted(this, SessionInterruption.StorageWriteFailed, ex);
            }
        }
    }

    private async Task CopyAndFlushAsync(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        int bufferSize = _options.CopyBufferSize;
        TimeSpan flushInterval = _options.FlushInterval;
        byte[] buffer = new byte[bufferSize];
        int bytesSinceFlush = 0;
        long lastFlushTs = _timeProvider.GetTimestamp();

        int bytesRead;
        while ((bytesRead = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
            bytesSinceFlush += bytesRead;

            bool shouldFlush = flushInterval <= TimeSpan.Zero ||
                               bytesSinceFlush >= bufferSize ||
                               _timeProvider.GetElapsedTime(lastFlushTs) >= flushInterval;

            if (shouldFlush)
            {
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                bytesSinceFlush = 0;
                lastFlushTs = _timeProvider.GetTimestamp();
            }

            // Progress = bytes accepted by storage (after any due flush), not merely read from ffmpeg.
            ResetIdleTimer();
        }

        if (bytesSinceFlush > 0)
        {
            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
