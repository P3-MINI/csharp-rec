using System.Text;

namespace p3_rec;

public interface ISingleInstanceActivator
{
    event Action? ActivationRequested;
    void StartListening();
    void StopListening();
}

public enum SingleInstanceOutcome
{
    /// <summary>This process is the single instance.</summary>
    Acquired,

    /// <summary>Another instance runs and was asked to show its window.</summary>
    ActivatedExisting,

    /// <summary>Another instance holds the lock but did not answer (hung or exiting): tell the student.</summary>
    ExistingUnresponsive
}

public sealed record SingleInstanceResult(SingleInstanceOutcome Outcome, SingleInstanceCoordinator? Instance);

/// <summary>
/// One FairPlay instance per user session. A second launch asks the first to show its window; when the first
/// does not answer, the second waits briefly for it to exit and takes over, so a relaunch never silently does
/// nothing. Implemented per platform by <see cref="UnixSingleInstance"/> and <see cref="WindowsSingleInstance"/>.
/// </summary>
public abstract class SingleInstanceCoordinator : ISingleInstanceActivator, IDisposable
{
    internal const string ActivatePayload = "SHOW";
    // Long enough to survive a typical graceful ffmpeg/share flush if a student relaunches right after exiting.
    internal static readonly TimeSpan TakeOverWait = TimeSpan.FromSeconds(6);
    internal static readonly TimeSpan TakeOverRetryInterval = TimeSpan.FromMilliseconds(150);
    private const int MaxConsecutiveListenerErrors = 10;
    private static readonly TimeSpan ClientReadTimeout = TimeSpan.FromMilliseconds(500);

    private readonly Lock _listenerLock = new();
    private readonly Lock _stopSyncLock = new();
    private readonly CancellationTokenSource _listenCts = new();
    private Task? _listenTask;
    private bool _listeningStopped;
    private int _disposed;

    private protected SingleInstanceCoordinator(IRecorderDiagnostics diagnostics)
    {
        Diagnostics = diagnostics;
    }

    public event Action? ActivationRequested;

    private protected IRecorderDiagnostics Diagnostics { get; }

    public void StartListening()
    {
        lock (_listenerLock)
        {
            if (_listenTask is not null || Volatile.Read(ref _listeningStopped) || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _listenTask = StartListenerCore(_listenCts.Token);
        }
    }

    /// <summary>
    /// Stops answering activation pings while retaining the lock until exit finishes, so a relaunch
    /// during shutdown waits in take-over rather than being told this dying instance will show its window.
    /// Serialized so <see cref="Dispose"/> never releases ownership before <see cref="StopListenerCore"/> completes.
    /// </summary>
    public void StopListening()
    {
        lock (_stopSyncLock)
        {
            if (_listeningStopped)
            {
                return;
            }

            _listeningStopped = true;

            Task? listenTask;
            lock (_listenerLock)
            {
                try
                {
                    _listenCts.Cancel();
                }
                catch
                {
                    // Ignore cancellation errors.
                }

                listenTask = _listenTask;
            }

            StopListenerCore();

            if (listenTask is not null)
            {
                try
                {
                    listenTask.Wait(TimeSpan.FromMilliseconds(500));
                }
                catch
                {
                    // Ignore listener shutdown errors.
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopListening();
        ReleaseOwnership();
        _listenCts.Dispose();
    }

    /// <summary>Shared try-acquire → try-signal → bounded retry loop used by both Unix and Windows implementations.</summary>
    internal static SingleInstanceResult AcquireWithTakeOver(
        Func<TimeSpan, SingleInstanceCoordinator?> tryAcquire,
        Func<bool> trySignal,
        TimeSpan waitBudget,
        IRecorderDiagnostics diagnostics,
        TimeProvider? timeProvider = null,
        Action<TimeSpan>? sleep = null)
    {
        timeProvider ??= TimeProvider.System;

        if (tryAcquire(TimeSpan.Zero) is SingleInstanceCoordinator immediate)
        {
            diagnostics.Info("Acquired single-instance lock.");
            return new(SingleInstanceOutcome.Acquired, immediate);
        }

        if (trySignal())
        {
            diagnostics.Info("FairPlay is already running; asked it to show its window.");
            return new(SingleInstanceOutcome.ActivatedExisting, null);
        }

        // The running instance did not answer: it may be starting up or finishing its exit.
        // Retry both ownership acquisition and signaling so neither race produces a false unresponsive error.
        long startTimestamp = timeProvider.GetTimestamp();
        while (timeProvider.GetElapsedTime(startTimestamp) < waitBudget)
        {
            if (sleep is not null)
            {
                sleep(TakeOverRetryInterval);
            }

            if (tryAcquire(TakeOverRetryInterval) is SingleInstanceCoordinator later)
            {
                diagnostics.Warn("Previous instance did not answer and then exited; took over the instance lock.");
                return new(SingleInstanceOutcome.Acquired, later);
            }

            if (trySignal())
            {
                diagnostics.Info("FairPlay finished starting and accepted activation.");
                return new(SingleInstanceOutcome.ActivatedExisting, null);
            }
        }

        diagnostics.Error("Another FairPlay instance holds the lock but does not respond.");
        return new(SingleInstanceOutcome.ExistingUnresponsive, null);
    }

    private protected static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path) || new FileInfo(path).LinkTarget is not null)
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    /// <summary>Starts the activation listener; returns its task, or null when it could not be bound.</summary>
    private protected abstract Task? StartListenerCore(CancellationToken cancellationToken);

    /// <summary>Unblocks a pending accept/wait and removes the activation endpoint so no new pings succeed.</summary>
    private protected abstract void StopListenerCore();

    /// <summary>Releases the lock/mutex so a later launch can become the instance.</summary>
    private protected abstract void ReleaseOwnership();

    /// <summary>Runs an accept loop: reads one short payload per client and raises activation for "SHOW".</summary>
    private protected async Task RunListenerLoopAsync(
        Func<CancellationToken, Task<Stream>> acceptAsync,
        string listenerName,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[32];
        int consecutiveErrors = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using Stream client = await acceptAsync(cancellationToken).ConfigureAwait(false);
                consecutiveErrors = 0;

                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readCts.CancelAfter(ClientReadTimeout);

                int read = await client.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                if (read > 0 && Encoding.UTF8.GetString(buffer, 0, read).Trim() == ActivatePayload)
                {
                    Diagnostics.Info("Second launch asked this instance to show its window.");
                    ActivationRequested?.Invoke();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Single idle client timed out; keep listening without counting as a listener failure.
                continue;
            }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveErrors++;
                if (consecutiveErrors >= MaxConsecutiveListenerErrors)
                {
                    Diagnostics.Warn($"Stopping {listenerName} after repeated errors ({ex.GetType().Name}).");
                    try
                    {
                        StopListenerCore();
                    }
                    catch
                    {
                        // Ignore cleanup errors when stopping a failed listener.
                    }

                    break;
                }

                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * consecutiveErrors), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
