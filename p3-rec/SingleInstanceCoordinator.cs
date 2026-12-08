using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace p3_rec;

public interface ISingleInstanceActivator
{
    event Action? ActivationRequested;
    void StartListening();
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
    internal static readonly TimeSpan TakeOverWait = TimeSpan.FromSeconds(3);
    private const int MaxConsecutiveListenerErrors = 10;
    private static readonly TimeSpan ClientReadTimeout = TimeSpan.FromMilliseconds(500);

    private readonly Lock _listenerLock = new();
    private readonly CancellationTokenSource _listenCts = new();
    private Task? _listenTask;
    private int _disposed;

    private protected SingleInstanceCoordinator(IRecorderDiagnostics diagnostics)
    {
        Diagnostics = diagnostics;
    }

    public event Action? ActivationRequested;

    private protected IRecorderDiagnostics Diagnostics { get; }

    /// <summary>Acquires the per-user instance for this platform, or activates the running one.</summary>
    public static SingleInstanceResult Acquire(IRecorderDiagnostics? diagnostics = null)
    {
        diagnostics ??= NullRecorderDiagnostics.Instance;
        return OperatingSystem.IsWindows()
            ? WindowsSingleInstance.Acquire(baseName: null, diagnostics)
            : UnixSingleInstance.Acquire(UnixSingleInstance.ResolvePrivateDirectory(), diagnostics);
    }

    public void StartListening()
    {
        lock (_listenerLock)
        {
            if (_listenTask is not null || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _listenTask = StartListenerCore(_listenCts.Token);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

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

        ReleaseOwnership();
        _listenCts.Dispose();
    }

    /// <summary>Starts the activation listener; returns its task, or null when it could not be bound.</summary>
    private protected abstract Task? StartListenerCore(CancellationToken cancellationToken);

    /// <summary>Unblocks a pending accept/wait so the listener loop can finish.</summary>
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

/// <summary>Linux: flock on a 0600 file in a 0700 user-private directory; activation over a Unix socket there.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class UnixSingleInstance : SingleInstanceCoordinator
{
    private const int Ewouldblock = 11;
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(200);

    private readonly FileStream _lockStream;
    private readonly string _socketPath;
    private Socket? _listener;

    private UnixSingleInstance(FileStream lockStream, string socketPath, IRecorderDiagnostics diagnostics)
        : base(diagnostics)
    {
        _lockStream = lockStream;
        _socketPath = socketPath;
    }

    /// <summary>
    /// Takes the lock in <paramref name="privateDirectory"/>. Disk/permission failures propagate (they are
    /// not "another instance"); only real lock contention leads to activation or take-over.
    /// </summary>
    public static SingleInstanceResult Acquire(
        string privateDirectory,
        IRecorderDiagnostics? diagnostics = null,
        TimeSpan? takeOverWait = null)
    {
        diagnostics ??= NullRecorderDiagnostics.Instance;
        UserPrivatePaths.EnsurePrivateDirectory(privateDirectory);

        string lockPath = Path.Combine(privateDirectory, "instance.lock");
        string socketPath = Path.Combine(privateDirectory, "activate.sock");
        if (Directory.Exists(lockPath) || new FileInfo(lockPath).LinkTarget is not null)
        {
            throw new UnauthorizedAccessException("Single-instance lock path must be a regular file.");
        }

        if (TryLock(lockPath) is FileStream acquired)
        {
            diagnostics.Info("Acquired single-instance lock.");
            return new(SingleInstanceOutcome.Acquired, new UnixSingleInstance(acquired, socketPath, diagnostics));
        }

        if (TrySignal(socketPath))
        {
            diagnostics.Info("FairPlay is already running; asked it to show its window.");
            return new(SingleInstanceOutcome.ActivatedExisting, null);
        }

        // The running instance did not answer: it may be finishing its exit. Wait briefly to take over.
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < (takeOverWait ?? TakeOverWait))
        {
            Thread.Sleep(RetryInterval);
            if (TryLock(lockPath) is FileStream later)
            {
                diagnostics.Warn("Previous instance did not answer and then exited; took over the instance lock.");
                return new(SingleInstanceOutcome.Acquired, new UnixSingleInstance(later, socketPath, diagnostics));
            }
        }

        diagnostics.Error("Another FairPlay instance holds the lock but does not respond.");
        return new(SingleInstanceOutcome.ExistingUnresponsive, null);
    }

    internal static string ResolvePrivateDirectory(
        Func<string, string?>? getEnv = null,
        Func<string, bool>? dirExists = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        dirExists ??= Directory.Exists;

        string? xdgRuntime = getEnv("XDG_RUNTIME_DIR");
        if (UserPrivatePaths.IsSafeUnixBaseDirectory(xdgRuntime))
        {
            string normalized = UserPrivatePaths.NormalizeUnixPath(xdgRuntime!);
            if (dirExists(normalized))
            {
                return normalized + "/p3-rec";
            }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (UserPrivatePaths.IsSafeUnixBaseDirectory(localAppData))
        {
            return UserPrivatePaths.NormalizeUnixPath(localAppData) + "/p3-rec";
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (UserPrivatePaths.IsSafeUnixBaseDirectory(home))
        {
            return UserPrivatePaths.NormalizeUnixPath(home) + "/.local/share/p3-rec";
        }

        throw new UnauthorizedAccessException("Unable to determine a user-private directory for single-instance locking.");
    }

    /// <summary>True only for "another process holds the lock" (EWOULDBLOCK), not for ENOSPC/EIO/ESTALE etc.</summary>
    internal static bool IsLockContention(IOException ex) => ex.HResult == Ewouldblock;

    private protected override Task? StartListenerCore(CancellationToken cancellationToken)
    {
        try
        {
            DeleteSocketFile(_socketPath);
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                socket.Bind(new UnixDomainSocketEndPoint(_socketPath));
                File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                socket.Listen(4);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            _listener = socket;
            return Task.Run(() => RunListenerLoopAsync(
                async ct => new NetworkStream(await socket.AcceptAsync(ct).ConfigureAwait(false), ownsSocket: true),
                "Unix activation listener",
                cancellationToken));
        }
        catch (Exception ex)
        {
            Diagnostics.Warn($"Unable to bind single-instance activation socket ({ex.GetType().Name}).");
            return null;
        }
    }

    private protected override void StopListenerCore()
    {
        try
        {
            Interlocked.Exchange(ref _listener, null)?.Dispose();
        }
        catch
        {
            // Ignore socket dispose errors.
        }
    }

    private protected override void ReleaseOwnership()
    {
        DeleteSocketFile(_socketPath);
        _lockStream.Dispose();
    }

    private static FileStream? TryLock(string lockPath)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        };

        try
        {
            return new FileStream(lockPath, options);
        }
        catch (IOException ex) when (IsLockContention(ex))
        {
            return null;
        }
    }

    private static bool TrySignal(string socketPath)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token).AsTask().GetAwaiter().GetResult();
                socket.Send(Encoding.UTF8.GetBytes(ActivatePayload));
                return true;
            }
            catch
            {
                Thread.Sleep(50);
            }
        }

        return false;
    }

    private static void DeleteSocketFile(string socketPath)
    {
        try
        {
            if (File.Exists(socketPath) || new FileInfo(socketPath).LinkTarget is not null)
            {
                File.Delete(socketPath);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }
}

/// <summary>
/// Windows: a session-local mutex; activation over a current-user-only named pipe whose name carries a random
/// per-run nonce stored in the user's private LocalAppData, so another user cannot pre-create (squat) the pipe.
/// </summary>
public sealed class WindowsSingleInstance : SingleInstanceCoordinator
{
    private const string DefaultBaseName = "FairPlay-p3-rec-SingleInstance";

    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly string _nonceFile;
    private NamedPipeServerStream? _pendingServer;

    private WindowsSingleInstance(Mutex mutex, string pipeName, string nonceFile, IRecorderDiagnostics diagnostics)
        : base(diagnostics)
    {
        _mutex = mutex;
        _pipeName = pipeName;
        _nonceFile = nonceFile;
    }

    public static SingleInstanceResult Acquire(string? baseName, IRecorderDiagnostics? diagnostics = null, string? stateDirectory = null)
    {
        diagnostics ??= NullRecorderDiagnostics.Instance;
        baseName = string.IsNullOrWhiteSpace(baseName) ? DefaultBaseName : baseName;
        stateDirectory ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "p3-rec");
        UserPrivatePaths.EnsurePrivateDirectory(stateDirectory);
        string nonceFile = Path.Combine(stateDirectory, $"{baseName}.pipe");
        string scopedName = BuildScopedPipeName(baseName, Environment.UserName, Process.GetCurrentProcess().SessionId);

        var mutex = new Mutex(initiallyOwned: false, name: $@"Local\{baseName}");
        if (TryTakeMutex(mutex, TimeSpan.Zero, diagnostics))
        {
            return Acquired(mutex, scopedName, nonceFile, diagnostics);
        }

        if (TrySignal(scopedName, nonceFile))
        {
            mutex.Dispose();
            diagnostics.Info("FairPlay is already running; asked it to show its window.");
            return new(SingleInstanceOutcome.ActivatedExisting, null);
        }

        // Not answering: maybe exiting. Wait briefly for its mutex.
        if (TryTakeMutex(mutex, TakeOverWait, diagnostics))
        {
            diagnostics.Warn("Previous instance did not answer and then exited; took over the instance mutex.");
            return Acquired(mutex, scopedName, nonceFile, diagnostics);
        }

        mutex.Dispose();
        diagnostics.Error("Another FairPlay instance holds the mutex but does not respond.");
        return new(SingleInstanceOutcome.ExistingUnresponsive, null);
    }

    internal static string BuildScopedPipeName(string baseName, string userName, int sessionId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{userName}\0{sessionId}\0{baseName}"));
        string suffix = Convert.ToHexString(hash[..8]).ToLowerInvariant();
        return $"{baseName}-{suffix}-activate";
    }

    internal static string WithNonce(string scopedName, string nonce) => $"{scopedName}-{nonce}";

    private protected override Task? StartListenerCore(CancellationToken cancellationToken) =>
        Task.Run(() => RunListenerLoopAsync(
            async ct =>
            {
                var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                Volatile.Write(ref _pendingServer, server);
                try
                {
                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    return server;
                }
                catch
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            },
            "Windows activation pipe listener",
            cancellationToken));

    private protected override void StopListenerCore()
    {
        try
        {
            Interlocked.Exchange(ref _pendingServer, null)?.Dispose();
        }
        catch
        {
            // Ignore pipe dispose errors.
        }
    }

    private protected override void ReleaseOwnership()
    {
        try
        {
            File.Delete(_nonceFile);
        }
        catch
        {
            // Ignore cleanup errors.
        }

        try
        {
            _mutex.ReleaseMutex();
        }
        catch
        {
            // Ignore if already released.
        }

        _mutex.Dispose();
    }

    private static SingleInstanceResult Acquired(Mutex mutex, string scopedName, string nonceFile, IRecorderDiagnostics diagnostics)
    {
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        File.WriteAllText(nonceFile, nonce);
        diagnostics.Info("Acquired Windows single-instance mutex.");
        return new(
            SingleInstanceOutcome.Acquired,
            new WindowsSingleInstance(mutex, WithNonce(scopedName, nonce), nonceFile, diagnostics));
    }

    private static bool TryTakeMutex(Mutex mutex, TimeSpan timeout, IRecorderDiagnostics diagnostics)
    {
        try
        {
            return mutex.WaitOne(timeout, exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            // Previous owner crashed; ownership is now ours.
            diagnostics.Warn("Recovered abandoned Windows single-instance mutex.");
            return true;
        }
    }

    private static bool TrySignal(string scopedName, string nonceFile)
    {
        try
        {
            string nonce = File.ReadAllText(nonceFile).Trim();
            using var client = new NamedPipeClientStream(
                ".",
                WithNonce(scopedName, nonce),
                PipeDirection.Out,
                PipeOptions.CurrentUserOnly);
            client.Connect(timeout: 500);
            byte[] payload = Encoding.UTF8.GetBytes(ActivatePayload);
            client.Write(payload, 0, payload.Length);
            client.Flush();
            return true;
        }
        catch
        {
            // Nonce not written yet, or the primary instance is starting up or exiting.
            return false;
        }
    }
}
