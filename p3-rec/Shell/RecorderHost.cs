namespace p3_rec;

internal interface IRecorderHost
{
    bool IsShuttingDown { get; }
    void BeginShutdown();
    Task ShutdownAsync();
}

internal interface IRecorderCommandHost
{
    void Start();
    Task PauseAsync();
    Task ResumeAsync();
    Task<bool> RetryAsync(Func<IRecorderService, Task> onReplacedAsync);
}

/// <summary>
/// Owns the application's current recorder: starting it, pausing/resuming it, swapping it for a fresh one on Retry,
/// and disposing every recorder it created exactly once at shutdown. UI-framework independent.
/// Never invokes the factory or disposes recorders while holding its lock.
/// </summary>
internal sealed class RecorderHost : IRecorderHost, IRecorderCommandHost
{
    private readonly Func<IRecorderService> _factory;
    private readonly Lock _lock = new();

    private IRecorderService _current;
    private IRecorderService? _startedInstance;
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

    /// <summary>Starts the current recorder once (idempotent per instance; ignored during retry or shutdown).</summary>
    public void Start()
    {
        if (IsShuttingDown || Volatile.Read(ref _retrying) != 0)
        {
            return;
        }

        IRecorderService toStart;
        lock (_lock)
        {
            if (IsShuttingDown || Volatile.Read(ref _retrying) != 0 || ReferenceEquals(_startedInstance, _current))
            {
                return;
            }

            _startedInstance = _current;
            toStart = _current;
        }

        _ = StartSafelyAsync(toStart);
    }

    public async Task PauseAsync()
    {
        if (IsShuttingDown)
        {
            return;
        }

        try
        {
            await Current.PauseAsync().ConfigureAwait(false);
        }
        catch
        {
            // The recorder handles and logs pause failures.
        }
    }

    public async Task ResumeAsync()
    {
        if (IsShuttingDown)
        {
            return;
        }

        try
        {
            await Current.ResumeAsync().ConfigureAwait(false);
        }
        catch
        {
            // The recorder reports resume failures through its Error state.
        }
    }

    /// <summary>
    /// Replaces the current recorder with a new one, disposes the previous one first, starts the new one
    /// (so its state advances Ready → Initializing before binding), and then awaits <paramref name="onReplacedAsync"/>
    /// (e.g. marshaled to the UI thread). Returns false when ignored (retry already running or shutting down).
    /// </summary>
    public Task<bool> RetryAsync(Action<IRecorderService> onReplaced)
    {
        ArgumentNullException.ThrowIfNull(onReplaced);
        return RetryAsync(next =>
        {
            onReplaced(next);
            return Task.CompletedTask;
        });
    }

    public async Task<bool> RetryAsync(Func<IRecorderService, Task> onReplacedAsync)
    {
        ArgumentNullException.ThrowIfNull(onReplacedAsync);
        if (Interlocked.Exchange(ref _retrying, 1) != 0)
        {
            return false;
        }

        try
        {
            lock (_lock)
            {
                if (IsShuttingDown || _shutdownTask is not null)
                {
                    return false;
                }
            }

            // Construct the replacement outside _lock so user factories cannot deadlock ShutdownAsync.
            IRecorderService next = _factory();
            IRecorderService previous;
            var previousDisposeDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_lock)
            {
                if (IsShuttingDown || _shutdownTask is not null)
                {
                    previous = next;
                    previousDisposeDone = null!;
                }
                else
                {
                    previous = _current;
                    _current = next;
                    _startedInstance = null;
                    _pendingPreviousDispose = previousDisposeDone.Task;
                }
            }

            if (previousDisposeDone is null)
            {
                await DisposeSafelyAsync(next).ConfigureAwait(false);
                return false;
            }

            // Dispose previous BEFORE starting or rebinding so the window never sits in Ready during teardown.
            try
            {
                await DisposeSafelyAsync(previous).ConfigureAwait(false);
            }
            finally
            {
                previousDisposeDone.TrySetResult();
                lock (_lock)
                {
                    if (ReferenceEquals(_pendingPreviousDispose, previousDisposeDone.Task))
                    {
                        _pendingPreviousDispose = null;
                    }
                }
            }

            // Re-check after awaiting so a recorder (and ffmpeg) is never started or bound during shutdown.
            lock (_lock)
            {
                if (IsShuttingDown)
                {
                    return false;
                }

                _startedInstance = next;
            }

            // Start next immediately BEFORE rebinding UI: StartAsync synchronously transitions Ready -> Initializing
            // before its first await, so the UI binds directly to Initializing with zero flash of Ready.
            _ = StartSafelyAsync(next);

            if (IsShuttingDown)
            {
                return false;
            }

            try
            {
                await onReplacedAsync(next).ConfigureAwait(false);
            }
            catch
            {
                // Never leave an unbound recorder running in the background if UI rebinding throws.
                if (!IsShuttingDown)
                {
                    await StopSafelyAsync(next).ConfigureAwait(false);
                }

                throw;
            }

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

        IRecorderService currentToDispose;
        Task? pendingPrevious;
        TaskCompletionSource shutdownTcs;

        lock (_lock)
        {
            if (_shutdownTask is not null)
            {
                return _shutdownTask;
            }

            currentToDispose = _current;
            pendingPrevious = _pendingPreviousDispose;
            shutdownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _shutdownTask = shutdownTcs.Task;
        }

        _ = CompleteShutdownAsync(currentToDispose, pendingPrevious, shutdownTcs);
        return shutdownTcs.Task;
    }

    private static async Task CompleteShutdownAsync(
        IRecorderService current,
        Task? pendingPrevious,
        TaskCompletionSource shutdownTcs)
    {
        try
        {
            Task currentDispose = DisposeSafelyAsync(current);
            if (pendingPrevious is not null)
            {
                await Task.WhenAll(pendingPrevious, currentDispose).ConfigureAwait(false);
            }
            else
            {
                await currentDispose.ConfigureAwait(false);
            }

            shutdownTcs.TrySetResult();
        }
        catch (Exception ex)
        {
            shutdownTcs.TrySetException(ex);
        }
    }

    private static async Task DisposeSafelyAsync(IRecorderService recorder)
    {
        try
        {
            await recorder.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore cleanup errors during swap or shutdown.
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

    private static async Task StopSafelyAsync(IRecorderService recorder)
    {
        try
        {
            await recorder.StopAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore stop failures while rolling back an unbound replacement recorder.
        }
    }
}
