using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace p3_rec;

public sealed class NullRecorderDiagnostics : IRecorderDiagnostics
{
    public static NullRecorderDiagnostics Instance { get; } = new();

    public string? LogFilePath => null;
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message, Exception? exception = null) { }
}

/// <summary>
/// Lightweight, sanitized rotating diagnostic log written to a user-private folder in the temp directory
/// (0700 dir / 0600 file on Unix) so lab TAs can diagnose issues without ever logging secret paths.
/// </summary>
public sealed class FileRecorderDiagnostics : IRecorderDiagnostics
{
    private const long DefaultMaxLogBytes = 256 * 1024;
    private readonly string _logFilePath;
    private readonly long _maxLogBytes;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _writeLock = new();

    public FileRecorderDiagnostics(
        string logFilePath,
        long maxLogBytes = DefaultMaxLogBytes,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logFilePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLogBytes);

        _logFilePath = logFilePath;
        _maxLogBytes = maxLogBytes;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string? LogFilePath => _logFilePath;

    /// <summary>
    /// Log file in a per-user folder under the system temp directory (see
    /// <see cref="UserPrivatePaths.ResolveTempLogDirectory"/>); mock runs get their own file.
    /// </summary>
    public static IRecorderDiagnostics CreateDefault(bool mock = false)
    {
        string? dir = UserPrivatePaths.ResolveTempLogDirectory();
        return dir is null
            ? NullRecorderDiagnostics.Instance
            : new FileRecorderDiagnostics(Path.Combine(dir, mock ? "p3-rec-mock.log" : "p3-rec.log"));
    }

    public void Info(string message) => Write("INFO", message, null);
    public void Warn(string message) => Write("WARN", message, null);
    public void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private void Write(string level, string message, Exception? exception)
    {
        string timestamp = _timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        string line = exception is null
            ? $"{timestamp} [{level}] {message}"
            : $"{timestamp} [{level}] {message} ({Describe(exception)})";

        Trace.WriteLine(line);

        lock (_writeLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_logFilePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    UserPrivatePaths.EnsurePrivateDirectory(dir);
                }

                if (IsSymlink(_logFilePath))
                {
                    return;
                }

                if (File.Exists(_logFilePath) && new FileInfo(_logFilePath).Length >= _maxLogBytes)
                {
                    string rotated = _logFilePath + ".old";
                    if (!IsSymlink(rotated))
                    {
                        File.Move(_logFilePath, rotated, overwrite: true);
                    }
                }

                var options = new FileStreamOptions
                {
                    Mode = FileMode.Append,
                    Access = FileAccess.Write,
                    Share = FileShare.Read
                };

                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                using var stream = new FileStream(_logFilePath, options);
                byte[] bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
                stream.Write(bytes, 0, bytes.Length);
            }
            catch
            {
                // Logging must never crash the recorder.
            }
        }
    }

    /// <summary>
    /// Exception type plus the method that threw it (and of the innermost exception), never the message:
    /// messages can contain the secret recording path. Enough to find the code without exposing data.
    /// </summary>
    internal static string Describe(Exception exception)
    {
        static string Site(Exception ex)
        {
            // First stack frame, e.g. "at p3_rec.Foo.Bar(Int32 x)", without any " in /src/file.cs:line 12" suffix.
            string? frame = ex.StackTrace?
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (frame is null)
            {
                return ex.GetType().Name;
            }

            int fileInfo = frame.IndexOf(" in ", StringComparison.Ordinal);
            string method = (fileInfo >= 0 ? frame[..fileInfo] : frame).Trim();
            if (method.StartsWith("at ", StringComparison.Ordinal))
            {
                method = method[3..];
            }

            int parameters = method.IndexOf('(');
            return $"{ex.GetType().Name} in {(parameters > 0 ? method[..parameters] : method)}";
        }

        Exception inner = exception;
        while (inner.InnerException is not null)
        {
            inner = inner.InnerException;
        }

        return ReferenceEquals(inner, exception) ? Site(exception) : $"{Site(exception)} <- {Site(inner)}";
    }

    private static bool IsSymlink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }
}
