namespace p3_rec;

/// <summary>
/// Recorder state machine. Acquires recording paths from the SMS API, runs one <see cref="RecordingSession"/>
/// at a time, and replaces it when it is interrupted, as decided by <see cref="RestartPolicy"/>.
/// Byte pumping and teardown live in <see cref="RecordingSession"/>; stall detection in <see cref="StallWatchdog{TTarget}"/>.
/// </summary>
public sealed class RecorderService : IRecorderService
{
    private readonly ISmsApiClient _apiClient;
    private readonly IHostEnvironment _environment;
    private readonly RecorderOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IRecorderDiagnostics _diagnostics;
    private readonly bool _ownsApiClient;
    private readonly RecordingSessionFactory _sessionFactory;
    private readonly RestartPolicy _restartPolicy;
    private readonly StallWatchdog<RecordingSession> _stallWatchdog;
    private readonly Debouncer _displayChangeDebouncer;

    // Locks, in the order they may nest:
    //   _lifecycleLock (async) serializes session start/stop/restart; never held while raising StateChanged.
    //   _controlLock guards the one-shot _startTask/_stopTask.
    //   _stateLock guards state/snapshot fields and _restartPolicy; held only for short, synchronous updates.
    // Background work has its own locks inside BackgroundWorkTracker.
    private readonly Lock _stateLock = new();
    private readonly Lock _controlLock = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly CancellationTokenSource _stopCts = new();
    private readonly BackgroundWorkTracker _recoveryWork;
    private readonly BackgroundWorkTracker _sessionCompletions;

    private long _stateSequence;
    private RecorderState _state = RecorderState.Initializing;
    private string _hostname;
    private string? _errorMessage;
    private long? _startedTimestamp;
    private TimeSpan? _stoppedElapsed;

    private RecordingSession? _session;
    private long _sessionCounter;
    private Task? _startTask;
    private Task? _stopTask;
    private bool _allBackgroundTasksDrained;
    private int _stopRequested;
    private int _disposed;

    public RecorderService(
        ISmsApiClient apiClient,
        IRecordingStorage storage,
        IFFmpegRunner ffmpegRunner,
        IHostEnvironment environment,
        RecorderOptions? options = null,
        TimeProvider? timeProvider = null,
        IRecorderDiagnostics? diagnostics = null,
        bool ownsApiClient = false)
    {
        ArgumentNullException.ThrowIfNull(apiClient);
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(ffmpegRunner);
        ArgumentNullException.ThrowIfNull(environment);

        _options = options ?? RecorderOptions.Default;
        _options.Validate();

        _apiClient = apiClient;
        _environment = environment;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _diagnostics = diagnostics ?? NullRecorderDiagnostics.Instance;
        _ownsApiClient = ownsApiClient;

        _sessionFactory = new RecordingSessionFactory(
            storage,
            ffmpegRunner,
            environment,
            _options,
            _timeProvider,
            _diagnostics);
        _restartPolicy = new RestartPolicy(_options);
        _stallWatchdog = new StallWatchdog<RecordingSession>(
            _options.StallTimeout,
            _timeProvider,
            _diagnostics,
            GetSessionIfRecording,
            OnSessionStalled);
        _displayChangeDebouncer = new Debouncer(_options.DisplayChangeDebounce, _timeProvider);
        _recoveryWork = new BackgroundWorkTracker("recording recovery handler", _diagnostics, () => IsStopRequested);
        _sessionCompletions = new BackgroundWorkTracker("copy monitor tasks", _diagnostics, () => IsStopRequested);

        Username = _environment.Username;
        _hostname = _environment.Hostname;
    }

    public string Username { get; }

    // Convenience views over the snapshot (not part of IRecorderStatus; used by diagnostics and tests).
    public string Hostname => GetSnapshot().Hostname;
    public RecorderState State => GetSnapshot().State;
    public string? ErrorMessage => GetSnapshot().ErrorMessage;
    public int RestartCount => GetSnapshot().TotalRestartCount;

    public TimeSpan Elapsed
    {
        get
        {
            lock (_stateLock)
            {
                if (_stoppedElapsed is TimeSpan stopped)
                {
                    return stopped;
                }

                return _startedTimestamp is long started
                    ? _timeProvider.GetElapsedTime(started)
                    : TimeSpan.Zero;
            }
        }
    }

    public event Action<RecorderStateSnapshot>? StateChanged;

    public RecorderStateSnapshot GetSnapshot()
    {
        lock (_stateLock)
        {
            return CreateSnapshotLocked();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_controlLock)
        {
            if (_startTask is not null)
            {
                throw new InvalidOperationException("RecorderService.StartAsync can only be called once.");
            }

            if (IsStopRequested || Volatile.Read(ref _disposed) != 0)
            {
                _startTask = Task.CompletedTask;
                return _startTask;
            }

            _startTask = StartCoreAsync(cancellationToken);
            return _startTask;
        }
    }

    public Task StopAsync()
    {
        lock (_controlLock)
        {
            _stopTask ??= StopCoreAsync();
            return _stopTask;
        }
    }

    public void NotifyDisplayConfigurationChanged()
    {
        if (!_options.RestartOnDisplayChange || IsStopRequested)
        {
            return;
        }

        CancellationToken stopToken;
        try
        {
            stopToken = _stopCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _recoveryWork.TryRun(async () =>
        {
            // Bursts of RandR/monitor events collapse into a single capture restart.
            if (await _displayChangeDebouncer.WaitAsync(stopToken).ConfigureAwait(false) &&
                Volatile.Read(ref _session) is RecordingSession session)
            {
                await HandleSessionInterruptionAsync(session, SessionInterruption.DisplayChanged, null)
                    .ConfigureAwait(false);
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);

        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _displayChangeDebouncer.Dispose();
        _stopCts.Dispose();
        if (_allBackgroundTasksDrained)
        {
            _lifecycleLock.Dispose();
        }

        if (_ownsApiClient && _apiClient is IDisposable disposableApi)
        {
            disposableApi.Dispose();
        }
    }

    private bool IsStopRequested => Volatile.Read(ref _stopRequested) != 0;

    // ---------------------------------------------------------------- start / stop

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource linkedCts = CreateLinkedStopTokenSource(cancellationToken);
        if (linkedCts.IsCancellationRequested || IsStopRequested)
        {
            return;
        }

        if (TransitionStateIfActive(RecorderState.Initializing) is not RecorderStateSnapshot initSnap)
        {
            return;
        }

        NotifyStateChanged(initSnap);

        // Pre-flight environment validation (e.g., Wayland/DISPLAY) before creating an unused server file.
        string? envError = _sessionFactory.ValidateEnvironment();
        if (!string.IsNullOrWhiteSpace(envError))
        {
            _diagnostics.Warn("Environment pre-flight validation failed.");
            NotifyIfNotNull(TransitionToErrorIfActive(envError));
            return;
        }

        (string? recordingPath, string? initError, bool canceled) = await AcquireRecordingPathAsync(
            isRestart: false,
            linkedCts.Token).ConfigureAwait(false);

        if (canceled || IsStopRequested)
        {
            return;
        }

        if (initError is not null || recordingPath is null)
        {
            NotifyIfNotNull(TransitionToErrorIfActive(initError ?? "Failed to initialize recording."));
            return;
        }

        RecorderStateSnapshot? snapshotToNotify;
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (IsStopRequested || linkedCts.IsCancellationRequested)
            {
                return;
            }

            (string? startError, RecorderStateSnapshot? startedSnap) = await StartSessionLockedAsync(
                recordingPath,
                startClock: true,
                linkedCts.Token).ConfigureAwait(false);

            snapshotToNotify = startError is not null ? TransitionToErrorIfActive(startError) : startedSnap;

            if (startError is null && startedSnap is not null)
            {
                StartStallWatchdog();
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }

        NotifyIfNotNull(snapshotToNotify);
    }

    private async Task StopCoreAsync()
    {
        Interlocked.Exchange(ref _stopRequested, 1);
        _recoveryWork.Close();

        try
        {
            await _stopCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed.
        }

        RecorderStateSnapshot? stoppingSnap;
        lock (_stateLock)
        {
            stoppingSnap = TryTransitionLocked(RecorderState.Stopping);
        }

        NotifyIfNotNull(stoppingSnap);

        Task? startToAwait;
        lock (_controlLock)
        {
            startToAwait = _startTask;
        }

        await AwaitIgnoringErrorsAsync(startToAwait).ConfigureAwait(false);
        await _recoveryWork.WhenAll().ConfigureAwait(false);

        RecorderStateSnapshot? finalSnap = null;
        bool copyTimedOut;
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            StopClock();
            copyTimedOut = await StopCurrentSessionLockedAsync().ConfigureAwait(false);

            lock (_stateLock)
            {
                finalSnap = TryTransitionLocked(RecorderState.Stopped);
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }

        // Bounded drain so a hung SMB write never wedges shutdown.
        TimeSpan sessionDrainWait = copyTimedOut ? TimeSpan.FromMilliseconds(250) : _options.CopyDrainTimeout;
        bool drained = await _sessionCompletions.DrainAsync(sessionDrainWait, _timeProvider).ConfigureAwait(false);

        try
        {
            await _stallWatchdog.Completion.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
            drained = false;
        }

        _allBackgroundTasksDrained = drained;

        if (finalSnap is not null)
        {
            _diagnostics.Info("Recording stopped cleanly.");
            NotifyStateChanged(finalSnap);
        }
    }

    // ---------------------------------------------------------------- sessions

    private async Task<(string? Path, string? Error, bool Canceled)> AcquireRecordingPathAsync(
        bool isRestart,
        CancellationToken cancellationToken)
    {
        SmsCreateRecordingResponse recording;
        try
        {
            _diagnostics.Info(isRestart ? "Requesting new recording segment from SMS API." : "Initializing recording via SMS API.");
            recording = await _apiClient
                .CreateRecordingAsync(Username, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || IsStopRequested)
        {
            return (null, null, true);
        }
        catch (SmsApiException ex) when (ex.Kind == SmsApiFailureKind.Timeout)
        {
            _diagnostics.Warn($"SMS API request timed out ({(isRestart ? "restart" : "init")}).");
            string prefix = isRestart ? "Failed to reconnect to recording server" : "Failed to connect to recording server";
            return (null, $"{prefix}: {ex.Message}", false);
        }
        catch (SmsApiException ex) when (ex.Kind == SmsApiFailureKind.Network)
        {
            _diagnostics.Error("SMS API network failure.", ex);
            string prefix = isRestart ? "Failed to reconnect to recording server" : "Failed to connect to recording server";
            return (null, $"{prefix}. Check network connection ({ex.Message}).", false);
        }
        catch (SmsApiException ex)
        {
            _diagnostics.Error($"SMS API call failed ({ex.Kind}).", ex);
            string prefix = isRestart ? "Failed to re-initialize recording" : "Failed to initialize recording";
            return (null, $"{prefix}: {ex.Message}", false);
        }
        catch (Exception ex)
        {
            // Unknown failures may carry internal details (paths, parameter names); never show their text.
            _diagnostics.Error("SMS API call failed unexpectedly.", ex);
            string prefix = isRestart ? "Failed to re-initialize recording" : "Failed to initialize recording";
            return (null, $"{prefix}. Please tell your TA (details are in the log).", false);
        }

        if (!string.IsNullOrWhiteSpace(recording.Hostname))
        {
            lock (_stateLock)
            {
                _hostname = recording.Hostname;
            }
        }

        try
        {
            string validatedPath = RecorderPathValidator.Validate(
                recording.Path,
                _environment.Platform,
                _options,
                recording.Filename);
            return (validatedPath, null, false);
        }
        catch (RecordingPathRejectedException ex)
        {
            _diagnostics.Warn("Recording path validation rejected server response.");
            return (null, ex.Message, false);
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Recording path validation failed unexpectedly.", ex);
            return (null, "The recording server returned an unusable recording location. Please tell your TA.", false);
        }
    }

    /// <summary>Starts a session and transitions to Recording. Caller holds <see cref="_lifecycleLock"/>.</summary>
    private async Task<(string? Error, RecorderStateSnapshot? Snapshot)> StartSessionLockedAsync(
        string recordingPath,
        bool startClock,
        CancellationToken cancellationToken)
    {
        long sessionId = Interlocked.Increment(ref _sessionCounter);
        SessionStartResult result = await _sessionFactory
            .StartAsync(sessionId, recordingPath, OnSessionInterrupted, cancellationToken)
            .ConfigureAwait(false);

        if (result.Status != SessionStartStatus.Started || result.Session is not RecordingSession session)
        {
            // Failed → error message for the caller; Canceled → (null, null), the caller is stopping.
            return (result.Status == SessionStartStatus.Failed ? result.Error : null, null);
        }

        Volatile.Write(ref _session, session);
        _sessionCompletions.Track(session.Completion);

        RecorderStateSnapshot? snapshot = null;
        lock (_stateLock)
        {
            if (CanTransition(_state, RecorderState.Recording) && !IsStopRequested)
            {
                if (startClock)
                {
                    _startedTimestamp = _timeProvider.GetTimestamp();
                    _stoppedElapsed = null;
                }

                _errorMessage = null;
                snapshot = TryTransitionLocked(RecorderState.Recording);
            }
        }

        if (snapshot is null)
        {
            await StopCurrentSessionLockedAsync().ConfigureAwait(false);
            return (null, null);
        }

        _diagnostics.Info($"Recording started (session #{sessionId}).");
        return (null, snapshot);
    }

    /// <summary>Detaches and stops the current session. Caller holds <see cref="_lifecycleLock"/>.</summary>
    private async Task<bool> StopCurrentSessionLockedAsync(bool forceKill = false)
    {
        RecordingSession? session = Interlocked.Exchange(ref _session, null);
        return session is not null && await session.StopAsync(forceKill).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- recovery

    private void OnSessionInterrupted(RecordingSession session, SessionInterruption kind, Exception? exception) =>
        _recoveryWork.TryRun(() => HandleSessionInterruptionAsync(session, kind, exception));

    private RecordingSession? GetSessionIfRecording()
    {
        lock (_stateLock)
        {
            if (_state != RecorderState.Recording)
            {
                return null;
            }
        }

        return Volatile.Read(ref _session);
    }

    private void OnSessionStalled(RecordingSession session) =>
        OnSessionInterrupted(session, SessionInterruption.Stalled, null);

    private void StartStallWatchdog()
    {
        if (IsStopRequested)
        {
            return;
        }

        try
        {
            _stallWatchdog.Start(_stopCts.Token);
        }
        catch (ObjectDisposedException)
        {
            // Recorder already disposed.
        }
    }

    /// <summary>
    /// Single recovery path for every way a running session can end: ffmpeg exit, storage write failure,
    /// stalled output, or a planned restart after a display change. Ignores sessions that are no longer current.
    /// </summary>
    private async Task HandleSessionInterruptionAsync(
        RecordingSession session,
        SessionInterruption kind,
        Exception? exception)
    {
        bool countsAsFailure = kind != SessionInterruption.DisplayChanged;
        string lastFailure;
        RecorderStateSnapshot? immediateErrorSnap = null;

        try
        {
            await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (!CanRecover() || !ReferenceEquals(session, Volatile.Read(ref _session)))
            {
                return;
            }

            lastFailure = await DescribeInterruptionAsync(session, kind, exception).ConfigureAwait(false);

            // Planned restarts (display change) also end a long, healthy session: keep its stability credit.
            lock (_stateLock)
            {
                _restartPolicy.OnSessionEnded(session.Uptime);
            }

            // Stalled or failed writes cannot drain; kill ffmpeg instead of waiting for a graceful 'q'.
            await StopCurrentSessionLockedAsync(
                forceKill: kind is SessionInterruption.Stalled or SessionInterruption.StorageWriteFailed)
                .ConfigureAwait(false);

            if (countsAsFailure)
            {
                bool exhausted;
                int totalAttempts;
                lock (_stateLock)
                {
                    exhausted = _restartPolicy.IsExhausted;
                    totalAttempts = _restartPolicy.TotalRestarts;
                }

                if (exhausted)
                {
                    StopClock();
                    immediateErrorSnap = TransitionToErrorIfActive(FormatExhaustedRestartMessage(lastFailure, totalAttempts));
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (immediateErrorSnap is not null)
        {
            NotifyStateChanged(immediateErrorSnap);
            return;
        }

        await RunRestartLoopAsync(lastFailure, plannedFirstAttempt: !countsAsFailure).ConfigureAwait(false);
    }

    private async Task<string> DescribeInterruptionAsync(
        RecordingSession session,
        SessionInterruption kind,
        Exception? exception)
    {
        switch (kind)
        {
            case SessionInterruption.FFmpegExited:
                _diagnostics.Warn($"ffmpeg exited abruptly (exit code {session.ExitCode}).");
                return await session.DescribeExitAsync().ConfigureAwait(false);

            case SessionInterruption.StorageWriteFailed:
                _diagnostics.Error($"Recording storage write failed (session #{session.Id}).", exception);
                return "Recording storage write failed. Check that the network share is still connected.";

            case SessionInterruption.Stalled:
            {
                int seconds = (int)Math.Ceiling(_options.StallTimeout.TotalSeconds);
                _diagnostics.Warn($"Recording stalled: no data written for {seconds}s (session #{session.Id}).");
                return $"Recording stalled: no video data was saved for {seconds} seconds. Check that the network share is still connected.";
            }

            default:
                _diagnostics.Info($"Display configuration changed; restarting capture (session #{session.Id}).");
                return "Failed to restart recording after a display configuration change.";
        }
    }

    private async Task RunRestartLoopAsync(string lastFailure, bool plannedFirstAttempt)
    {
        bool plannedAttempt = plannedFirstAttempt;
        while (!IsStopRequested)
        {
            int consecutiveAttempt = 0;
            RecorderStateSnapshot restartingSnap;

            lock (_stateLock)
            {
                if (IsStopRequested || !CanTransition(_state, RecorderState.Restarting))
                {
                    return;
                }

                // A planned restart (display change) is not a failure: no attempt consumed, no backoff.
                if (!plannedAttempt && !_restartPolicy.TryBeginAttempt(out consecutiveAttempt))
                {
                    break;
                }

                restartingSnap = TryTransitionLocked(RecorderState.Restarting, isPlannedRestart: plannedAttempt)!;
            }

            NotifyStateChanged(restartingSnap);
            plannedAttempt = false;

            TimeSpan delay = _restartPolicy.GetBackoffDelay(consecutiveAttempt);
            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, _timeProvider, _stopCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            if (!CanRecover())
            {
                return;
            }

            (string? newPath, string? initError, bool canceled) = await AcquireRecordingPathAsync(
                isRestart: true,
                _stopCts.Token).ConfigureAwait(false);

            if (canceled || IsStopRequested)
            {
                return;
            }

            if (initError is not null || newPath is null)
            {
                lastFailure = initError ?? "Failed to re-initialize recording.";
                continue;
            }

            RecorderStateSnapshot? restartedSnap;
            await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (!CanRecover())
                {
                    return;
                }

                (string? startError, RecorderStateSnapshot? snap) = await StartSessionLockedAsync(
                    newPath,
                    startClock: false,
                    _stopCts.Token).ConfigureAwait(false);

                if (startError is not null)
                {
                    lastFailure = startError;
                    continue;
                }

                if (snap is null)
                {
                    return;
                }

                restartedSnap = snap;
            }
            finally
            {
                _lifecycleLock.Release();
            }

            NotifyStateChanged(restartedSnap);
            return;
        }

        RecorderStateSnapshot? exhaustedSnap;
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!CanRecover())
            {
                return;
            }

            StopClock();
            exhaustedSnap = TransitionToErrorIfActive(FormatExhaustedRestartMessage(lastFailure, RestartCount));
        }
        finally
        {
            _lifecycleLock.Release();
        }

        NotifyIfNotNull(exhaustedSnap);
    }

    private bool CanRecover()
    {
        lock (_stateLock)
        {
            return !IsStopRequested && IsActive(_state);
        }
    }

    // ---------------------------------------------------------------- state

    private void StopClock()
    {
        lock (_stateLock)
        {
            if (_startedTimestamp is long started && _stoppedElapsed is null)
            {
                _stoppedElapsed = _timeProvider.GetElapsedTime(started);
            }
        }
    }

    private static bool IsActive(RecorderState state) =>
        state is RecorderState.Initializing or RecorderState.Recording or RecorderState.Restarting;

    /// <summary>
    /// The recorder's state machine in one place:
    /// <list type="bullet">
    /// <item>Initializing → Initializing (start re-announces), Recording, Restarting, Error, Stopping</item>
    /// <item>Recording ⇄ Restarting, and either → Error or Stopping</item>
    /// <item>Error → Error only (a newer failure replaces the message): it stays on screen until the app exits</item>
    /// <item>Stopping → Stopped; Stopped is final</item>
    /// </list>
    /// </summary>
    internal static bool CanTransition(RecorderState from, RecorderState to) => to switch
    {
        RecorderState.Initializing => from == RecorderState.Initializing,
        RecorderState.Recording or RecorderState.Restarting or RecorderState.Stopping => IsActive(from),
        RecorderState.Error => IsActive(from) || from == RecorderState.Error,
        RecorderState.Stopped => from is not (RecorderState.Stopped or RecorderState.Error),
        _ => false
    };

    /// <summary>
    /// Moves to <paramref name="to"/> when the table allows it. Once stop was requested only Stopping/Stopped
    /// are allowed. Caller holds <see cref="_stateLock"/>; returns the snapshot to publish, or null.
    /// </summary>
    private RecorderStateSnapshot? TryTransitionLocked(RecorderState to, bool isPlannedRestart = false)
    {
        bool stopGated = to is not (RecorderState.Stopping or RecorderState.Stopped);
        if ((stopGated && IsStopRequested) || !CanTransition(_state, to))
        {
            return null;
        }

        _state = to;
        _stateSequence++;
        return CreateSnapshotLocked(isPlannedRestart);
    }

    private RecorderStateSnapshot? TransitionStateIfActive(RecorderState newState)
    {
        lock (_stateLock)
        {
            return TryTransitionLocked(newState);
        }
    }

    private RecorderStateSnapshot? TransitionToErrorIfActive(string message)
    {
        lock (_stateLock)
        {
            if (IsStopRequested || !CanTransition(_state, RecorderState.Error))
            {
                return null;
            }

            _errorMessage = message;
            return TryTransitionLocked(RecorderState.Error);
        }
    }

    private RecorderStateSnapshot CreateSnapshotLocked(bool isPlannedRestart = false) =>
        new(
            _stateSequence,
            _state,
            _hostname,
            isPlannedRestart ? 0 : _restartPolicy.ConsecutiveFailures,
            _restartPolicy.MaxConsecutiveAttempts,
            _restartPolicy.TotalRestarts,
            _errorMessage,
            isPlannedRestart);

    private void NotifyIfNotNull(RecorderStateSnapshot? snapshot)
    {
        if (snapshot is not null)
        {
            NotifyStateChanged(snapshot);
        }
    }

    private void NotifyStateChanged(RecorderStateSnapshot snapshot)
    {
        Action<RecorderStateSnapshot>? handlers = StateChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (Delegate d in handlers.GetInvocationList())
        {
            try
            {
                ((Action<RecorderStateSnapshot>)d)(snapshot);
            }
            catch (Exception ex)
            {
                _diagnostics.Error("StateChanged subscriber threw an exception.", ex);
            }
        }
    }

    // ---------------------------------------------------------------- helpers

    private CancellationTokenSource CreateLinkedStopTokenSource(CancellationToken cancellationToken)
    {
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopCts.Token);
        }
        catch (ObjectDisposedException)
        {
            var canceled = new CancellationTokenSource();
            canceled.Cancel();
            return canceled;
        }
    }

    private static async Task AwaitIgnoringErrorsAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // The awaited work handles and reports its own errors.
        }
    }

    private static string FormatExhaustedRestartMessage(string lastFailure, int attempts)
    {
        if (attempts <= 0)
        {
            return lastFailure;
        }

        string noun = attempts == 1 ? "attempt" : "attempts";
        return $"{lastFailure}{Environment.NewLine}(Failed after {attempts} restart {noun}.)";
    }
}
