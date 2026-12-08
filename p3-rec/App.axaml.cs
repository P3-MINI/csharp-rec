using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace p3_rec;

/// <summary>
/// Application shell: composes the window, tray, border overlay, recorder host and shutdown coordinator,
/// wires their events together, and performs the UI-thread steps of exiting (<see cref="IExitUi"/>).
/// </summary>
public partial class App : Application, IExitUi
{
    private static readonly TimeSpan MaxExitTeardownWait = TimeSpan.FromSeconds(10);

    private readonly Func<IRecorderService> _recorderFactory;
    private readonly ISingleInstanceActivator? _singleInstanceActivator;
    private readonly IHostEnvironment _environment;
    private readonly IRecorderDiagnostics _diagnostics;
    private readonly Func<bool> _detectTray;
    private readonly string? _logFilePath;
    private readonly bool _isMockMode;

    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private RecorderHost? _recorders;
    private ShutdownCoordinator? _shutdown;
    private MainWindowViewModel? _viewModel;
    private MainWindow? _mainWindow;
    private RecordingBorderOverlay? _borderOverlay;
    private TrayController? _tray;
    private PosixExitSignals? _exitSignals;
    private nint _shutdownBlockHandle;

    // Kept for the Avalonia XAML previewer.
    public App()
        : this(static () => RecorderCompositionRoot.CreateProduction(), new SystemHostEnvironment())
    {
    }

    internal App(
        Func<IRecorderService> recorderFactory,
        IHostEnvironment environment,
        ISingleInstanceActivator? singleInstanceActivator = null,
        string? logFilePath = null,
        bool isMockMode = false,
        IRecorderDiagnostics? diagnostics = null,
        Func<bool>? detectTray = null)
    {
        ArgumentNullException.ThrowIfNull(recorderFactory);
        ArgumentNullException.ThrowIfNull(environment);
        _recorderFactory = recorderFactory;
        _environment = environment;
        _diagnostics = diagnostics ?? NullRecorderDiagnostics.Instance;
        _detectTray = detectTray ?? (() => TrayAvailability.Detect(environment));
        _singleInstanceActivator = singleInstanceActivator;
        _logFilePath = logFilePath;
        _isMockMode = isMockMode;
    }

    private bool IsExiting => _shutdown?.IsExiting ?? false;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            ComposeDesktop(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void ComposeDesktop(IClassicDesktopStyleApplicationLifetime desktop)
    {
        _desktop = desktop;
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        desktop.ShutdownRequested += OnShutdownRequested;

        bool trayAvailable = _detectTray();
        _diagnostics.Info($"FairPlay {AppMetadata.Version} starting (tray available: {trayAvailable}, mock: {_isMockMode}).");
        _recorders = new RecorderHost(_recorderFactory);
        _shutdown = new ShutdownCoordinator(_recorders, this, MaxExitTeardownWait, _diagnostics);

        _viewModel = new MainWindowViewModel(
            _recorders.Current,
            AvaloniaUiDispatcher.Instance,
            _environment,
            trayAvailable,
            _isMockMode,
            logFilePath: _logFilePath);
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        _mainWindow = new MainWindow(_viewModel, RequestExitAsync, RetryRecordingAsync);
        _mainWindow.Screens.Changed += OnScreensChanged;
        _borderOverlay = new RecordingBorderOverlay(_mainWindow);
        desktop.MainWindow = _mainWindow;

        _tray = new TrayController(
            this,
            _mainWindow,
            _viewModel,
            () => IsExiting,
            () => FireAndForgetExit(requireConfirmation: true));
        _exitSignals = new PosixExitSignals(() => IsExiting, OnExitSignal);

        if (_singleInstanceActivator is not null)
        {
            _singleInstanceActivator.ActivationRequested += OnActivationRequested;
            _singleInstanceActivator.StartListening();
        }

        _mainWindow.Show();
        _recorders.Start();
    }

    // ---------------------------------------------------------------- event wiring

    private Task RequestExitAsync(bool requireConfirmation) =>
        _shutdown?.RequestExitAsync(requireConfirmation) ?? Task.CompletedTask;

    private void FireAndForgetExit(bool requireConfirmation) => _ = FireAndForgetExitAsync(requireConfirmation);

    private async Task FireAndForgetExitAsync(bool requireConfirmation)
    {
        try
        {
            await RequestExitAsync(requireConfirmation);
        }
        catch
        {
            // The coordinator owns final shutdown.
        }
    }

    private void OnExitSignal()
    {
        _diagnostics.Info("Termination signal received; exiting gracefully.");
        try
        {
            Dispatcher.UIThread.Post(() => FireAndForgetExit(requireConfirmation: false));
        }
        catch
        {
            _ = Task.Run(() => FireAndForgetExitAsync(requireConfirmation: false));
        }
    }

    private async Task RetryRecordingAsync()
    {
        if (_recorders is null || _viewModel is null || IsExiting)
        {
            return;
        }

        _diagnostics.Info("Retry requested by the student.");
        if (!await _recorders.RetryAsync(next => _viewModel?.ReplaceRecorder(next)))
        {
            _diagnostics.Info("Retry ignored (already retrying or exiting).");
        }
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e) =>
        _shutdown?.HandleOsShutdownRequested();

    private void OnActivationRequested()
    {
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsExiting)
                {
                    _mainWindow?.RestoreAndFocus();
                }
            });
        }
        catch
        {
            // Ignore if the dispatcher already shut down.
        }
    }

    private void OnScreensChanged(object? sender, EventArgs e)
    {
        // x11grab/gdigrab fix the capture geometry at startup; restart capture so new monitors are recorded.
        if (!IsExiting)
        {
            _diagnostics.Info("Display configuration changed.");
            _recorders?.NotifyDisplayConfigurationChanged();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainWindowViewModel.State) || _borderOverlay is null || _viewModel is null)
        {
            return;
        }

        if (_viewModel.State == RecorderState.Recording && !IsExiting)
        {
            _borderOverlay.Show();
        }
        else
        {
            _borderOverlay.Hide();
        }
    }

    // ---------------------------------------------------------------- IExitUi

    bool IExitUi.RequiresExitConfirmation =>
        _mainWindow is not null && _viewModel is { RequiresExitConfirmation: true };

    Task<bool> IExitUi.ConfirmExitAsync() =>
        Dispatcher.UIThread.InvokeAsync(() => _mainWindow?.ConfirmExitAsync() ?? Task.FromResult(false));

    async Task IExitUi.PrepareForExitAsync()
    {
        DetachActivation();
        await Dispatcher.UIThread.InvokeAsync(PrepareUiForExit);
    }

    Task IExitUi.CompleteExitAsync() =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            try
            {
                ReleaseUi();
            }
            catch
            {
                // Still request desktop shutdown.
            }

            _desktop?.Shutdown();
        }).GetTask();

    void IExitUi.PrepareForOsShutdown()
    {
        DetachActivation();
        PrepareUiForExit();

        // The UI thread is about to block while the recording is saved: tell Windows why, so the
        // "apps are preventing shutdown" screen explains it instead of showing a frozen window.
        if (OperatingSystem.IsWindows() && _mainWindow?.TryGetPlatformHandle()?.Handle is nint hwnd && hwnd != nint.Zero)
        {
            try
            {
                if (Win32.ShutdownBlockReasonCreate(hwnd, "Saving your exam recording..."))
                {
                    _shutdownBlockHandle = hwnd;
                }
            }
            catch
            {
                // Best effort.
            }
        }
    }

    void IExitUi.ReleaseUi() => ReleaseUi();

    /// <summary>The one UI-side exit preparation shared by user exit and OS shutdown (UI thread).</summary>
    private void PrepareUiForExit()
    {
        _borderOverlay?.Hide();
        _viewModel?.MarkStoppingRequested();
        if (_mainWindow is not null)
        {
            _mainWindow.CloseConfirmationDialog();
            _mainWindow.AllowClose = true;
        }
    }

    private void DetachActivation()
    {
        if (_singleInstanceActivator is not null)
        {
            _singleInstanceActivator.ActivationRequested -= OnActivationRequested;
        }
    }

    private void ReleaseUi()
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Dispose();
            _viewModel = null;
        }

        _tray?.Dispose();
        _tray = null;

        _borderOverlay?.Dispose();
        _borderOverlay = null;

        if (_shutdownBlockHandle != nint.Zero)
        {
            try
            {
                Win32.ShutdownBlockReasonDestroy(_shutdownBlockHandle);
            }
            catch
            {
                // Best effort.
            }

            _shutdownBlockHandle = nint.Zero;
        }

        if (_mainWindow is not null)
        {
            _mainWindow.Screens.Changed -= OnScreensChanged;
            _mainWindow.CloseConfirmationDialog();
            _mainWindow.AllowClose = true;
            _mainWindow.Close();
            _mainWindow = null;
        }

        // Last: until the recording is saved, repeated SIGTERM/SIGHUP/SIGINT must not kill the process.
        _exitSignals?.Dispose();
        _exitSignals = null;
    }
}
