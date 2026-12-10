namespace p3_rec;

/// <summary>Shared fire-and-forget task observation and deferred resource disposal helpers.</summary>
internal static class AsyncCleanup
{
    /// <summary>Marks a background task's exception as observed so it never surfaces as unobserved.</summary>
    public static void ObserveFault(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>Observes any fault on <paramref name="task"/> and disposes <paramref name="resource"/> once the task completes.</summary>
    public static void ObserveFaultAndDispose(Task task, IDisposable resource) =>
        _ = task.ContinueWith(
            static (t, state) =>
            {
                _ = t.Exception;
                try
                {
                    ((IDisposable)state!).Dispose();
                }
                catch
                {
                    // Ignore late disposal errors.
                }
            },
            resource,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
