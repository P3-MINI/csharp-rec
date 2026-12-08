namespace p3_rec;

/// <summary>Something that makes observable forward progress (e.g. bytes reaching storage).</summary>
internal interface IProgressTracked
{
    TimeSpan IdleTime { get; }

    void ResetIdleTimer();
}

/// <summary>
/// Periodically checks the active target and reports it once when it made no progress for
/// <c>stallTimeout</c>. The target's idle timer is re-armed on report so a slow recovery is not re-queued.
/// </summary>
internal sealed class StallWatchdog<TTarget>
    where TTarget : class, IProgressTracked
{
    private readonly TimeSpan _stallTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly IRecorderDiagnostics _diagnostics;
    private readonly Func<TTarget?> _getActiveTarget;
    private readonly Action<TTarget> _onStalled;
    private readonly Lock _startLock = new();
    private Task? _loop;

    public StallWatchdog(
        TimeSpan stallTimeout,
        TimeProvider timeProvider,
        IRecorderDiagnostics diagnostics,
        Func<TTarget?> getActiveTarget,
        Action<TTarget> onStalled)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(getActiveTarget);
        ArgumentNullException.ThrowIfNull(onStalled);

        _stallTimeout = stallTimeout;
        _timeProvider = timeProvider;
        _diagnostics = diagnostics;
        _getActiveTarget = getActiveTarget;
        _onStalled = onStalled;
    }

    public bool IsEnabled => _stallTimeout > TimeSpan.Zero;

    public Task Completion
    {
        get
        {
            lock (_startLock)
            {
                return _loop ?? Task.CompletedTask;
            }
        }
    }

    /// <summary>Starts the check loop once; it ends when <paramref name="cancellationToken"/> is cancelled.</summary>
    public void Start(CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return;
        }

        lock (_startLock)
        {
            _loop ??= Task.Run(() => RunAsync(cancellationToken), CancellationToken.None);
        }
    }

    internal void Check()
    {
        TTarget? target = _getActiveTarget();
        if (target is null || target.IdleTime < _stallTimeout)
        {
            return;
        }

        target.ResetIdleTimer();
        _onStalled(target);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        long intervalTicks = Math.Clamp(
            _stallTimeout.Ticks / 4,
            TimeSpan.FromMilliseconds(50).Ticks,
            TimeSpan.FromSeconds(5).Ticks);

        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromTicks(intervalTicks), _timeProvider);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    Check();
                }
                catch (Exception ex)
                {
                    // One bad tick must not disable stall detection for the rest of the exam.
                    _diagnostics.Error("Stall watchdog check failed.", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Owner stopping.
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Stall watchdog failed.", ex);
        }
    }
}
