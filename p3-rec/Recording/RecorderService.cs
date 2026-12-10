namespace p3_rec;

/// <summary>
/// Coordinates recording lifecycle (Ready → Initializing → Recording ⇄ Paused → Stopping → Stopped):
/// delegates command gating/tokens to <see cref="RecorderLifecycleGate"/>, path acquisition to
/// <see cref="RecordingEndpointResolver"/>, state/budget transitions to <see cref="RecorderStateMachine"/>,
/// byte pumping to <see cref="RecordingSession"/>, recovery to <see cref="SessionRecoveryCoordinator"/>,
/// and stall detection to <see cref="StallWatchdog{TTarget}"/>.
/// </summary>
public sealed class RecorderService : IRecorderService, IRecoverySessionHost
{
    private readonly RecorderOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IRecorderDiagnostics _diagnostics;
    private readonly RecorderLifecycleGate _gate = new();
    private readonly RecorderStateMachine _stateMachine;
    private readonly RecordingEndpointResolver _endpointResolver;
    private readonly RecordingSessionFactory _sessionFactory;
    private readonly SessionRecoveryCoordinator _recoveryCoordinator;
    private readonly StallWatchdog<RecordingSession> _stallWatchdog;
    private readonly Debouncer _displayChangeDebouncer;

    // Locks, in the order they may nest:
    //   _lifecycleLock (async) serializes session start/pause/stop/restart; never held while raising StateChanged.
    //   _gate._lock guards control-task slots and _runCts references (never held across async preambles).
    //   _stateMachine._stateLock guards state/snapshot fields; held only for short, synchronous updates.
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly BackgroundWorkTracker _recoveryWork;
    private readonly BackgroundWorkTracker _sessionCompletions;

    private RecordingSession? _session;
    private long _sessionCounter;
    private bool _allBackgroundTasksDrained;

    public RecorderService(
        ISmsApiClient apiClient,
        IRecordingStorage storage,
        IFFmpegRunner ffmpegRunner,
        IHostEnvironment environment,
        RecorderOptions? options = null,
        TimeProvider? timeProvider = null,
        IRecorderDiagnostics? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(apiClient);
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(ffmpegRunner);
        ArgumentNullException.ThrowIfNull(environment);

        _options = options ?? RecorderOptions.Default;
        _options.Validate();

        _timeProvider = timeProvider ?? TimeProvider.System;
        _diagnostics = diagnostics ?? NullRecorderDiagnostics.Instance;

        _stateMachine = new RecorderStateMachine(environment.Hostname, _options, _timeProvider);
        _endpointResolver = new RecordingEndpointResolver(apiClient, environment, _options, _diagnostics);
        _sessionFactory = new RecordingSessionFactory(
            storage,
            ffmpegRunner,
            environment,
            _options,
            _timeProvider,
            _diagnostics);
        _stallWatchdog = new StallWatchdog<RecordingSession>(
            _options.StallTimeout,
            _timeProvider,
            _diagnostics,
            GetSessionIfRecording,
            OnSessionStalled);
        _displayChangeDebouncer = new Debouncer(_options.DisplayChangeDebounce, _timeProvider);
        _recoveryWork = new BackgroundWorkTracker("recording recovery handler", _diagnostics, () => _gate.IsStopRequested);
        _sessionCompletions = new BackgroundWorkTracker("copy monitor tasks", _diagnostics, () => _gate.IsStopRequested);

        Username = environment.Username;
        _recoveryCoordinator = new SessionRecoveryCoordinator(
            Username,
            _stateMachine,
            _endpointResolver,
            this,
            _timeProvider,
            _diagnostics);
    }

    public string Username { get; }

    // Convenience views over the snapshot (not part of IRecorderStatus; used by diagnostics and tests).
    public string Hostname => GetSnapshot().Hostname;
    public RecorderState State => GetSnapshot().State;
    public string? ErrorMessage => GetSnapshot().ErrorMessage;
    public int RestartCount => GetSnapshot().TotalRestartCount;
    public TimeSpan Elapsed => _stateMachine.Elapsed;

    public event Action<RecorderStateSnapshot>? StateChanged;

    public RecorderStateSnapshot GetSnapshot() => _stateMachine.GetSnapshot();

    public Task StartAsync(CancellationToken cancellationToken = default) =>
        _gate.ExecuteStartAsync(
            cancellationToken,
            runToken => StartCycleCoreAsync(isResume: false, runToken, cancellationToken, clearResumeSlot: null));

    public Task PauseAsync() =>
        _gate.ExecutePauseAsync(
            () => _stateMachine.TryTransition(RecorderState.Pausing, _gate.IsStopRequested),
            PauseCoreAsync);

    public Task ResumeAsync(CancellationToken cancellationToken = default) =>
        _gate.ExecuteResumeAsync(
            () => _stateMachine.IsPaused,
            cancellationToken,
            (runToken, clearResumeSlot) => ResumeCoreAsync(runToken, cancellationToken, clearResumeSlot));

    public Task StopAsync() => _gate.ExecuteStopAsync(StopCoreAsync);

    public void NotifyDisplayConfigurationChanged()
    {
        if (!_options.RestartOnDisplayChange || _gate.IsStopRequested || !_stateMachine.IsRecording)
        {
            return;
        }

        CancellationToken runToken = _gate.GetCurrentRunToken();
        if (runToken.IsCancellationRequested)
        {
            return;
        }

        _recoveryWork.TryRun(async () =>
        {
            if (runToken.IsCancellationRequested)
            {
                return;
            }

            // Bursts of RandR/monitor events collapse into a single capture restart.
            if (await _displayChangeDebouncer.WaitAsync(runToken).ConfigureAwait(false) &&
                Volatile.Read(ref _session) is RecordingSession session)
            {
                await _recoveryCoordinator
                    .HandleInterruptionAsync(session, SessionInterruption.DisplayChanged, null)
                    .ConfigureAwait(false);
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);

        if (!_gate.TryDispose())
        {
            return;
        }

        _displayChangeDebouncer.Dispose();
        if (_allBackgroundTasksDrained)
        {
            _lifecycleLock.Dispose();
        }
    }

    // ---------------------------------------------------------------- IRecoverySessionHost

    bool IRecoverySessionHost.IsStopRequested => _gate.IsStopRequested || _gate.GetCurrentRunToken().IsCancellationRequested;

    CancellationToken IRecoverySessionHost.StopToken => _gate.GetCurrentRunToken();

    TimeSpan IRecoverySessionHost.StallTimeout => _options.StallTimeout;

    async Task<bool> IRecoverySessionHost.RunSerializedAsync(Func<ISerializedSessionScope, Task> action)
    {
        try
        {
            await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        try
        {
            await action(new SerializedSessionScope(this)).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    void IRecoverySessionHost.NotifyStateChanged(RecorderStateSnapshot? snapshot) => Notify(snapshot);

    private sealed class SerializedSessionScope(RecorderService owner) : ISerializedSessionScope
    {
        public RecordingSession? CurrentSession => Volatile.Read(ref owner._session);

        public Task<bool> StopCurrentSessionAsync(bool forceKill) =>
            owner.StopCurrentSessionLockedAsync(forceKill);

        public Task<(string? Error, RecorderStateSnapshot? Snapshot)> StartRestartedSessionAsync(
            string recordingPath,
            CancellationToken cancellationToken) =>
            owner.StartSessionLockedAsync(recordingPath, startClock: false, cancellationToken);
    }

    // ---------------------------------------------------------------- start / pause / resume / stop

    private Task ResumeCoreAsync(CancellationToken runToken, CancellationToken callerToken, Action clearResumeSlot)
    {
        _diagnostics.Info("Resuming recording into a new segment.");
        return StartCycleCoreAsync(isResume: true, runToken, callerToken, clearResumeSlot);
    }

    private async Task StartCycleCoreAsync(
        bool isResume,
        CancellationToken runToken,
        CancellationToken callerToken,
        Action? clearResumeSlot)
    {
        using CancellationTokenSource linkedCts = RecorderLifecycleGate.CreateLinkedTokenSource(callerToken, runToken);
        if (linkedCts.IsCancellationRequested || _gate.IsStopRequested)
        {
            Notify(RollbackCanceledCycleIfCallerOnly(isResume, callerToken, runToken, clearResumeSlot));
            return;
        }

        if (_stateMachine.TryTransition(RecorderState.Initializing, _gate.IsStopRequested) is not RecorderStateSnapshot initSnap)
        {
            return;
        }

        Notify(initSnap);

        // Pre-flight environment validation (e.g., Wayland/DISPLAY) before creating an unused server file.
        string? envError = _sessionFactory.ValidateEnvironment();
        if (!string.IsNullOrWhiteSpace(envError))
        {
            _diagnostics.Warn("Environment pre-flight validation failed.");
            clearResumeSlot?.Invoke();
            Notify(_stateMachine.TryTransitionToError(envError, _gate.IsStopRequested));
            return;
        }

        EndpointResolutionResult endpoint = await _endpointResolver
            .ResolveAsync(Username, isRestart: isResume, () => _gate.IsStopRequested || runToken.IsCancellationRequested, linkedCts.Token)
            .ConfigureAwait(false);
        _stateMachine.SetHostname(endpoint.Hostname);

        if (endpoint.Canceled || _gate.IsStopRequested || runToken.IsCancellationRequested)
        {
            Notify(RollbackCanceledCycleIfCallerOnly(isResume, callerToken, runToken, clearResumeSlot));
            return;
        }

        if (endpoint.Error is not null || endpoint.Path is null)
        {
            clearResumeSlot?.Invoke();
            Notify(_stateMachine.TryTransitionToError(endpoint.Error ?? "Failed to initialize recording.", _gate.IsStopRequested));
            return;
        }

        RecorderStateSnapshot? snapshotToNotify = null;
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_gate.IsStopRequested || linkedCts.IsCancellationRequested)
            {
                snapshotToNotify = RollbackCanceledCycleIfCallerOnly(isResume, callerToken, runToken, clearResumeSlot);
            }
            else
            {
                (string? startError, RecorderStateSnapshot? startedSnap) = await StartSessionLockedAsync(
                    endpoint.Path,
                    startClock: true,
                    linkedCts.Token).ConfigureAwait(false);

                if (startError is null && startedSnap is null && callerToken.IsCancellationRequested)
                {
                    snapshotToNotify = RollbackCanceledCycleIfCallerOnly(isResume, callerToken, runToken, clearResumeSlot);
                }
                else
                {
                    snapshotToNotify = startError is not null
                        ? _stateMachine.TryTransitionToError(startError, _gate.IsStopRequested)
                        : startedSnap;

                    if (startError is null && startedSnap is not null)
                    {
                        StartStallWatchdog();
                    }

                    // Clear resume slot BEFORE releasing _lifecycleLock / notifying so an immediate Pause->Resume
                    // triggered inside StateChanged never collides with this completing resume task.
                    clearResumeSlot?.Invoke();
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (snapshotToNotify is not null)
        {
            Notify(snapshotToNotify);
        }
    }

    private async Task PauseCoreAsync(
        RecorderStateSnapshot pausingSnap,
        Func<Task> cancelRunCtsAsync,
        Action clearPauseSlot)
    {
        _diagnostics.Info("Pausing recording.");
        Notify(pausingSnap);

        await cancelRunCtsAsync().ConfigureAwait(false);
        await _recoveryWork.WhenAll().ConfigureAwait(false);

        RecorderStateSnapshot? pausedSnap;
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await StopCurrentSessionLockedAsync(forceKill: false).ConfigureAwait(false);
            _stateMachine.ResetConsecutiveFailures();
            pausedSnap = _stateMachine.TryTransition(RecorderState.Paused, _gate.IsStopRequested);

            // Clear pause slot BEFORE releasing _lifecycleLock / notifying so an immediate Resume->Pause
            // triggered inside StateChanged never sees this completing pause task.
            clearPauseSlot();
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (pausedSnap is not null)
        {
            _diagnostics.Info("Recording paused cleanly.");
            Notify(pausedSnap);
        }
    }

    private async Task StopCoreAsync()
    {
        _recoveryWork.Close();
        await _gate.RequestStopAndCancelAsync().ConfigureAwait(false);

        Notify(_stateMachine.TryTransition(RecorderState.Stopping, _gate.IsStopRequested));

        await _gate.AwaitAllInFlightControlTasksAsync().ConfigureAwait(false);
        await _recoveryWork.WhenAll().ConfigureAwait(false);

        RecorderStateSnapshot? finalSnap;
        bool copyTimedOut;
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            copyTimedOut = await StopCurrentSessionLockedAsync().ConfigureAwait(false);
            finalSnap = _stateMachine.TryTransition(RecorderState.Stopped, _gate.IsStopRequested);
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
            await _stallWatchdog.Completion.WaitAsync(TimeSpan.FromSeconds(1), _timeProvider).ConfigureAwait(false);
        }
        catch
        {
            drained = false;
        }

        _allBackgroundTasksDrained = drained;

        if (finalSnap is not null)
        {
            _diagnostics.Info("Recording stopped cleanly.");
            Notify(finalSnap);
        }
    }

    // ---------------------------------------------------------------- sessions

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
            return (result.Status == SessionStartStatus.Failed ? result.Error : null, null);
        }

        Volatile.Write(ref _session, session);
        _sessionCompletions.Track(session.Completion);

        RecorderStateSnapshot? snapshot = _stateMachine.TryTransitionToRecording(startClock, _gate.IsStopRequested);
        if (snapshot is null)
        {
            await StopCurrentSessionLockedAsync().ConfigureAwait(false);
            return (null, null);
        }

        _diagnostics.Info($"Recording started (session #{sessionId}).");
        return (null, snapshot);
    }

    private async Task<bool> StopCurrentSessionLockedAsync(bool forceKill = false)
    {
        RecordingSession? session = Interlocked.Exchange(ref _session, null);
        return session is not null && await session.StopAsync(forceKill).ConfigureAwait(false);
    }

    private void OnSessionInterrupted(RecordingSession session, SessionInterruption kind, Exception? exception) =>
        _recoveryWork.TryRun(() => _recoveryCoordinator.HandleInterruptionAsync(session, kind, exception));

    private RecordingSession? GetSessionIfRecording() =>
        _stateMachine.IsRecording ? Volatile.Read(ref _session) : null;

    private void OnSessionStalled(RecordingSession session) =>
        OnSessionInterrupted(session, SessionInterruption.Stalled, null);

    private void StartStallWatchdog()
    {
        if (_gate.IsStopRequested)
        {
            return;
        }

        _stallWatchdog.Start(_gate.StopToken);
    }

    // ---------------------------------------------------------------- helpers

    private RecorderStateSnapshot? RollbackCanceledCycleIfCallerOnly(
        bool isResume,
        CancellationToken callerToken,
        CancellationToken runToken,
        Action? clearResumeSlot)
    {
        if (!callerToken.IsCancellationRequested || _gate.IsStopRequested || runToken.IsCancellationRequested)
        {
            return null;
        }

        _gate.CancelAndClearRunCts();

        if (isResume)
        {
            // Transition state back to Paused BEFORE clearing the resume slot so a racing ResumeAsync
            // never observes an empty slot while state is still Initializing.
            RecorderStateSnapshot? rolledBack = _stateMachine.TryRollbackResumeToPaused(_gate.IsStopRequested);
            clearResumeSlot?.Invoke();
            return rolledBack;
        }

        // Transition state back to Ready BEFORE resetting the start slot so a racing StartAsync sees Ready.
        RecorderStateSnapshot? rolledBackToReady = _stateMachine.TryRollbackStartToReady(_gate.IsStopRequested);
        _gate.ResetStartSlot();
        return rolledBackToReady;
    }

    private void Notify(RecorderStateSnapshot? snapshot) =>
        RecorderStateMachine.Notify(StateChanged, snapshot, _diagnostics);
}
