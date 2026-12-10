namespace p3_rec;

/// <summary>
/// UI-framework-agnostic shell command orchestrator implementing <see cref="IRecorderShellCommands"/>.
/// Centralizes Start, Pause (with modal confirmation), Resume, Retry (with UI-thread ViewModel rebind),
/// and Exit guards so <see cref="App"/> remains a thin Avalonia composition root and shell flows are unit-testable.
/// </summary>
internal sealed class RecorderShellController : IRecorderShellCommands
{
    private readonly IRecorderCommandHost _recorders;
    private readonly MainWindowViewModel _viewModel;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<bool> _isExiting;
    private readonly Func<bool> _hasActiveConfirmationDialog;
    private readonly Func<Task<bool>> _confirmPauseAsync;
    private readonly Func<bool, Task> _requestExitAsync;
    private readonly IRecorderDiagnostics _diagnostics;
    private int _pausing;

    public RecorderShellController(
        IRecorderCommandHost recorders,
        MainWindowViewModel viewModel,
        IUiDispatcher dispatcher,
        Func<bool> isExiting,
        Func<bool> hasActiveConfirmationDialog,
        Func<Task<bool>> confirmPauseAsync,
        Func<bool, Task> requestExitAsync,
        IRecorderDiagnostics? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(recorders);
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(isExiting);
        ArgumentNullException.ThrowIfNull(hasActiveConfirmationDialog);
        ArgumentNullException.ThrowIfNull(confirmPauseAsync);
        ArgumentNullException.ThrowIfNull(requestExitAsync);

        _recorders = recorders;
        _viewModel = viewModel;
        _dispatcher = dispatcher;
        _isExiting = isExiting;
        _hasActiveConfirmationDialog = hasActiveConfirmationDialog;
        _confirmPauseAsync = confirmPauseAsync;
        _requestExitAsync = requestExitAsync;
        _diagnostics = diagnostics ?? NullRecorderDiagnostics.Instance;
    }

    public Task RequestStartAsync()
    {
        if (_isExiting() || _hasActiveConfirmationDialog())
        {
            return Task.CompletedTask;
        }

        _diagnostics.Info("Start recording requested by the student.");
        _recorders.Start();
        return Task.CompletedTask;
    }

    public async Task RequestPauseAsync()
    {
        if (_isExiting() || Interlocked.CompareExchange(ref _pausing, 1, 0) != 0)
        {
            return;
        }

        try
        {
            // _confirmPauseAsync runs on the UI thread and validates CanPause both before showing and after confirmation.
            bool confirmed = await _confirmPauseAsync().ConfigureAwait(false);
            if (!confirmed)
            {
                _diagnostics.Info("Pause cancelled at the confirmation dialog.");
                return;
            }

            if (_isExiting())
            {
                _diagnostics.Info("Pause skipped because application exit started.");
                return;
            }

            _diagnostics.Info("Pause confirmed by the student.");
            await _recorders.PauseAsync().ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _pausing, 0);
        }
    }

    public async Task RequestResumeAsync()
    {
        if (_isExiting() || _hasActiveConfirmationDialog())
        {
            return;
        }

        _diagnostics.Info("Resume recording requested by the student.");
        await _recorders.ResumeAsync().ConfigureAwait(false);
    }

    public async Task RequestRetryAsync()
    {
        if (_isExiting() || _hasActiveConfirmationDialog())
        {
            return;
        }

        _diagnostics.Info("Retry requested by the student.");
        if (!await _recorders.RetryAsync(next =>
            {
                if (_isExiting())
                {
                    return Task.CompletedTask;
                }

                return _dispatcher.InvokeAsync(() =>
                {
                    if (!_isExiting())
                    {
                        _viewModel.ReplaceRecorder(next);
                    }
                });
            }).ConfigureAwait(false))
        {
            _diagnostics.Info("Retry ignored (already retrying or exiting).");
        }
    }

    public Task RequestExitAsync(bool requireConfirmation) => _requestExitAsync(requireConfirmation);
}
