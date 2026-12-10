namespace p3_rec;

/// <summary>Closing streams that may sit on a hung network share without ever blocking the caller.</summary>
internal static class StreamTeardown
{
    /// <summary>Flushes (optionally) and disposes a stream on the thread pool with bounded waits.</summary>
    public static async Task DisposeAsync(
        Stream output,
        bool flushFirst,
        TimeSpan flushDisposeTimeout,
        TimeProvider timeProvider,
        IRecorderDiagnostics diagnostics)
    {
        if (flushFirst)
        {
            var flushCts = new CancellationTokenSource(flushDisposeTimeout, timeProvider);
            CancellationToken flushToken = flushCts.Token;
            // Thread pool + bounded wait: a flush on a hung share can block synchronously.
            Task flushTask = Task.Run(() => output.FlushAsync(flushToken), CancellationToken.None);
            AsyncCleanup.ObserveFaultAndDispose(flushTask, flushCts);
            try
            {
                await flushTask.WaitAsync(flushDisposeTimeout, timeProvider).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                diagnostics.Warn($"Flush timed out or failed during teardown ({ex.GetType().Name}).");
            }
        }

        Task disposeTask = Task.Run(() => output.DisposeAsync().AsTask(), CancellationToken.None);
        AsyncCleanup.ObserveFault(disposeTask);
        try
        {
            await disposeTask.WaitAsync(flushDisposeTimeout, timeProvider).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            diagnostics.Warn($"Stream dispose timed out or failed during teardown ({ex.GetType().Name}).");
        }
    }
}
