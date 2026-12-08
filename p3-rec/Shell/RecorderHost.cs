namespace p3_rec;

/// <summary>
/// Owns the application's current recorder: starting it, swapping it for a fresh one on Retry,
/// and disposing every recorder it created exactly once at shutdown. UI-framework independent.
/// </summary>
internal sealed class RecorderHost
{
    private readonly Func<IRecorderService> _factory;
    private readonly Lock _lock = new();

    private IRecorderService _current;
    private Task? _pendingPreviousDispose;
    private Task? _shutdownTask;
    private int _retrying;
    private int _shuttingDown;

    public RecorderHost(Func<IRecorderService> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;
        _current = factory();
    }

    public IRecorderService Current
    {
        get
        {
            lock (_lock)
            {
                return _current;
            }
        }
    }

    public bool IsShuttingDown => Volatile.Read(ref _shuttingDown) != 0;

    public void Start() => _ = StartSafelyAsync(Current);

    /// <summary>
    /// Replaces the current recorder with a new one, disposes the previous one, then starts the new one.
    /// <paramref name="onReplaced"/> runs synchronously right after the swap (e.g. to rebind the UI).
    /// Returns false when ignored (a retry is already running or shutdown has begun).
    /// </summary>
    public async Task<bool> RetryAsync(Action<IRecorderService> onReplaced)
    {
        ArgumentNullException.ThrowIfNull(onReplaced);
        if (Interlocked.Exchange(ref _retrying, 1) != 0)
        {
            return false;
        }

        try
        {
            IRecorderService next;
            Task previousDispose;
            lock (_lock)
            {
                if (IsShuttingDown || _shutdownTask is not null)
                {
                    return false;
                }

                IRecorderService previous = _current;
                next = _factory();
                _current = next;
                previousDispose = previous.DisposeAsync().AsTask();
                _pendingPreviousDispose = previousDispose;
            }

            onReplaced(next);

            try
            {
                await previousDispose;
            }
            catch
            {
                // Ignore cleanup errors of the failed previous recorder.
            }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_pendingPreviousDispose, previousDispose))
                    {
                        _pendingPreviousDispose = null;
                    }
                }
            }

            // Re-check after awaiting so a recorder (and ffmpeg) is never started during shutdown.
            if (IsShuttingDown)
            {
                await ShutdownAsync();
                return false;
            }

            _ = StartSafelyAsync(next);
            return true;
        }
        finally
        {
            Interlocked.Exchange(ref _retrying, 0);
        }
    }

    public void NotifyDisplayConfigurationChanged()
    {
        if (IsShuttingDown)
        {
            return;
        }

        try
        {
            Current.NotifyDisplayConfigurationChanged();
        }
        catch
        {
            // A display-change notification must never crash the shell.
        }
    }

    /// <summary>Blocks future retries without starting disposal yet.</summary>
    public void BeginShutdown() => Interlocked.Exchange(ref _shuttingDown, 1);

    /// <summary>Disposes the current recorder and any previous one still being disposed. Idempotent.</summary>
    public Task ShutdownAsync()
    {
        BeginShutdown();
        lock (_lock)
        {
            if (_shutdownTask is not null)
            {
                return _shutdownTask;
            }

            Task currentDispose = _current.DisposeAsync().AsTask();
            _shutdownTask = _pendingPreviousDispose is Task previous
                ? Task.WhenAll(previous, currentDispose)
                : currentDispose;
            return _shutdownTask;
        }
    }

    private static async Task StartSafelyAsync(IRecorderService recorder)
    {
        try
        {
            await recorder.StartAsync().ConfigureAwait(false);
        }
        catch
        {
            // The recorder reports its own failures through its Error state.
        }
    }
}
