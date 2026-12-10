namespace p3_rec;

/// <summary>
/// Collapses bursts of calls into one: each <see cref="WaitAsync"/> supersedes the previous pending one,
/// and only the call that stays unsuperseded for the whole delay returns true.
/// </summary>
internal sealed class Debouncer : IDisposable
{
    private readonly TimeSpan _delay;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private CancellationTokenSource? _pending;
    private bool _disposed;

    public Debouncer(TimeSpan delay, TimeProvider timeProvider)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _delay = delay;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Waits out the delay. Returns false when superseded by a later call, cancelled, or disposed.
    /// </summary>
    public async Task<bool> WaitAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        CancellationTokenSource mine;
        CancellationToken token;
        lock (_lock)
        {
            if (_disposed || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            _pending?.Cancel();
            _pending?.Dispose();
            mine = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _pending = mine;
            // Read the token under the lock: a later call cancels *and disposes* this source right after we leave.
            token = mine.Token;
        }

        try
        {
            if (_delay > TimeSpan.Zero)
            {
                await Task.Delay(_delay, _timeProvider, token).ConfigureAwait(false);
            }

            return !token.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pending?.Cancel();
            _pending?.Dispose();
            _pending = null;
        }
    }
}
