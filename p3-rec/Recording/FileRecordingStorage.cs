namespace p3_rec;

public sealed class FileRecordingStorage : IRecordingStorage
{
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
        _symlinkStopRoots = (allowedRootPrefixes ?? [])
            .Where(static prefix => !string.IsNullOrWhiteSpace(prefix))
            .Select(static prefix => prefix!.TrimEnd('/', '\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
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

                FileAttributes attributes = File.GetAttributes(fullPath);
                if (attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    attributes.HasFlag(FileAttributes.Directory) ||
                    attributes.HasFlag(FileAttributes.Device) ||
                    new FileInfo(fullPath).LinkTarget is not null)
                {
                    throw new RecordingStorageException("Recording storage path is not a regular file.");
                }

                // FileShare.Read permits live readers while blocking concurrent local writes on Windows/SMB
                // (note: locking on Linux is advisory). WriteThrough (O_SYNC / FILE_FLAG_WRITE_THROUGH) makes a
                // dead server block or fail the write instead of silently filling the client cache.
                FileOptions fileOptions = FileOptions.Asynchronous | (_writeThrough ? FileOptions.WriteThrough : FileOptions.None);
                var stream = new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Write,
                    FileShare.Read,
                    bufferSize: _bufferSize,
                    fileOptions);

                // Never overwrite footage already in the file (e.g. the server hands out the same path twice):
                // MPEG-TS segments concatenate, so appending keeps both.
                try
                {
                    stream.Seek(0, SeekOrigin.End);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }

                return stream;
            }
            catch (RecordingStorageException)
            {
                throw;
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

    private void EnsureNoSymlinkInChain(string fullPath)
    {
        string? dir = Path.GetDirectoryName(fullPath);
        string? root = Path.GetPathRoot(fullPath);

        while (!string.IsNullOrEmpty(dir) &&
               !string.Equals(dir, root, StringComparison.OrdinalIgnoreCase))
        {
            string normalizedDir = dir.TrimEnd('/', '\\');
            // Stop at the configured share mount prefix so legitimate symlink/autofs mounts (e.g., /home2/samba) are not rejected.
            if (_symlinkStopRoots.Contains(normalizedDir, StringComparer.OrdinalIgnoreCase))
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
