namespace p3_rec;

/// <summary>
/// Keeps track of fire-and-forget work so an owner can stop accepting new work and then wait,
/// with a bound, for what is still running. Failures are logged, never rethrown.
/// </summary>
internal sealed class BackgroundWorkTracker
{
    private readonly string _description;
    private readonly IRecorderDiagnostics _diagnostics;
    private readonly Func<bool> _isShuttingDown;
    private readonly Lock _lock = new();
    private readonly Dictionary<object, Task> _tasks = [];
    private bool _closed;

    public BackgroundWorkTracker(string description, IRecorderDiagnostics diagnostics, Func<bool> isShuttingDown)
    {
        _description = description;
        _diagnostics = diagnostics;
        _isShuttingDown = isShuttingDown;
    }

    /// <summary>Runs <paramref name="work"/> on the thread pool unless <see cref="Close"/> was called.</summary>
    public bool TryRun(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var key = new object();
        lock (_lock)
        {
            // Checked under the lock so work is either rejected or visible to a later WhenAll/DrainAsync.
            if (_closed)
            {
                return false;
            }

            _tasks[key] = Task.Run(() => RunAsync(work, key));
            return true;
        }
    }

    /// <summary>Tracks an already-running task until it completes (accepted even after <see cref="Close"/>).</summary>
    public void Track(Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.IsCompleted)
        {
            return;
        }

        var key = new object();
        lock (_lock)
        {
            _tasks[key] = task;
        }

        _ = task.ContinueWith(
            _ => Remove(key),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Stops accepting new <see cref="TryRun"/> work. Idempotent.</summary>
    public void Close()
    {
        lock (_lock)
        {
            _closed = true;
        }
    }

    /// <summary>Completes when everything tracked right now has finished (never faults).</summary>
    public Task WhenAll()
    {
        Task[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _tasks.Values];
        }

        return snapshot.Length == 0 ? Task.CompletedTask : IgnoreErrorsAsync(Task.WhenAll(snapshot));
    }

    /// <summary>Waits up to <paramref name="timeout"/>; returns false when work was still running.</summary>
    public async Task<bool> DrainAsync(TimeSpan timeout, TimeProvider timeProvider)
    {
        try
        {
            await WhenAll().WaitAsync(timeout, timeProvider).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            _diagnostics.Warn($"Timed out waiting for {_description} during shutdown.");
            return false;
        }
    }

    private async Task RunAsync(Func<Task> work, object key)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown in progress or the work was superseded.
        }
        catch (ObjectDisposedException) when (_isShuttingDown())
        {
            // Late work racing owner disposal.
        }
        catch (Exception ex)
        {
            _diagnostics.Error($"Unexpected exception in {_description}.", ex);
        }
        finally
        {
            Remove(key);
        }
    }

    private void Remove(object key)
    {
        lock (_lock)
        {
            _tasks.Remove(key);
        }
    }

    private static async Task IgnoreErrorsAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Tracked work reports its own failures.
        }
    }
}
