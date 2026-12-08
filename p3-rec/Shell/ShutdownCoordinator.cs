namespace p3_rec;

/// <summary>The UI side of exiting, implemented by the application shell (marshals to the UI thread itself).</summary>
internal interface IExitUi
{
    /// <summary>True when exiting now needs the student's confirmation (active recording, startup, or Error).</summary>
    bool RequiresExitConfirmation { get; }

    Task<bool> ConfirmExitAsync();

    /// <summary>Stop reacting to input/signals and show the stopping state.</summary>
    Task PrepareForExitAsync();

    /// <summary>Release UI resources and end the application.</summary>
    Task CompleteExitAsync();

    /// <summary>Synchronous variant of <see cref="PrepareForExitAsync"/> for OS/session shutdown (already on UI thread).</summary>
    void PrepareForOsShutdown();

    /// <summary>Synchronous resource release for OS/session shutdown (already on UI thread).</summary>
    void ReleaseUi();
}

/// <summary>
/// Runs the exit sequence exactly once, whether it starts from the user (Stop &amp; Exit, tray, signal)
/// or from the OS/session ending: confirm → prepare UI → stop recorders (bounded) → finish UI.
/// </summary>
internal sealed class ShutdownCoordinator
{
    private readonly RecorderHost _recorders;
    private readonly IExitUi _ui;
    private readonly TimeSpan _maxTeardownWait;
    private readonly IRecorderDiagnostics _diagnostics;
    private int _exiting;
    private int _selfShutdownInitiated;

    public ShutdownCoordinator(
        RecorderHost recorders,
        IExitUi ui,
        TimeSpan maxTeardownWait,
        IRecorderDiagnostics? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(recorders);
        ArgumentNullException.ThrowIfNull(ui);
        _recorders = recorders;
        _ui = ui;
        _maxTeardownWait = maxTeardownWait;
        _diagnostics = diagnostics ?? NullRecorderDiagnostics.Instance;
    }

    public bool IsExiting => Volatile.Read(ref _exiting) != 0;

    public async Task RequestExitAsync(bool requireConfirmation)
    {
        if (IsExiting)
        {
            return;
        }

        if (requireConfirmation && _ui.RequiresExitConfirmation && !await _ui.ConfirmExitAsync())
        {
            _diagnostics.Info("Exit cancelled at the confirmation dialog.");
            return;
        }

        if (Interlocked.Exchange(ref _exiting, 1) != 0)
        {
            return;
        }

        _diagnostics.Info($"Exit requested{(requireConfirmation ? " by the student" : string.Empty)}; stopping recording.");
        _recorders.BeginShutdown();
        await IgnoreErrorsAsync(_ui.PrepareForExitAsync());

        try
        {
            await _recorders.ShutdownAsync().WaitAsync(_maxTeardownWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _diagnostics.Warn($"Recording teardown exceeded {_maxTeardownWait.TotalSeconds:0}s; exiting anyway.");
        }
        catch (Exception ex)
        {
            // Always finish UI shutdown even if recorder cleanup throws.
            _diagnostics.Error("Recording teardown failed during exit.", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _selfShutdownInitiated, 1);
            await IgnoreErrorsAsync(_ui.CompleteExitAsync());
        }
    }

    /// <summary>Handles the OS/session ending. Blocks up to the teardown limit to flush the recording.</summary>
    public void HandleOsShutdownRequested()
    {
        if (Volatile.Read(ref _selfShutdownInitiated) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _exiting, 1);
        _diagnostics.Info("OS/session shutdown requested; saving the recording.");
        _recorders.BeginShutdown();
        _ui.PrepareForOsShutdown();

        try
        {
            if (!Task.Run(_recorders.ShutdownAsync).Wait(_maxTeardownWait))
            {
                _diagnostics.Warn("Recording teardown did not finish before OS shutdown continued.");
            }
        }
        catch (Exception ex)
        {
            // Best-effort flush during OS shutdown.
            _diagnostics.Error("Recording teardown failed during OS shutdown.", ex);
        }

        _ui.ReleaseUi();
    }

    private static async Task IgnoreErrorsAsync(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
            // UI may already be shutting down.
        }
    }
}
