using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;

namespace p3_rec;

/// <summary>Linux: flock on a 0600 file in a 0700 user-private directory; activation over a Unix socket there.</summary>
[UnsupportedOSPlatform("windows")]
public sealed class UnixSingleInstance : SingleInstanceCoordinator
{
    // EWOULDBLOCK / EAGAIN is 11 on Linux and 35 on macOS/BSD.
    private static int Ewouldblock => OperatingSystem.IsMacOS() ? 35 : 11;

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

        return AcquireWithTakeOver(
            tryAcquire: _ => TryLock(lockPath) is FileStream stream
                ? new UnixSingleInstance(stream, socketPath, diagnostics)
                : null,
            trySignal: () => TrySignal(socketPath),
            waitBudget: takeOverWait ?? TakeOverWait,
            diagnostics: diagnostics,
            sleep: Thread.Sleep);
    }

    internal static string ResolvePrivateDirectory(
        Func<string, string?>? getEnv = null,
        Func<string, bool>? dirExists = null,
        Func<Environment.SpecialFolder, string>? getSpecialFolder = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        dirExists ??= Directory.Exists;
        getSpecialFolder ??= Environment.GetFolderPath;

        string? xdgRuntime = getEnv("XDG_RUNTIME_DIR");
        if (UserPrivatePaths.IsSafeUnixBaseDirectory(xdgRuntime))
        {
            string normalized = UserPrivatePaths.NormalizeUnixPath(xdgRuntime!);
            if (dirExists(normalized))
            {
                return normalized + "/p3-rec";
            }
        }

        string localAppData = getSpecialFolder(Environment.SpecialFolder.LocalApplicationData);
        if (UserPrivatePaths.IsSafeUnixBaseDirectory(localAppData))
        {
            return UserPrivatePaths.NormalizeUnixPath(localAppData) + "/p3-rec";
        }

        string home = getSpecialFolder(Environment.SpecialFolder.UserProfile);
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
            TryDeleteFile(_socketPath);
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

        // Remove the socket immediately so second launches wait for take-over instead of connecting to a dying listener.
        TryDeleteFile(_socketPath);
    }

    private protected override void ReleaseOwnership()
    {
        TryDeleteFile(_socketPath);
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
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
                socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token).AsTask().GetAwaiter().GetResult();
                socket.Send(Encoding.UTF8.GetBytes(ActivatePayload));
                return true;
            }
            catch
            {
                if (attempt == 0)
                {
                    Thread.Sleep(50);
                }
            }
        }

        return false;
    }
}
