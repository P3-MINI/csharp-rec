using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace p3_rec;

public partial class MainWindow : Window
{
    private enum ConfirmationPurpose
    {
        None,
        Exit,
        Pause
    }

    private readonly MainWindowViewModel _viewModel;
    private readonly IRecorderShellCommands _commands;
    private readonly DispatcherTimer _timer;

    private Window? _activeConfirmDialog;
    private Task<bool>? _activeConfirmTask;
    private ConfirmationPurpose _activeConfirmPurpose;
    private ExitConfirmationKind _activeConfirmExitKind;
    private int _copyRequestId;
    private bool _closed;

    public bool AllowClose { get; set; }

    public bool HasActiveConfirmationDialog => _activeConfirmDialog is not null || _activeConfirmTask is not null;

    public event Action? ConfirmationDialogStateChanged;

    public MainWindow()
        : this(
            new MainWindowViewModel(new DesignRecorderService(), AvaloniaUiDispatcher.Instance, new SystemHostEnvironment()),
            NoOpShellCommands.Instance)
    {
    }

    public MainWindow(MainWindowViewModel viewModel, IRecorderShellCommands commands)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(commands);

        _viewModel = viewModel;
        _commands = commands;

        DataContext = _viewModel;
        InitializeComponent();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += OnTimerTick;
        if (_viewModel.IsTimerActive)
        {
            _timer.Start();
        }

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.ErrorTransitioned += OnErrorTransitioned;
        Opened += OnWindowOpened;
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (_viewModel.IsStartVisible)
        {
            StartButton.Focus();
        }
        else if (_viewModel.IsResumeVisible)
        {
            ResumeButton.Focus();
        }
        else if (_viewModel.IsRetryVisible)
        {
            RetryButton.Focus();
        }
    }

    public void RestoreAndFocus()
    {
        if (_closed)
        {
            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (OperatingSystem.IsWindows())
        {
            // Briefly toggle Topmost so Windows raises the window when activated from a background IPC signal.
            Topmost = true;
            Topmost = false;
        }

        Activate();
        _activeConfirmDialog?.Activate();
    }

    /// <summary>Label for a "toggle window" command reflecting what <see cref="ToggleVisibility"/> will do.</summary>
    public string VisibilityToggleLabel =>
        IsShownOnScreen
            ? (!CanHide ? "Bring to Front" : (_viewModel.TrayAvailable ? "Hide Window" : "Minimize Window"))
            : "Show Window";

    /// <summary>Shows the window when hidden, minimized or not allowed to hide; otherwise hides or minimizes it.</summary>
    public void ToggleVisibility()
    {
        if (_closed)
        {
            return;
        }

        if (!IsShownOnScreen || !CanHide)
        {
            RestoreAndFocus();
        }
        else
        {
            HideOrMinimize();
        }
    }

    private bool IsShownOnScreen => IsVisible && WindowState != WindowState.Minimized;

    private bool CanHide =>
        !HasActiveConfirmationDialog &&
        _viewModel is { IsHideVisible: true, IsHideEnabled: true };

    public void CloseConfirmationDialog()
    {
        if (_activeConfirmDialog is not null)
        {
            try
            {
                _activeConfirmDialog.Close();
            }
            catch
            {
                // Ignore if already closing/closed.
            }
        }
    }

    /// <summary>
    /// Asks the student to confirm exiting when the current state needs it (active recording, startup, Paused, or Error).
    /// Returns true when exiting may proceed. Concurrent callers share the one open dialog.
    /// </summary>
    public Task<bool> ConfirmExitAsync()
    {
        if (_closed)
        {
            return Task.FromResult(false);
        }

        if (!_viewModel.RequiresExitConfirmation)
        {
            return Task.FromResult(true);
        }

        return ShowPromptAsync(
            ConfirmationPurpose.Exit,
            () =>
            {
                ExitConfirmationKind kind = _viewModel.ExitConfirmation;
                _activeConfirmExitKind = kind;
                return ExitConfirmationCatalog.GetExitPrompt(kind);
            },
            resultWhenPromptGone: !_closed,
            exitKind: _viewModel.ExitConfirmation);
    }

    /// <summary>
    /// Asks the student to confirm pausing an active recording. Returns true only when confirmed while still pausable.
    /// </summary>
    public async Task<bool> ConfirmPauseAsync()
    {
        if (_closed || !_viewModel.CanPause)
        {
            return false;
        }

        bool confirmed = await ShowPromptAsync(
            ConfirmationPurpose.Pause,
            () => _viewModel.CanPause ? ExitConfirmationCatalog.PausePrompt : null,
            resultWhenPromptGone: false);

        return confirmed && !_closed && _viewModel.CanPause;
    }

    private Task<bool> ShowPromptAsync(
        ConfirmationPurpose purpose,
        Func<ExitPrompt?> getPrompt,
        bool resultWhenPromptGone,
        ExitConfirmationKind exitKind = ExitConfirmationKind.None)
    {
        if (_activeConfirmTask is not null)
        {
            RestoreAndFocus();
            return _activeConfirmPurpose == purpose ? _activeConfirmTask : Task.FromResult(false);
        }

        _activeConfirmPurpose = purpose;
        _activeConfirmExitKind = exitKind;
        Task<bool> task = ShowConfirmationDialogCoreAsync(getPrompt, resultWhenPromptGone);
        // Only remember a dialog that is still open: a task that already finished (e.g. ShowDialog threw
        // synchronously) would otherwise be returned to every later caller and disable prompts for good.
        if (!task.IsCompleted)
        {
            _activeConfirmTask = task;
            ConfirmationDialogStateChanged?.Invoke();
        }
        else
        {
            _activeConfirmPurpose = ConfirmationPurpose.None;
            _activeConfirmExitKind = ExitConfirmationKind.None;
        }

        return task;
    }

    private async Task<bool> ShowConfirmationDialogCoreAsync(
        Func<ExitPrompt?> getPrompt,
        bool resultWhenPromptGone)
    {
        try
        {
            bool wasHidden = !IsVisible || WindowState == WindowState.Minimized;
            RestoreAndFocus();

            if (wasHidden)
            {
                // Yield a UI frame so X11/Wayland maps and positions the owner window before CenterOwner computes bounds.
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            }

            // Re-read after yielding: the state may have changed while the window was being shown.
            if (_closed || getPrompt() is not ExitPrompt prompt)
            {
                return !_closed && resultWhenPromptGone;
            }

            if (!IsShownOnScreen)
            {
                RestoreAndFocus();
            }

            var dialog = new ConfirmExitDialog(prompt) { Icon = Icon };
            _activeConfirmDialog = dialog;
            ConfirmationDialogStateChanged?.Invoke();
            return await dialog.ShowDialog<bool>(this);
        }
        finally
        {
            _activeConfirmDialog = null;
            _activeConfirmTask = null;
            _activeConfirmPurpose = ConfirmationPurpose.None;
            _activeConfirmExitKind = ExitConfirmationKind.None;
            ConfirmationDialogStateChanged?.Invoke();
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _viewModel.RefreshElapsed();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsTimerActive))
        {
            if (_viewModel.IsTimerActive && !_closed)
            {
                _timer.Start();
            }
            else
            {
                _timer.Stop();
            }
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.CanPause) &&
                 !_viewModel.CanPause &&
                 _activeConfirmPurpose == ConfirmationPurpose.Pause)
        {
            // Dismiss obsolete "Pause Recording?" dialog immediately if recording errors or stops underneath it.
            CloseConfirmationDialog();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.State) &&
                 _activeConfirmPurpose == ConfirmationPurpose.Exit &&
                 _activeConfirmExitKind == ExitConfirmationKind.CancelStartup &&
                 _viewModel.ExitConfirmation != ExitConfirmationKind.CancelStartup)
        {
            // Dismiss obsolete "Cancel Startup?" modal once startup finishes (e.g. Initializing -> Recording).
            CloseConfirmationDialog();
        }
    }

    private void OnErrorTransitioned()
    {
        // Dismiss any stale Pause or "Stop Recording?" modal so the red Error banner is never obscured by outdated copy.
        if (_activeConfirmPurpose is ConfirmationPurpose.Pause or ConfirmationPurpose.Exit)
        {
            CloseConfirmationDialog();
        }

        RestoreAndFocus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && CanHide)
        {
            HideOrMinimize();
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        bool isOsOrAppShutdown = e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown;
        if (!AllowClose && !isOsOrAppShutdown && HasActiveConfirmationDialog)
        {
            e.Cancel = true;
            RestoreAndFocus();
            return;
        }

        WindowCloseDecision decision = _viewModel.EvaluateClosing(AllowClose, isOsOrAppShutdown);

        switch (decision)
        {
            case WindowCloseDecision.HideToTray:
                e.Cancel = true;
                Hide();
                return;

            case WindowCloseDecision.Minimize:
                e.Cancel = true;
                WindowState = WindowState.Minimized;
                return;

            case WindowCloseDecision.Cancel:
                e.Cancel = true;
                return;

            case WindowCloseDecision.RequestExit:
                e.Cancel = true;
                _ = RequestExitSafelyAsync(requireConfirmation: false);
                return;

            case WindowCloseDecision.ConfirmExit:
                e.Cancel = true;
                _ = RequestExitSafelyAsync(requireConfirmation: true);
                return;

            case WindowCloseDecision.AllowClose:
                _closed = true;
                Opened -= OnWindowOpened;
                CloseConfirmationDialog();
                _timer.Stop();
                _timer.Tick -= OnTimerTick;
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
                _viewModel.ErrorTransitioned -= OnErrorTransitioned;
                base.OnClosing(e);
                return;
        }
    }

    private void HideOrMinimize()
    {
        if (!CanHide)
        {
            return;
        }

        if (_viewModel.TrayAvailable)
        {
            Hide();
        }
        else
        {
            WindowState = WindowState.Minimized;
        }
    }

    private void OnStartClick(object? sender, RoutedEventArgs e) => _ = RunSafelyAsync(_commands.RequestStartAsync);

    private void OnPauseClick(object? sender, RoutedEventArgs e) => _ = RunSafelyAsync(_commands.RequestPauseAsync);

    private void OnResumeClick(object? sender, RoutedEventArgs e) => _ = RunSafelyAsync(_commands.RequestResumeAsync);

    private void OnHideClick(object? sender, RoutedEventArgs e) => HideOrMinimize();

    private void OnStopClick(object? sender, RoutedEventArgs e) => _ = RequestExitSafelyAsync(requireConfirmation: true);

    private void OnRetryClick(object? sender, RoutedEventArgs e) => _ = RunSafelyAsync(_commands.RequestRetryAsync);

    private void OnCopyDetailsClick(object? sender, RoutedEventArgs e) => _ = CopyDetailsSafelyAsync();

    private async Task CopyDetailsSafelyAsync()
    {
        int requestId = Interlocked.Increment(ref _copyRequestId);
        bool copied = false;

        try
        {
            if (Clipboard is not null)
            {
                await Clipboard.SetTextAsync(_viewModel.BuildDiagnosticSummary());
                copied = true;
            }
        }
        catch
        {
            copied = false;
        }

        try
        {
            if (_closed || Volatile.Read(ref _copyRequestId) != requestId)
            {
                return;
            }

            CopyDetailsButton.Content = copied ? "Copied!" : "Copy failed — select text above";
            await Task.Delay(TimeSpan.FromSeconds(copied ? 2 : 3));

            if (!_closed && Volatile.Read(ref _copyRequestId) == requestId)
            {
                CopyDetailsButton.Content = "Copy Details";
            }
        }
        catch
        {
            // Never let clipboard feedback UI updates crash the window.
        }
    }

    private async Task RequestExitSafelyAsync(bool requireConfirmation)
    {
        try
        {
            await _commands.RequestExitAsync(requireConfirmation);
        }
        catch
        {
            // Exit handler owns final shutdown.
        }
    }

    private static async Task RunSafelyAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch
        {
            // Recorder / shell handlers manage their own errors.
        }
    }

    private sealed class DesignRecorderService : IRecorderStatus
    {
        public string Username => "student";
        public TimeSpan Elapsed => TimeSpan.Zero;
        public event Action<RecorderStateSnapshot>? StateChanged { add { } remove { } }
        public RecorderStateSnapshot GetSnapshot() => new(0, RecorderState.Ready, "lab-pc", 0, 8, 0, null);
    }

    private sealed class NoOpShellCommands : IRecorderShellCommands
    {
        public static NoOpShellCommands Instance { get; } = new();
        public Task RequestStartAsync() => Task.CompletedTask;
        public Task RequestPauseAsync() => Task.CompletedTask;
        public Task RequestResumeAsync() => Task.CompletedTask;
        public Task RequestRetryAsync() => Task.CompletedTask;
        public Task RequestExitAsync(bool requireConfirmation) => Task.CompletedTask;
    }
}
