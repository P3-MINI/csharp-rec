namespace p3_rec;

/// <summary>Closing streams that may sit on a hung network share without ever blocking the caller.</summary>
internal static class StreamTeardown
{
    /// <summary>Flushes (optionally) and disposes a stream on the thread pool with bounded waits.</summary>
    public static async Task DisposeAsync(
        Stream output,
        bool flushFirst,
        RecorderOptions options,
        TimeProvider timeProvider,
        IRecorderDiagnostics diagnostics)
    {
        if (flushFirst)
        {
            using var flushCts = new CancellationTokenSource(options.FlushDisposeTimeout, timeProvider);
            // Thread pool + bounded wait: a flush on a hung share can block synchronously.
            Task flushTask = Task.Run(() => output.FlushAsync(flushCts.Token), CancellationToken.None);
            ObserveFault(flushTask);
            try
            {
                await flushTask.WaitAsync(options.FlushDisposeTimeout, timeProvider).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                diagnostics.Warn($"Flush timed out or failed during teardown ({ex.GetType().Name}).");
            }
        }

        Task disposeTask = Task.Run(() => output.DisposeAsync().AsTask(), CancellationToken.None);
        ObserveFault(disposeTask);
        try
        {
            await disposeTask.WaitAsync(options.FlushDisposeTimeout, timeProvider).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            diagnostics.Warn($"Stream dispose timed out or failed during teardown ({ex.GetType().Name}).");
        }
    }

    /// <summary>Marks a fire-and-forget task's exception as observed so it never surfaces as unobserved.</summary>
    public static void ObserveFault(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
