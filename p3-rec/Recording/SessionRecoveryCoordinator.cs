namespace p3_rec;

/// <summary>
/// Capability passed inside <see cref="IRecoverySessionHost.RunSerializedAsync"/> so session mutations
/// can only be invoked while the lifecycle lock is held (enforced at compile time).
/// </summary>
internal interface ISerializedSessionScope
{
    RecordingSession? CurrentSession { get; }
    Task<bool> StopCurrentSessionAsync(bool forceKill);
    Task<(string? Error, RecorderStateSnapshot? Snapshot)> StartRestartedSessionAsync(
        string recordingPath,
        CancellationToken cancellationToken);
}

/// <summary>
/// Encapsulates synchronized session operations owned by <see cref="RecorderService"/> so
/// <see cref="SessionRecoveryCoordinator"/> never touches the underlying lifecycle semaphore directly.
/// </summary>
internal interface IRecoverySessionHost
{
    bool IsStopRequested { get; }
    CancellationToken StopToken { get; }
    TimeSpan StallTimeout { get; }

    Task<bool> RunSerializedAsync(Func<ISerializedSessionScope, Task> action);
    void NotifyStateChanged(RecorderStateSnapshot? snapshot);
}

/// <summary>
/// Handles mid-recording session interruptions (ffmpeg exit, storage write error, stall, or display change)
/// and runs the exponential-backoff restart loop until recording resumes, retries exhaust, or stop is requested.
/// </summary>
internal sealed class SessionRecoveryCoordinator
{
    private readonly string _username;
    private readonly RecorderStateMachine _stateMachine;
    private readonly RecordingEndpointResolver _endpointResolver;
    private readonly IRecoverySessionHost _host;
    private readonly TimeProvider _timeProvider;
    private readonly IRecorderDiagnostics _diagnostics;

    public SessionRecoveryCoordinator(
        string username,
        RecorderStateMachine stateMachine,
        RecordingEndpointResolver endpointResolver,
        IRecoverySessionHost host,
        TimeProvider timeProvider,
        IRecorderDiagnostics diagnostics)
    {
        _username = username;
        _stateMachine = stateMachine;
        _endpointResolver = endpointResolver;
        _host = host;
        _timeProvider = timeProvider;
        _diagnostics = diagnostics;
    }

    public async Task HandleInterruptionAsync(
        RecordingSession session,
        SessionInterruption kind,
        Exception? exception)
    {
        bool countsAsFailure = kind != SessionInterruption.DisplayChanged;
        string? lastFailure = null;
        RecorderStateSnapshot? immediateErrorSnap = null;
        bool shouldRestart = false;

        bool acquired = await _host.RunSerializedAsync(async scope =>
        {
            if (!_stateMachine.CanRecover(_host.IsStopRequested) || !ReferenceEquals(session, scope.CurrentSession))
            {
                return;
            }

            lastFailure = await DescribeInterruptionAsync(session, kind, exception).ConfigureAwait(false);

            // Planned restarts (display change) also end a long, healthy session: keep its stability credit.
            _stateMachine.RecordSessionEnded(session.Uptime, out bool exhausted, out int totalRestarts);

            // Stalled or failed writes cannot drain; kill ffmpeg instead of waiting for a graceful 'q'.
            bool forceKill = kind is SessionInterruption.Stalled or SessionInterruption.StorageWriteFailed;
            await scope.StopCurrentSessionAsync(forceKill).ConfigureAwait(false);

            if (countsAsFailure && exhausted)
            {
                immediateErrorSnap = _stateMachine.TryTransitionToError(
                    FormatExhaustedRestartMessage(lastFailure, totalRestarts),
                    _host.IsStopRequested);
                return;
            }

            shouldRestart = true;
        }).ConfigureAwait(false);

        if (!acquired)
        {
            return;
        }

        if (immediateErrorSnap is not null)
        {
            _host.NotifyStateChanged(immediateErrorSnap);
            return;
        }

        if (shouldRestart && lastFailure is not null)
        {
            await RunRestartLoopAsync(lastFailure, plannedFirstAttempt: !countsAsFailure).ConfigureAwait(false);
        }
    }

    internal async Task<string> DescribeInterruptionAsync(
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
                int seconds = (int)Math.Ceiling(_host.StallTimeout.TotalSeconds);
                _diagnostics.Warn($"Recording stalled: no data written for {seconds}s (session #{session.Id}).");
                return $"Recording stalled: no video data was saved for {seconds} seconds. Check that the network share is still connected.";
            }

            default:
                _diagnostics.Info($"Display configuration changed; restarting capture (session #{session.Id}).");
                return "Failed to restart recording after a display configuration change.";
        }
    }

    internal static string FormatExhaustedRestartMessage(string lastFailure, int attempts)
    {
        if (attempts <= 0)
        {
            return lastFailure;
        }

        string noun = attempts == 1 ? "attempt" : "attempts";
        return $"{lastFailure}{Environment.NewLine}(Failed after {attempts} restart {noun}.)";
    }

    private async Task RunRestartLoopAsync(string lastFailure, bool plannedFirstAttempt)
    {
        CancellationToken stopToken = _host.StopToken;
        bool plannedAttempt = plannedFirstAttempt;

        while (!_host.IsStopRequested)
        {
            if (!_stateMachine.TryBeginRestartAttempt(
                    plannedAttempt,
                    _host.IsStopRequested,
                    out int consecutiveAttempt,
                    out RecorderStateSnapshot? restartingSnap,
                    out bool exhausted))
            {
                if (exhausted)
                {
                    break;
                }

                return;
            }

            _host.NotifyStateChanged(restartingSnap);
            plannedAttempt = false;

            TimeSpan delay = _stateMachine.GetBackoffDelay(consecutiveAttempt);
            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, _timeProvider, stopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            if (!_stateMachine.CanRecover(_host.IsStopRequested))
            {
                return;
            }

            EndpointResolutionResult endpoint = await _endpointResolver
                .ResolveAsync(_username, isRestart: true, () => _host.IsStopRequested, stopToken)
                .ConfigureAwait(false);
            _stateMachine.SetHostname(endpoint.Hostname);

            if (endpoint.Canceled || _host.IsStopRequested)
            {
                return;
            }

            if (endpoint.Error is not null || endpoint.Path is null)
            {
                lastFailure = endpoint.Error ?? "Failed to re-initialize recording.";
                continue;
            }

            RecorderStateSnapshot? restartedSnap = null;
            bool shouldContinue = false;
            bool shouldAbort = false;

            bool acquired = await _host.RunSerializedAsync(async scope =>
            {
                if (!_stateMachine.CanRecover(_host.IsStopRequested))
                {
                    shouldAbort = true;
                    return;
                }

                (string? startError, RecorderStateSnapshot? snap) = await scope
                    .StartRestartedSessionAsync(endpoint.Path, stopToken)
                    .ConfigureAwait(false);

                if (startError is not null)
                {
                    lastFailure = startError;
                    shouldContinue = true;
                    return;
                }

                if (snap is null)
                {
                    shouldAbort = true;
                    return;
                }

                restartedSnap = snap;
            }).ConfigureAwait(false);

            if (!acquired || shouldAbort)
            {
                return;
            }

            if (shouldContinue)
            {
                continue;
            }

            _host.NotifyStateChanged(restartedSnap);
            return;
        }

        RecorderStateSnapshot? exhaustedSnap = null;
        await _host.RunSerializedAsync(_ =>
        {
            if (!_stateMachine.CanRecover(_host.IsStopRequested))
            {
                return Task.CompletedTask;
            }

            int totalRestarts = _stateMachine.GetSnapshot().TotalRestartCount;
            exhaustedSnap = _stateMachine.TryTransitionToError(
                FormatExhaustedRestartMessage(lastFailure, totalRestarts),
                _host.IsStopRequested);
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        _host.NotifyStateChanged(exhaustedSnap);
    }
}
