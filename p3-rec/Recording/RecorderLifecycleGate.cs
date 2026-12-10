namespace p3_rec;

/// <summary>
/// Serializes one-shot and repeatable control commands (Start, Pause, Resume, Stop) for
/// <see cref="RecorderService"/>, owns per-cycle cancellation (<see cref="_runCts"/>) and lifetime
/// cancellation (<see cref="_stopCts"/>), and tracks every in-flight control task so shutdown drains all of them.
/// </summary>
internal sealed class RecorderLifecycleGate : IDisposable
{
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stopCts = new();
    private readonly HashSet<Task> _inFlightControlTasks = [];

    private CancellationTokenSource? _runCts;
    private bool _startedOnce;
    private Task? _pauseTask;
    private Task? _resumeTask;
    private Task? _stopTask;
    private int _stopRequested;
    private int _disposed;

    public bool IsStopRequested => Volatile.Read(ref _stopRequested) != 0;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public CancellationToken StopToken
    {
        get
        {
            try
            {
                return _stopCts.Token;
            }
            catch (ObjectDisposedException)
            {
                return new CancellationToken(canceled: true);
            }
        }
    }

    public CancellationToken GetCurrentRunToken()
    {
        lock (_lock)
        {
            if (_runCts is null)
            {
                return new CancellationToken(canceled: true);
            }

            try
            {
                return _runCts.Token;
            }
            catch (ObjectDisposedException)
            {
                return new CancellationToken(canceled: true);
            }
        }
    }

    public Task ExecuteStartAsync(CancellationToken callerToken, Func<CancellationToken, Task> work)
    {
        TaskCompletionSource tcs;
        CancellationToken runToken;
        lock (_lock)
        {
            if (_startedOnce)
            {
                throw new InvalidOperationException("RecorderService.StartAsync can only be called once.");
            }

            if (IsStopRequested || IsDisposed || callerToken.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            _startedOnce = true;
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token);
            runToken = _runCts.Token;
            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlightControlTasks.Add(tcs.Task);
        }

        // Run outside gate lock so synchronous preambles never nest locks or raise StateChanged under lock.
        return RunTrackedControlAsync(() => work(runToken), tcs);
    }

    public Task ExecutePauseAsync(
        Func<RecorderStateSnapshot?> tryTransitionToPausing,
        Func<RecorderStateSnapshot, Func<Task>, Action, Task> work)
    {
        TaskCompletionSource tcs;
        RecorderStateSnapshot pausingSnap;
        CancellationTokenSource? runCtsToCancel;

        lock (_lock)
        {
            if (IsStopRequested || IsDisposed)
            {
                return Task.CompletedTask;
            }

            if (_pauseTask is not null)
            {
                return _pauseTask;
            }

            if (tryTransitionToPausing() is not RecorderStateSnapshot snap)
            {
                return Task.CompletedTask;
            }

            pausingSnap = snap;
            runCtsToCancel = _runCts;
            _runCts = null;
            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pauseTask = tcs.Task;
            _inFlightControlTasks.Add(tcs.Task);
        }

        return RunTrackedControlAsync(
            async () =>
            {
                try
                {
                    await work(
                        pausingSnap,
                        () => CancelSafelyAsync(runCtsToCancel),
                        () => ClearPauseSlot(tcs.Task)).ConfigureAwait(false);
                }
                finally
                {
                    runCtsToCancel?.Dispose();
                }
            },
            tcs);
    }

    public Task ExecuteResumeAsync(
        Func<bool> isPaused,
        CancellationToken callerToken,
        Func<CancellationToken, Action, Task> work)
    {
        TaskCompletionSource tcs;
        CancellationToken runToken;

        lock (_lock)
        {
            if (IsStopRequested || IsDisposed || callerToken.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            if (_resumeTask is not null)
            {
                return _resumeTask;
            }

            if (!isPaused() || _pauseTask is not null)
            {
                return Task.CompletedTask;
            }

            _runCts?.Dispose();
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token);
            runToken = _runCts.Token;
            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _resumeTask = tcs.Task;
            _inFlightControlTasks.Add(tcs.Task);
        }

        return RunTrackedControlAsync(
            () => work(runToken, () => ClearResumeSlot(tcs.Task)),
            tcs);
    }

    public Task ExecuteStopAsync(Func<Task> work)
    {
        TaskCompletionSource tcs;
        lock (_lock)
        {
            if (_stopTask is not null)
            {
                return _stopTask;
            }

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopTask = tcs.Task;
        }

        return RunOneShotAsync(work, tcs);
    }

    private void ClearPauseSlot(Task ownTask)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_pauseTask, ownTask))
            {
                _pauseTask = null;
            }
        }
    }

    private void ClearResumeSlot(Task ownTask)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_resumeTask, ownTask))
            {
                _resumeTask = null;
            }
        }
    }

    private void CompleteControlTask(Task ownTask)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_pauseTask, ownTask))
            {
                _pauseTask = null;
            }

            if (ReferenceEquals(_resumeTask, ownTask))
            {
                _resumeTask = null;
            }

            _inFlightControlTasks.Remove(ownTask);
        }
    }

    public Task RequestStopAndCancelAsync()
    {
        Interlocked.Exchange(ref _stopRequested, 1);
        return CancelSafelyAsync(_stopCts);
    }

    public async Task AwaitAllInFlightControlTasksAsync()
    {
        Task[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _inFlightControlTasks];
        }

        if (snapshot.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(snapshot).ConfigureAwait(false);
        }
        catch
        {
            // Control tasks handle and report their own errors.
        }
    }

    public void ResetStartSlot()
    {
        lock (_lock)
        {
            if (!IsStopRequested && !IsDisposed)
            {
                _startedOnce = false;
            }
        }
    }

    public void CancelAndClearRunCts()
    {
        CancellationTokenSource? toDispose;
        lock (_lock)
        {
            toDispose = _runCts;
            _runCts = null;
        }

        if (toDispose is not null)
        {
            try
            {
                toDispose.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if already disposed.
            }

            toDispose.Dispose();
        }
    }

    public bool TryDispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return false;
        }

        CancellationTokenSource? remainingRunCts;
        lock (_lock)
        {
            remainingRunCts = _runCts;
            _runCts = null;
        }

        remainingRunCts?.Dispose();
        _stopCts.Dispose();
        return true;
    }

    public void Dispose() => TryDispose();

    private Task RunTrackedControlAsync(Func<Task> action, TaskCompletionSource tcs)
    {
        _ = ExecuteTrackedControlAsync(action, tcs);
        return tcs.Task;
    }

    private async Task ExecuteTrackedControlAsync(Func<Task> action, TaskCompletionSource tcs)
    {
        Exception? error = null;
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        // Clear control slots BEFORE completing tcs so any waiter waking up never sees stale in-flight slots.
        CompleteControlTask(tcs.Task);
        if (error is not null)
        {
            tcs.TrySetException(error);
        }
        else
        {
            tcs.TrySetResult();
        }
    }

    private static Task RunOneShotAsync(Func<Task> action, TaskCompletionSource tcs)
    {
        _ = ExecuteOneShotAsync(action, tcs);
        return tcs.Task;
    }

    private static async Task ExecuteOneShotAsync(Func<Task> action, TaskCompletionSource tcs)
    {
        try
        {
            await action().ConfigureAwait(false);
            tcs.TrySetResult();
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
        }
    }

    private static async Task CancelSafelyAsync(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed.
        }
    }

    public static CancellationTokenSource CreateLinkedTokenSource(CancellationToken first, CancellationToken second)
    {
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(first, second);
        }
        catch (ObjectDisposedException)
        {
            var canceled = new CancellationTokenSource();
            canceled.Cancel();
            return canceled;
        }
    }
}
