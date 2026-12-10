using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace p3_rec;

/// <summary>
/// Windows: a session- and user-scoped mutex; activation over a current-user-only named pipe whose name carries
/// a random per-run nonce stored in the user's private LocalAppData, so another user cannot squat the pipe.
/// </summary>
public sealed class WindowsSingleInstance : SingleInstanceCoordinator
{
    private const string DefaultBaseName = "FairPlay-p3-rec-SingleInstance";
    private const int NonceHexLength = 32;

    // Win32 mutexes are re-entrant on the thread that already holds them; track active in-process owners
    // so a same-thread Acquire reports contention instead of silently double-acquiring the mutex.
    private static readonly Lock ActiveMutexLock = new();
    private static readonly Dictionary<string, int> ActiveMutexOwnerThreads = new(StringComparer.OrdinalIgnoreCase);

    private readonly Mutex _mutex;
    private readonly string _mutexName;
    private readonly string _pipeName;
    private readonly string _nonceFile;
    private NamedPipeServerStream? _pendingServer;

    private WindowsSingleInstance(
        Mutex mutex,
        string mutexName,
        string pipeName,
        string nonceFile,
        IRecorderDiagnostics diagnostics)
        : base(diagnostics)
    {
        _mutex = mutex;
        _mutexName = mutexName;
        _pipeName = pipeName;
        _nonceFile = nonceFile;
    }

    [SupportedOSPlatform("windows")]
    public static SingleInstanceResult Acquire(
        string? baseName,
        IRecorderDiagnostics? diagnostics = null,
        string? stateDirectory = null,
        TimeSpan? takeOverWait = null)
    {
        diagnostics ??= NullRecorderDiagnostics.Instance;
        baseName = string.IsNullOrWhiteSpace(baseName) ? DefaultBaseName : baseName;
        stateDirectory ??= ResolveStateDirectory();
        UserPrivatePaths.EnsurePrivateDirectory(stateDirectory);

        string nonceFile = Path.Combine(stateDirectory, $"{baseName}.pipe");
        int sessionId;
        using (Process current = Process.GetCurrentProcess())
        {
            sessionId = current.SessionId;
        }

        string userName = Environment.UserName;
        string scopedName = BuildScopedPipeName(baseName, userName, sessionId);
        string mutexName = BuildScopedMutexName(baseName, userName);

        var mutex = new Mutex(initiallyOwned: false, name: mutexName);
        SingleInstanceResult result;
        try
        {
            result = AcquireWithTakeOver(
                tryAcquire: timeout => TryTakeMutex(mutex, mutexName, timeout, diagnostics)
                    ? CreateOwnedInstance(mutex, mutexName, scopedName, nonceFile, diagnostics)
                    : null,
                trySignal: () => TrySignal(scopedName, nonceFile),
                waitBudget: takeOverWait ?? TakeOverWait,
                diagnostics: diagnostics);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }

        if (result.Outcome != SingleInstanceOutcome.Acquired)
        {
            mutex.Dispose();
        }

        return result;
    }

    internal static string BuildScopedMutexName(string baseName, string userName)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{userName}\0{baseName}"));
        string suffix = Convert.ToHexString(hash[..8]).ToLowerInvariant();
        return $@"Local\{baseName}-{suffix}";
    }

    internal static string BuildScopedPipeName(string baseName, string userName, int sessionId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{userName}\0{sessionId}\0{baseName}"));
        string suffix = Convert.ToHexString(hash[..8]).ToLowerInvariant();
        return $"{baseName}-{suffix}-activate";
    }

    internal static string WithNonce(string scopedName, string nonce) => $"{scopedName}-{nonce}";

    internal static bool IsValidNonce(string nonce) =>
        nonce.Length == NonceHexLength && nonce.All(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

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
        TryDeleteFile(_nonceFile);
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
        TryDeleteFile(_nonceFile);

        try
        {
            _mutex.ReleaseMutex();
        }
        catch
        {
            // Ignore if already released.
        }
        finally
        {
            lock (ActiveMutexLock)
            {
                ActiveMutexOwnerThreads.Remove(_mutexName);
            }
        }

        _mutex.Dispose();
    }

    private static string ResolveStateDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData) || !Path.IsPathRooted(localAppData))
        {
            throw new UnauthorizedAccessException("Unable to determine LocalApplicationData for single-instance state.");
        }

        return Path.Combine(localAppData, "p3-rec");
    }

    private static WindowsSingleInstance CreateOwnedInstance(
        Mutex mutex,
        string mutexName,
        string scopedName,
        string nonceFile,
        IRecorderDiagnostics diagnostics)
    {
        try
        {
            if (Directory.Exists(nonceFile) || new FileInfo(nonceFile).LinkTarget is not null)
            {
                throw new UnauthorizedAccessException("Single-instance pipe nonce path must be a regular file.");
            }

            string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            File.WriteAllText(nonceFile, nonce);
            lock (ActiveMutexLock)
            {
                ActiveMutexOwnerThreads[mutexName] = Environment.CurrentManagedThreadId;
            }

            return new WindowsSingleInstance(mutex, mutexName, WithNonce(scopedName, nonce), nonceFile, diagnostics);
        }
        catch
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch
            {
                // Ignore release errors during cleanup.
            }

            mutex.Dispose();
            throw;
        }
    }

    private static bool TryTakeMutex(Mutex mutex, string mutexName, TimeSpan timeout, IRecorderDiagnostics diagnostics)
    {
        int currentThreadId = Environment.CurrentManagedThreadId;
        lock (ActiveMutexLock)
        {
            if (ActiveMutexOwnerThreads.TryGetValue(mutexName, out int ownerThreadId) && ownerThreadId == currentThreadId)
            {
                return false;
            }
        }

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
            if (new FileInfo(nonceFile).LinkTarget is not null)
            {
                return false;
            }

            string nonce = File.ReadAllText(nonceFile).Trim();
            if (!IsValidNonce(nonce))
            {
                return false;
            }

            using var client = new NamedPipeClientStream(
                ".",
                WithNonce(scopedName, nonce),
                PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
            client.ConnectAsync(cts.Token).GetAwaiter().GetResult();
            byte[] payload = Encoding.UTF8.GetBytes(ActivatePayload);
            // Do not call Flush(): Win32 FlushFileBuffers blocks indefinitely if the peer froze before reading.
            client.WriteAsync(payload, cts.Token).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch
        {
            // Nonce not written yet, or the primary instance is starting up or exiting.
            return false;
        }
    }
}
