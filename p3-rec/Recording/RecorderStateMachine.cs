namespace p3_rec;

/// <summary>
/// Thread-safe state machine, monotonic snapshot sequence, cumulative elapsed clock, and restart budget
/// for <see cref="RecorderService"/>. Automatically freezes the elapsed clock on pausing, stopping, or error,
/// and never raises events while holding its lock.
/// </summary>
internal sealed class RecorderStateMachine
{
    private readonly Lock _stateLock = new();
    private readonly RestartPolicy _restartPolicy;
    private readonly TimeProvider _timeProvider;

    private long _stateSequence;
    private RecorderState _state = RecorderState.Ready;
    private string _hostname;
    private string? _errorMessage;
    private TimeSpan _accumulatedElapsed;
    private long? _segmentStartTimestamp;

    public RecorderStateMachine(string initialHostname, RecorderOptions options, TimeProvider timeProvider)
    {
        _hostname = initialHostname;
        _restartPolicy = new RestartPolicy(options);
        _timeProvider = timeProvider;
    }

    public TimeSpan Elapsed
    {
        get
        {
            lock (_stateLock)
            {
                return _segmentStartTimestamp is long started
                    ? _accumulatedElapsed + _timeProvider.GetElapsedTime(started)
                    : _accumulatedElapsed;
            }
        }
    }

    public RecorderStateSnapshot GetSnapshot()
    {
        lock (_stateLock)
        {
            return CreateSnapshotLocked();
        }
    }

    public bool IsRecording
    {
        get
        {
            lock (_stateLock)
            {
                return _state == RecorderState.Recording;
            }
        }
    }

    public bool IsPaused
    {
        get
        {
            lock (_stateLock)
            {
                return _state == RecorderState.Paused;
            }
        }
    }

    public bool CanRecover(bool stopRequested)
    {
        lock (_stateLock)
        {
            return !stopRequested && _state.IsActive();
        }
    }

    public void SetHostname(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname))
        {
            return;
        }

        lock (_stateLock)
        {
            _hostname = hostname;
        }
    }

    public void ResetConsecutiveFailures()
    {
        lock (_stateLock)
        {
            _restartPolicy.ResetConsecutiveFailures();
        }
    }

    public RecorderStateSnapshot? TryTransition(RecorderState to, bool stopRequested, bool isPlannedRestart = false)
    {
        lock (_stateLock)
        {
            return TryTransitionLocked(to, stopRequested, isPlannedRestart);
        }
    }

    public RecorderStateSnapshot? TryTransitionToRecording(bool startClock, bool stopRequested)
    {
        lock (_stateLock)
        {
            if (stopRequested || !CanTransition(_state, RecorderState.Recording))
            {
                return null;
            }

            if (startClock && _segmentStartTimestamp is null)
            {
                _segmentStartTimestamp = _timeProvider.GetTimestamp();
            }

            _errorMessage = null;
            return TryTransitionLocked(RecorderState.Recording, stopRequested);
        }
    }

    public RecorderStateSnapshot? TryTransitionToError(string message, bool stopRequested)
    {
        lock (_stateLock)
        {
            if (stopRequested || !CanTransition(_state, RecorderState.Error))
            {
                return null;
            }

            _errorMessage = message;
            return TryTransitionLocked(RecorderState.Error, stopRequested);
        }
    }

    public RecorderStateSnapshot? TryRollbackStartToReady(bool stopRequested)
    {
        lock (_stateLock)
        {
            if (stopRequested || _state != RecorderState.Initializing)
            {
                return null;
            }

            FreezeClockLocked();
            _state = RecorderState.Ready;
            _stateSequence++;
            return CreateSnapshotLocked();
        }
    }

    public RecorderStateSnapshot? TryRollbackResumeToPaused(bool stopRequested)
    {
        lock (_stateLock)
        {
            if (stopRequested || _state != RecorderState.Initializing)
            {
                return null;
            }

            FreezeClockLocked();
            _state = RecorderState.Paused;
            _stateSequence++;
            return CreateSnapshotLocked();
        }
    }

    public void RecordSessionEnded(TimeSpan uptime, out bool isExhausted, out int totalRestarts)
    {
        lock (_stateLock)
        {
            _restartPolicy.OnSessionEnded(uptime);
            isExhausted = _restartPolicy.IsExhausted;
            totalRestarts = _restartPolicy.TotalRestarts;
        }
    }

    public bool TryBeginRestartAttempt(
        bool plannedAttempt,
        bool stopRequested,
        out int consecutiveAttempt,
        out RecorderStateSnapshot? snapshot,
        out bool exhausted)
    {
        lock (_stateLock)
        {
            consecutiveAttempt = 0;
            snapshot = null;
            exhausted = false;

            if (stopRequested || !CanTransition(_state, RecorderState.Restarting))
            {
                return false;
            }

            // A planned restart (display change) is not a failure: no attempt consumed, no backoff.
            if (!plannedAttempt && !_restartPolicy.TryBeginAttempt(out consecutiveAttempt))
            {
                exhausted = true;
                return false;
            }

            snapshot = TryTransitionLocked(RecorderState.Restarting, stopRequested, isPlannedRestart: plannedAttempt);
            return snapshot is not null;
        }
    }

    public TimeSpan GetBackoffDelay(int consecutiveAttempt) => _restartPolicy.GetBackoffDelay(consecutiveAttempt);

    /// <summary>
    /// The recorder's state machine in one place:
    /// <list type="bullet">
    /// <item>Ready → Initializing (Start), Stopping, Stopped</item>
    /// <item>Initializing → Recording, Restarting, Error, Stopping</item>
    /// <item>Recording ⇄ Restarting; either → Pausing, Error, Stopping</item>
    /// <item>Pausing → Paused, Stopping; Paused → Initializing (Resume), Stopping</item>
    /// <item>Error → Error only (a newer failure replaces the message): stays on screen until exit/Retry</item>
    /// <item>Stopping → Stopped; Stopped is final</item>
    /// </list>
    /// </summary>
    internal static bool CanTransition(RecorderState from, RecorderState to) => to switch
    {
        RecorderState.Initializing => from is RecorderState.Ready or RecorderState.Paused,
        RecorderState.Recording or RecorderState.Restarting => from.IsActive(),
        RecorderState.Pausing => from is RecorderState.Recording or RecorderState.Restarting,
        RecorderState.Paused => from == RecorderState.Pausing,
        RecorderState.Stopping => from is not (RecorderState.Stopping or RecorderState.Stopped or RecorderState.Error),
        RecorderState.Error => from.IsActive() || from == RecorderState.Error,
        RecorderState.Stopped => from is not (RecorderState.Stopped or RecorderState.Error),
        _ => false
    };

    public static void Notify(
        Action<RecorderStateSnapshot>? handlers,
        RecorderStateSnapshot? snapshot,
        IRecorderDiagnostics diagnostics)
    {
        if (handlers is null || snapshot is null)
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
                diagnostics.Error("StateChanged subscriber threw an exception.", ex);
            }
        }
    }

    private RecorderStateSnapshot? TryTransitionLocked(RecorderState to, bool stopRequested, bool isPlannedRestart = false)
    {
        bool stopGated = to is not (RecorderState.Stopping or RecorderState.Stopped);
        if ((stopGated && stopRequested) || !CanTransition(_state, to))
        {
            return null;
        }

        // Freeze the elapsed clock atomically whenever leaving active recording/restarting.
        if (to is RecorderState.Pausing or RecorderState.Paused or RecorderState.Stopping or RecorderState.Stopped or RecorderState.Error)
        {
            FreezeClockLocked();
        }

        _state = to;
        _stateSequence++;
        return CreateSnapshotLocked(isPlannedRestart);
    }

    private void FreezeClockLocked()
    {
        if (_segmentStartTimestamp is long started)
        {
            _accumulatedElapsed += _timeProvider.GetElapsedTime(started);
            _segmentStartTimestamp = null;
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
}
