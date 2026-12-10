using Microsoft.Win32.SafeHandles;

namespace p3_rec;

public sealed class FileRecordingStorage : IRecordingStorage
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly int _bufferSize;
    private readonly int _missingFileRetries;
    private readonly TimeSpan _missingFileRetryDelay;
    private readonly TimeProvider _timeProvider;
    private readonly string[] _symlinkStopRoots;
    private readonly bool _writeThrough;

    public FileRecordingStorage(
        int bufferSize = 16 * 1024,
        int missingFileRetries = 2,
        TimeSpan? missingFileRetryDelay = null,
        TimeProvider? timeProvider = null,
        IEnumerable<string?>? allowedRootPrefixes = null,
        bool writeThrough = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bufferSize);
        ArgumentOutOfRangeException.ThrowIfNegative(missingFileRetries);

        _bufferSize = bufferSize;
        _missingFileRetries = missingFileRetries;
        _missingFileRetryDelay = missingFileRetryDelay ?? TimeSpan.FromMilliseconds(100);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _writeThrough = writeThrough;
        // Every allowed share prefix (e.g. both \\nonus\ and \\nonus.mini.pw.edu.pl\) is a stop root for the symlink walk.
        // Preserve "/" as "/" rather than trimming it to "".
        _symlinkStopRoots = (allowedRootPrefixes ?? [])
            .Where(static prefix => !string.IsNullOrWhiteSpace(prefix))
            .Select(static prefix =>
            {
                string trimmed = prefix!.TrimEnd('/', '\\');
                return trimmed.Length == 0 && prefix.StartsWith('/') ? "/" : trimmed;
            })
            .Where(static prefix => prefix.Length > 0)
            .Distinct(PathComparer)
            .ToArray();
    }

    public async Task<Stream> OpenWriteAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            throw new RecordingStorageException("Recording storage path is invalid.");
        }

        // Defense-in-depth canonical check on the real host OS.
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            throw new RecordingStorageException("Recording storage path is invalid.", ex);
        }

        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                EnsureNoSymlinkInChain(fullPath);

                FileStream stream = OpenRegularFileNoFollow(fullPath);

                // Never overwrite footage already in the file (e.g. the server hands out the same path twice):
                // MPEG-TS segments concatenate, so appending keeps both. Seeking also rejects FIFOs/pipes.
                try
                {
                    stream.Seek(0, SeekOrigin.End);
                }
                catch (Exception ex)
                {
                    stream.Dispose();
                    if (ex is NotSupportedException or IOException)
                    {
                        throw new RecordingStorageException("Recording storage path is not a regular file.", ex);
                    }

                    throw;
                }

                return stream;
            }
            catch (RecordingStorageException)
            {
                throw;
            }
            catch (InvalidOperationException ex)
            {
                throw new RecordingStorageException("Recording storage path is not a regular file.", ex);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Brief cancellable retry to handle CIFS/NFS negative-lookup caching right after server pre-creation.
                if (attempt < _missingFileRetries)
                {
                    if (_missingFileRetryDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(_missingFileRetryDelay, _timeProvider, cancellationToken).ConfigureAwait(false);
                    }
                    continue;
                }

                // Never expose the full path (which includes the secret recording filename) in user-facing messages.
                throw new RecordingStorageException(
                    "Recording storage is not accessible. Check that the network share is mounted.",
                    ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new RecordingStorageException(
                    "Permission denied when opening recording storage. Check network share access.",
                    ex);
            }
            catch (IOException ex)
            {
                throw new RecordingStorageException(
                    "Failed to open recording storage. Check that the network share is accessible.",
                    ex);
            }
        }
    }

    private FileStream OpenRegularFileNoFollow(string fullPath)
    {
        if (OperatingSystem.IsWindows())
        {
            // Atomic FILE_FLAG_OPEN_REPARSE_POINT + handle attribute verification eliminates leaf symlink TOCTOU.
            SafeFileHandle handle = Win32.OpenRegularFileForWriteNoFollow(fullPath, _writeThrough);
            try
            {
                return new FileStream(handle, FileAccess.Write, _bufferSize, isAsync: true);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        if (OperatingSystem.IsLinux())
        {
            // Atomic openat(..., O_NOFOLLOW) directory walk + leaf O_NOFOLLOW + statx(S_IFREG) validation on the open fd
            // eliminates both intermediate-directory and leaf symlink TOCTOU, FIFOs, and device nodes.
            SafeFileHandle handle = Posix.OpenRegularFileForWriteNoFollow(
                fullPath,
                _writeThrough,
                FindSymlinkStopRoot(fullPath));
            try
            {
                return new FileStream(handle, FileAccess.Write, _bufferSize, isAsync: false);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        // macOS/other fallback (non-production dev): pre-check attributes and open standard FileStream.
        FileAttributes fallbackAttrs = File.GetAttributes(fullPath);
        if (fallbackAttrs.HasFlag(FileAttributes.ReparsePoint) ||
            fallbackAttrs.HasFlag(FileAttributes.Directory) ||
            fallbackAttrs.HasFlag(FileAttributes.Device) ||
            new FileInfo(fullPath).LinkTarget is not null)
        {
            throw new RecordingStorageException("Recording storage path is not a regular file.");
        }

        FileOptions fileOptions = FileOptions.Asynchronous | (_writeThrough ? FileOptions.WriteThrough : FileOptions.None);
        return new FileStream(fullPath, FileMode.Open, FileAccess.Write, FileShare.Read, _bufferSize, fileOptions);
    }

    private string? FindSymlinkStopRoot(string fullPath)
    {
        string? best = null;
        foreach (string stopRoot in _symlinkStopRoots)
        {
            bool matches = stopRoot == "/"
                ? fullPath.StartsWith('/')
                : fullPath.StartsWith(stopRoot + "/", StringComparison.Ordinal);
            if (matches && (best is null || stopRoot.Length > best.Length))
            {
                best = stopRoot;
            }
        }

        return best ?? Path.GetPathRoot(fullPath);
    }

    private void EnsureNoSymlinkInChain(string fullPath)
    {
        string? dir = Path.GetDirectoryName(fullPath);
        string? root = Path.GetPathRoot(fullPath);

        while (!string.IsNullOrEmpty(dir) &&
               !PathComparer.Equals(dir, root))
        {
            string normalizedDir = dir.TrimEnd('/', '\\');
            // Stop at the configured share mount prefix so legitimate symlink/autofs mounts (e.g., /home2/samba) are not rejected.
            if (_symlinkStopRoots.Contains(normalizedDir, PathComparer))
            {
                break;
            }

            var info = new DirectoryInfo(dir);
            if (info.Exists &&
                (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null))
            {
                throw new RecordingStorageException("Recording storage directory contains an unsupported symlink.");
            }

            string? parent = Path.GetDirectoryName(dir);
            if (string.Equals(parent, dir, StringComparison.Ordinal))
            {
                break;
            }
            dir = parent;
        }
    }
}
