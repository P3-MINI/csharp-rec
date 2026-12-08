using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace p3_rec;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private readonly Func<bool, Task> _requestExitAsync;
    private readonly Func<Task> _requestRetryAsync;
    private readonly DispatcherTimer _timer;

    private Window? _activeConfirmDialog;
    private Task<bool>? _activeConfirmTask;
    private int _copyRequestId;
    private bool _closed;

    public bool AllowClose { get; set; }

    public MainWindow()
        : this(
            new MainWindowViewModel(new DesignRecorderService(), AvaloniaUiDispatcher.Instance, new SystemHostEnvironment()),
            static _ => Task.CompletedTask,
            static () => Task.CompletedTask)
    {
    }

    public MainWindow(
        MainWindowViewModel viewModel,
        Func<bool, Task> requestExitAsync,
        Func<Task> requestRetryAsync)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(requestExitAsync);
        ArgumentNullException.ThrowIfNull(requestRetryAsync);

        _viewModel = viewModel;
        _requestExitAsync = requestExitAsync;
        _requestRetryAsync = requestRetryAsync;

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

    private bool CanHide => _viewModel is { IsHideVisible: true, IsHideEnabled: true };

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
    /// Asks the student to confirm exiting when the current state needs it (active recording, startup, or Error).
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

        if (_activeConfirmTask is not null)
        {
            _activeConfirmDialog?.Activate();
            return _activeConfirmTask;
        }

        Task<bool> task = ShowConfirmationDialogCoreAsync();
        // Only remember a dialog that is still open: a task that already finished (e.g. ShowDialog threw
        // synchronously) would otherwise be returned to every later caller and disable exiting for good.
        if (!task.IsCompleted)
        {
            _activeConfirmTask = task;
        }

        return task;
    }

    private async Task<bool> ShowConfirmationDialogCoreAsync()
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
            if (_closed || MainWindowViewModel.GetExitPrompt(_viewModel.ExitConfirmation) is not ExitPrompt prompt)
            {
                return !_closed;
            }

            if (!IsVisible)
            {
                RestoreAndFocus();
            }

            var dialog = new ConfirmExitDialog(prompt) { Icon = Icon };
            _activeConfirmDialog = dialog;
            return await dialog.ShowDialog<bool>(this);
        }
        finally
        {
            _activeConfirmDialog = null;
            _activeConfirmTask = null;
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
    }

    private void OnErrorTransitioned()
    {
        RestoreAndFocus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.IsHideVisible && _viewModel.IsHideEnabled)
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

            case WindowCloseDecision.ConfirmExitFromError:
                e.Cancel = true;
                _ = ConfirmAndExitFromErrorAsync();
                return;

            case WindowCloseDecision.AllowClose:
                _closed = true;
                CloseConfirmationDialog();
                _timer.Stop();
                _timer.Tick -= OnTimerTick;
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
                _viewModel.ErrorTransitioned -= OnErrorTransitioned;
                base.OnClosing(e);
                return;
        }
    }

    private async Task ConfirmAndExitFromErrorAsync()
    {
        try
        {
            if (await ConfirmExitAsync())
            {
                await _requestExitAsync(false);
            }
        }
        catch
        {
            // Exit handler owns final shutdown.
        }
    }

    private void HideOrMinimize()
    {
        if (_viewModel.TrayAvailable)
        {
            Hide();
        }
        else
        {
            WindowState = WindowState.Minimized;
        }
    }

    private void OnHideClick(object? sender, RoutedEventArgs e)
    {
        HideOrMinimize();
    }

    private void OnStopClick(object? sender, RoutedEventArgs e)
    {
        _ = RequestExitSafelyAsync(requireConfirmation: true);
    }

    private void OnRetryClick(object? sender, RoutedEventArgs e)
    {
        _ = RequestRetrySafelyAsync();
    }

    private async void OnCopyDetailsClick(object? sender, RoutedEventArgs e)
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

    private async Task RequestExitSafelyAsync(bool requireConfirmation)
    {
        try
        {
            await _requestExitAsync(requireConfirmation);
        }
        catch
        {
            // Exit handler owns final shutdown.
        }
    }

    private async Task RequestRetrySafelyAsync()
    {
        try
        {
            await _requestRetryAsync();
        }
        catch
        {
            // Retry handler manages recorder errors.
        }
    }

    private sealed class DesignRecorderService : IRecorderStatus
    {
        public string Username => "student";
        public TimeSpan Elapsed => TimeSpan.Zero;
        public event Action<RecorderStateSnapshot>? StateChanged { add { } remove { } }
        public RecorderStateSnapshot GetSnapshot() => new(0, RecorderState.Initializing, "lab-pc", 0, 8, 0, null);
    }
}
