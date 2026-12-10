using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using p3_rec;

namespace p3_rec.Tests;

internal sealed class FakeHttpMessageHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
{
    public List<Uri?> RequestedUris { get; } = [];
    public int CallCount => RequestedUris.Count;

    public static FakeHttpMessageHandler Json(HttpStatusCode statusCode, string json)
        => new((_, _) => Task.FromResult(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }));

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        RequestedUris.Add(request.RequestUri);
        return handler(request, cancellationToken);
    }
}

internal sealed class ChunkedBytesHttpContent(byte[] data, TimeSpan? delayBeforeBody = null) : HttpContent
{
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        if (delayBeforeBody is TimeSpan delay && delay > TimeSpan.Zero)
        {
            await Task.Delay(delay).ConfigureAwait(false);
        }

        await stream.WriteAsync(data).ConfigureAwait(false);
    }

    protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
    {
        if (delayBeforeBody is TimeSpan delay && delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        return new MemoryStream(data, writable: false);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}

internal sealed class FakeHostEnvironment : IHostEnvironment
{
    public string Username { get; set; } = "jdoe";
    public string Hostname { get; set; } = "lab01";
    public OSPlatform Platform { get; set; } = OSPlatform.Linux;
    public Dictionary<string, string?> EnvironmentVariables { get; } = new(StringComparer.Ordinal);

    public string? GetEnvironmentVariable(string name)
        => EnvironmentVariables.TryGetValue(name, out string? value) ? value : null;
}

internal sealed class FakeRecordingStorage : IRecordingStorage
{
    private readonly Func<string, Stream> _openFactory;
    public List<string> OpenedPaths { get; } = [];

    public FakeRecordingStorage(Func<string, Stream> openFactory)
    {
        _openFactory = openFactory;
    }

    public static FakeRecordingStorage InMemory(out NonClosingMemoryStream stream)
    {
        var buffer = new NonClosingMemoryStream();
        stream = buffer;
        return new FakeRecordingStorage(_ => buffer);
    }

    public Task<Stream> OpenWriteAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        OpenedPaths.Add(path);
        return Task.FromResult(_openFactory(path));
    }
}

internal sealed class NonClosingMemoryStream : MemoryStream
{
    private readonly Lock _signalLock = new();
    private int _targetBytes = int.MaxValue;
    private int _targetFlushes = int.MaxValue;
    private TaskCompletionSource _bytesWrittenTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _flushedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool WasDisposed { get; private set; }
    public int FlushCount { get; private set; }

    public Task WaitForLengthAsync(int minBytes, TimeSpan timeout)
    {
        Task waitTask;
        lock (_signalLock)
        {
            if (Length >= minBytes)
            {
                return Task.CompletedTask;
            }

            _targetBytes = minBytes;
            _bytesWrittenTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = _bytesWrittenTcs.Task;
        }

        return waitTask.WaitAsync(timeout);
    }

    public Task WaitForFlushAsync(int minFlushes, TimeSpan timeout)
    {
        Task waitTask;
        lock (_signalLock)
        {
            if (FlushCount >= minFlushes)
            {
                return Task.CompletedTask;
            }

            _targetFlushes = minFlushes;
            _flushedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = _flushedTcs.Task;
        }

        return waitTask.WaitAsync(timeout);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        lock (_signalLock)
        {
            if (Length >= _targetBytes)
            {
                _bytesWrittenTcs.TrySetResult();
            }
        }
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        lock (_signalLock)
        {
            FlushCount++;
            if (FlushCount >= _targetFlushes)
            {
                _flushedTcs.TrySetResult();
            }
        }
        return base.FlushAsync(cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        WasDisposed = true;
    }
}

internal sealed class FaultingOutputStream(int failAfterBytes, Exception exceptionToThrow) : Stream
{
    private int _written;
    public bool WasDisposed { get; private set; }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _written;
    public override long Position { get => _written; set => throw new NotSupportedException(); }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _written += buffer.Length;
        if (_written > failAfterBytes)
        {
            return ValueTask.FromException(exceptionToThrow);
        }

        return ValueTask.CompletedTask;
    }

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        WasDisposed = true;
        base.Dispose(disposing);
    }
}

internal sealed class StallingOutputStream : Stream
{
    public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool WasDisposed { get; private set; }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => 0;
    public override long Position { get => 0; set => throw new NotSupportedException(); }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        WriteStarted.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
    }

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        WasDisposed = true;
        base.Dispose(disposing);
    }
}

internal sealed class FakeFFmpegRunner(
    Func<IHostEnvironment, IFFmpegProcess> startFactory,
    Func<IHostEnvironment, string?>? validateEnvironment = null) : IFFmpegRunner
{
    public int StartCount { get; private set; }

    public string? ValidateEnvironment(IHostEnvironment environment)
        => validateEnvironment is not null ? validateEnvironment(environment) : null;

    public IFFmpegProcess Start(IHostEnvironment environment)
    {
        StartCount++;
        return startFactory(environment);
    }
}

internal sealed class FakeFFmpegProcess : IFFmpegProcess
{
    private readonly Channel<byte[]> _stdout = Channel.CreateUnbounded<byte[]>();
    private readonly TaskCompletionSource _exitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _hasExited;
    private int _exitCode;

    public FakeFFmpegProcess(bool ignoreQuit = false, string? lastError = null)
    {
        IgnoreQuit = ignoreQuit;
        LastError = lastError;
        StandardOutput = new TestChannelReadStream(_stdout.Reader);
    }

    public bool IgnoreQuit { get; set; }
    public string? LastError { get; set; }
    public bool QuitSent { get; private set; }
    public bool Killed { get; private set; }
    public bool Disposed { get; private set; }

    public Stream StandardOutput { get; }
    public bool HasExited => _hasExited;
    public int ExitCode => _exitCode;

    public event EventHandler? Exited;

    public void EmitStdout(byte[] bytes) => _stdout.Writer.TryWrite(bytes);

    public void CompleteStdoutWithoutExit() => _stdout.Writer.TryComplete();

    public void CompleteWithExit(int exitCode, string? lastError = null)
    {
        if (lastError is not null)
        {
            LastError = lastError;
        }

        _exitCode = exitCode;
        _hasExited = true;
        _stdout.Writer.TryComplete();
        _exitedTcs.TrySetResult();
        Exited?.Invoke(this, EventArgs.Empty);
    }

    public void SendQuit()
    {
        QuitSent = true;
        if (!IgnoreQuit && !_hasExited)
        {
            CompleteWithExit(0);
        }
    }

    public async Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        try
        {
            await _exitedTcs.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return _hasExited;
        }
    }

    public void KillTree()
    {
        Killed = true;
        if (!_hasExited)
        {
            CompleteWithExit(137);
        }
    }

    public Task<string?> GetLastErrorAsync(TimeSpan waitTimeout, CancellationToken cancellationToken = default)
        => Task.FromResult(LastError);

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        _stdout.Writer.TryComplete();
        StandardOutput.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class TestChannelReadStream(ChannelReader<byte[]> reader) : Stream
    {
        private ReadOnlyMemory<byte> _current;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_current.IsEmpty)
            {
                while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (reader.TryRead(out byte[]? next) && next.Length > 0)
                    {
                        _current = next;
                        break;
                    }
                }

                if (_current.IsEmpty)
                {
                    return 0;
                }
            }

            int count = Math.Min(buffer.Length, _current.Length);
            _current[..count].CopyTo(buffer);
            _current = _current[count..];
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// Deterministic TimeProvider that controls GetUtcNow(), GetTimestamp(), and CreateTimer() (Task.Delay / WaitAsync).
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<ManualTimer> _timers = [];
    private TaskCompletionSource _timerRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _ticks = TimeSpan.FromHours(1).Ticks;
    private DateTimeOffset _utcNow = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _utcNow;
        }
    }

    public override long GetTimestamp()
    {
        lock (_lock)
        {
            return _ticks;
        }
    }

    /// <summary>Advances time in <paramref name="step"/>s until <paramref name="until"/> completes (bounded by real time).</summary>
    public async Task AdvanceUntilAsync(Task until, TimeSpan step, TimeSpan realTimeout)
    {
        DateTime deadline = DateTime.UtcNow + realTimeout;
        while (!until.IsCompleted)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not reached while advancing manual time.");
            }

            Advance(step);
            await Task.Delay(10);
        }

        await until;
    }

    public Task WaitForActiveTimerAsync(TimeSpan timeout)
    {
        Task waitTask;
        lock (_lock)
        {
            if (_timers.Any(t => t.DueTicks.HasValue && !t.Disposed))
            {
                return Task.CompletedTask;
            }

            waitTask = _timerRegistered.Task;
        }

        return waitTask.WaitAsync(timeout);
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_lock)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        List<(TimerCallback Callback, object? State)> toFire = [];

        lock (_lock)
        {
            _ticks += delta.Ticks;
            _utcNow = _utcNow.Add(delta);
            foreach (ManualTimer timer in _timers)
            {
                if (!timer.Disposed && timer.DueTicks is long due && due <= _ticks)
                {
                    toFire.Add((timer.Callback, timer.State));
                    if (timer.PeriodTicks is long period && period > 0)
                    {
                        timer.DueTicks = _ticks + period;
                    }
                    else
                    {
                        timer.DueTicks = null;
                    }
                }
            }
        }

        foreach ((TimerCallback cb, object? st) in toFire)
        {
            cb(st);
        }
    }

    private sealed class ManualTimer(ManualTimeProvider provider, TimerCallback callback, object? state) : ITimer
    {
        public TimerCallback Callback { get; } = callback;
        public object? State { get; } = state;
        public long? DueTicks { get; set; }
        public long? PeriodTicks { get; set; }
        public bool Disposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            bool fireNow = false;
            lock (provider._lock)
            {
                if (Disposed)
                {
                    return false;
                }

                PeriodTicks = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? null : period.Ticks;

                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    DueTicks = null;
                }
                else if (dueTime <= TimeSpan.Zero)
                {
                    DueTicks = null;
                    fireNow = true;
                }
                else
                {
                    DueTicks = provider._ticks + dueTime.Ticks;
                    provider._timerRegistered.TrySetResult();
                    provider._timerRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            if (fireNow)
            {
                Callback(State);
            }

            return true;
        }

        public void Dispose()
        {
            lock (provider._lock)
            {
                Disposed = true;
                DueTicks = null;
                provider._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class ImmediateUiDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();

    public Task InvokeAsync(Action action)
    {
        action();
        return Task.CompletedTask;
    }
}
