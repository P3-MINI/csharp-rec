using System.ComponentModel;
using System.Runtime.InteropServices;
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
    // Exceeds worst-case graceful teardown (3s quit + 5s drain + 1.5s flush + 1.5s dispose = 11s).
    private static readonly TimeSpan MaxExitTeardownWait = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan UiPrepareTimeout = TimeSpan.FromSeconds(1);

    private readonly Func<IRecorderService> _recorderFactory;
    private readonly ISingleInstanceActivator? _singleInstanceActivator;
    private readonly IHostEnvironment _environment;
    private readonly IRecorderDiagnostics _diagnostics;
    private readonly Func<bool> _detectTray;
    private readonly bool _isMockMode;
    private readonly bool _initialBorderEnabled;

    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private RecorderHost? _recorders;
    private ShutdownCoordinator? _shutdown;
    private RecorderShellController? _shellCommands;
    private MainWindowViewModel? _viewModel;
    private MainWindow? _mainWindow;
    private RecordingBorderOverlay? _borderOverlay;
    private TrayController? _tray;
    private PosixExitSignals? _exitSignals;

    // Kept for the Avalonia XAML previewer.
    public App()
        : this(
            static () =>
            {
                var env = new SystemHostEnvironment();
                return RecorderCompositionRoot.CreateProduction(HttpSmsApiClient.Create(), env);
            },
            new SystemHostEnvironment())
    {
    }

    internal App(
        Func<IRecorderService> recorderFactory,
        IHostEnvironment environment,
        ISingleInstanceActivator? singleInstanceActivator = null,
        bool isMockMode = false,
        IRecorderDiagnostics? diagnostics = null,
        Func<bool>? detectTray = null,
        bool borderEnabled = true)
    {
        ArgumentNullException.ThrowIfNull(recorderFactory);
        ArgumentNullException.ThrowIfNull(environment);
        _recorderFactory = recorderFactory;
        _environment = environment;
        _diagnostics = diagnostics ?? NullRecorderDiagnostics.Instance;
        _detectTray = detectTray ?? (() => TrayAvailability.Detect(environment));
        _singleInstanceActivator = singleInstanceActivator;
        _isMockMode = isMockMode;
        _initialBorderEnabled = borderEnabled;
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
        bool borderSupported = ShouldEnableBorderOverlay(_environment);
        _diagnostics.Info($"FairPlay {AppMetadata.Version} starting (tray available: {trayAvailable}, mock: {_isMockMode}, border: {borderSupported && _initialBorderEnabled}).");
        _recorders = new RecorderHost(_recorderFactory);
        _shutdown = new ShutdownCoordinator(_recorders, this, MaxExitTeardownWait, _diagnostics);

        _viewModel = new MainWindowViewModel(
            _recorders.Current,
            AvaloniaUiDispatcher.Instance,
            _environment,
            trayAvailable,
            _isMockMode,
            logFilePath: _diagnostics.LogFilePath,
            borderOverlaySupported: borderSupported,
            borderEnabled: _initialBorderEnabled);
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        _shellCommands = new RecorderShellController(
            _recorders,
            _viewModel,
            AvaloniaUiDispatcher.Instance,
            isExiting: () => IsExiting,
            hasActiveConfirmationDialog: () => _mainWindow?.HasActiveConfirmationDialog == true,
            confirmPauseAsync: () => Dispatcher.UIThread.InvokeAsync(() => _mainWindow?.ConfirmPauseAsync() ?? Task.FromResult(false)),
            requestExitAsync: RequestExitAsync,
            diagnostics: _diagnostics);

        _mainWindow = new MainWindow(_viewModel, _shellCommands);
        _mainWindow.Screens.Changed += OnScreensChanged;
        desktop.MainWindow = _mainWindow;

        InitializeOptionalSubsystems(trayAvailable);

        if (_singleInstanceActivator is not null)
        {
            _singleInstanceActivator.ActivationRequested += OnActivationRequested;
            _singleInstanceActivator.StartListening();
        }

        // Launch in Ready state and wait for the student to click Start.
        _mainWindow.Show();
    }

    private void InitializeOptionalSubsystems(bool trayAvailable)
    {
        // Auxiliary desktop integrations must never prevent FairPlay from recording.
        if (ShouldEnableBorderOverlay(_environment))
        {
            try
            {
                _borderOverlay = new RecordingBorderOverlay(_mainWindow!, _diagnostics);
            }
            catch (Exception ex)
            {
                _diagnostics.Warn($"Recording border overlay unavailable ({ex.GetType().Name}).");
            }
        }

        try
        {
            _tray = new TrayController(
                this,
                _mainWindow!,
                _viewModel!,
                _shellCommands!,
                () => IsExiting,
                registerTrayIcon: trayAvailable,
                diagnostics: _diagnostics);
            if (trayAvailable && !_tray.IsTrayRegistered)
            {
                _viewModel?.DisableTray();
            }
        }
        catch (Exception ex)
        {
            _diagnostics.Warn($"Tray/icon controller unavailable ({ex.GetType().Name}).");
            if (trayAvailable)
            {
                _viewModel?.DisableTray();
            }
        }

        try
        {
            _exitSignals = new PosixExitSignals(() => IsExiting, OnExitSignal);
        }
        catch (Exception ex)
        {
            _diagnostics.Warn($"POSIX exit signal registration unavailable ({ex.GetType().Name}).");
        }
    }

    internal static bool ShouldEnableBorderOverlay(IHostEnvironment environment) =>
        environment.Platform == OSPlatform.Windows ||
        (environment.Platform == OSPlatform.Linux &&
         !string.IsNullOrWhiteSpace(environment.GetEnvironmentVariable("DISPLAY")));

    // ---------------------------------------------------------------- event wiring

    private Task RequestExitAsync(bool requireConfirmation) =>
        _shutdown?.RequestExitAsync(requireConfirmation) ?? Task.CompletedTask;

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
        // Run off the UI thread so a hung UI dispatcher can never block flushing the recording on SIGTERM/SIGINT.
        _ = Task.Run(() => FireAndForgetExitAsync(requireConfirmation: false));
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
        if (e.PropertyName is not (nameof(MainWindowViewModel.State) or nameof(MainWindowViewModel.IsBorderEnabled)) ||
            _borderOverlay is null ||
            _viewModel is null)
        {
            return;
        }

        try
        {
            if (_viewModel.State == RecorderState.Recording && _viewModel.IsBorderEnabled && !IsExiting)
            {
                _borderOverlay.Show();
            }
            else
            {
                _borderOverlay.Hide();
            }
        }
        catch (Exception ex)
        {
            _diagnostics.Warn($"Recording border overlay update failed ({ex.GetType().Name}).");
        }
    }

    // ---------------------------------------------------------------- IExitUi

    bool IExitUi.RequiresExitConfirmation =>
        _mainWindow is not null && _viewModel is { RequiresExitConfirmation: true };

    Task<bool> IExitUi.ConfirmExitAsync() =>
        Dispatcher.UIThread.InvokeAsync(() => _mainWindow?.ConfirmExitAsync() ?? Task.FromResult(false));

    async Task IExitUi.PrepareForExitAsync()
    {
        // Bound UI preparation so a stuck UI thread cannot prevent recorder teardown on signal exit.
        Task uiPrepareTask = Dispatcher.UIThread.InvokeAsync(PrepareUiForExit).GetTask();
        AsyncCleanup.ObserveFault(uiPrepareTask);
        try
        {
            await uiPrepareTask.WaitAsync(UiPrepareTimeout).ConfigureAwait(false);
        }
        catch
        {
            // Proceed with recorder teardown even if the UI thread did not respond in time.
        }

        // Stop single-instance listening off the UI thread (avoids blocking the UI on bounded listener shutdown).
        await Task.Run(DetachActivation).ConfigureAwait(false);
    }

    async Task IExitUi.CompleteExitAsync()
    {
        Task uiShutdownTask = Dispatcher.UIThread.InvokeAsync(() =>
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
        AsyncCleanup.ObserveFault(uiShutdownTask);

        try
        {
            await uiShutdownTask.WaitAsync(UiPrepareTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Recording teardown has already completed; release POSIX signal handlers and exit so a wedged UI
            // thread cannot swallow subsequent SIGTERM/SIGINT signals or keep the single-instance lock alive.
            Interlocked.Exchange(ref _exitSignals, null)?.Dispose();
            _diagnostics.Warn("UI thread did not finish shutdown in time; terminating process after saving recording.");
            Environment.Exit(0);
        }
    }

    void IExitUi.PrepareForOsShutdown()
    {
        DetachActivation();
        PrepareUiForExit();
        WindowsShutdownBlocker.SetActive(_mainWindow, active: true);
    }

    void IExitUi.ReleaseUi() => ReleaseUi();

    /// <summary>The one UI-side exit preparation shared by user exit and OS shutdown (UI thread).</summary>
    private void PrepareUiForExit()
    {
        try
        {
            _borderOverlay?.Hide();
        }
        catch
        {
            // Ignore overlay hide failures while exiting.
        }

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
            _singleInstanceActivator.StopListening();
        }
    }

    private void ReleaseUi()
    {
        try
        {
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
                _viewModel.Dispose();
                _viewModel = null;
            }

            IgnoreTeardownError(() => _tray?.Dispose());
            _tray = null;

            IgnoreTeardownError(() => _borderOverlay?.Dispose());
            _borderOverlay = null;

            IgnoreTeardownError(() => WindowsShutdownBlocker.SetActive(_mainWindow, active: false));

            if (_mainWindow is not null)
            {
                MainWindow window = _mainWindow;
                _mainWindow = null;
                IgnoreTeardownError(() => window.Screens.Changed -= OnScreensChanged);
                IgnoreTeardownError(window.CloseConfirmationDialog);
                window.AllowClose = true;
                IgnoreTeardownError(window.Close);
            }
        }
        finally
        {
            // Last: until the recording is saved, repeated SIGTERM/SIGHUP/SIGINT must not kill the process.
            Interlocked.Exchange(ref _exitSignals, null)?.Dispose();
        }
    }

    private static void IgnoreTeardownError(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // One failing UI control during exit must never block releasing the remaining UI or signal handlers.
        }
    }
}
