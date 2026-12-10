using System.ComponentModel;
using System.Diagnostics;

namespace p3_rec;

internal sealed class SystemFFmpegProcess : IFFmpegProcess
{
    private const int MaxErrorLineLength = 512;
    private const int ReturnedErrorLineCount = 5;

    private readonly Process _process;
    private readonly Queue<string> _errorLines = new();
    private readonly Lock _errorLock = new();
    private readonly int _maxBufferedErrorLines;
    private readonly TaskCompletionSource _stderrCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public Stream StandardOutput => _process.StandardOutput.BaseStream;

    public bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or Win32Exception)
            {
                return true;
            }
        }
    }

    public int ExitCode
    {
        get
        {
            try
            {
                return _process.ExitCode;
            }
            catch
            {
                return -1;
            }
        }
    }

    public event EventHandler? Exited;

    private SystemFFmpegProcess(Process process, int maxBufferedErrorLines)
    {
        _process = process;
        _maxBufferedErrorLines = maxBufferedErrorLines;
    }

    public static SystemFFmpegProcess StartNew(ProcessStartInfo startInfo, int maxBufferedErrorLines)
    {
        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        var wrapper = new SystemFFmpegProcess(process, maxBufferedErrorLines);

        // Attach Exited and ErrorDataReceived BEFORE Start() so fast exits are never missed.
        process.Exited += wrapper.OnProcessExited;
        process.ErrorDataReceived += wrapper.OnErrorDataReceived;

        bool started = false;
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start ffmpeg.");
            }

            started = true;
            process.BeginErrorReadLine();
            return wrapper;
        }
        catch
        {
            process.Exited -= wrapper.OnProcessExited;
            process.ErrorDataReceived -= wrapper.OnErrorDataReceived;

            if (started)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Ignore kill errors during startup failure cleanup.
                }
            }

            process.Dispose();
            throw;
        }
    }

    public void SendQuit()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.StandardInput.Write('q');
                _process.StandardInput.Flush();
                _process.StandardInput.Close();
            }
        }
        catch
        {
            // Process may already be exiting or stdin closed.
        }
    }

    public async Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (HasExited)
        {
            return true;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            await _process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return HasExited;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            return true;
        }
    }

    public void KillTree()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore if already exited or disposed.
        }
    }

    public async Task<string?> GetLastErrorAsync(TimeSpan waitTimeout, CancellationToken cancellationToken = default)
    {
        try
        {
            await _stderrCompleted.Task.WaitAsync(waitTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Return whatever stderr lines were captured so far.
        }

        lock (_errorLock)
        {
            return FormatRecentErrors(_errorLines);
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _process.Exited -= OnProcessExited;
        _process.ErrorDataReceived -= OnErrorDataReceived;
        _stderrCompleted.TrySetResult();
        _process.Dispose();
        return ValueTask.CompletedTask;
    }

    internal static string TruncateErrorLine(string line)
    {
        string trimmed = line.Trim();
        return trimmed.Length <= MaxErrorLineLength
            ? trimmed
            : trimmed[..MaxErrorLineLength] + "...";
    }

    internal static string? FormatRecentErrors(IEnumerable<string> lines)
    {
        string[] recent = lines.TakeLast(ReturnedErrorLineCount).ToArray();
        return recent.Length == 0 ? null : string.Join(Environment.NewLine, recent);
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        Exited?.Invoke(this, e);
    }

    private void OnErrorDataReceived(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is null)
        {
            _stderrCompleted.TrySetResult();
            return;
        }

        if (string.IsNullOrWhiteSpace(e.Data))
        {
            return;
        }

        string line = TruncateErrorLine(e.Data);
        lock (_errorLock)
        {
            if (_errorLines.Count >= _maxBufferedErrorLines)
            {
                _errorLines.Dequeue();
            }

            _errorLines.Enqueue(line);
        }
    }
}
