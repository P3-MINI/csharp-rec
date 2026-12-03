using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;

namespace p3_rec;

public partial class App : Application
{
    private RecorderService? _recorder;
    private MainWindow? _mainWindow;
    private TrayIcon? _trayIcon;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private PosixSignalRegistration? _sigTermReg;
    private PosixSignalRegistration? _sigHupReg;
    private int _exiting;

    private WindowIcon? _iconRecording;
    private WindowIcon? _iconBusy;
    private WindowIcon? _iconError;
    private WindowIcon? _iconStopped;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.ShutdownRequested += OnShutdownRequested;

            _iconRecording = TrayIconGenerator.CreateStatusIcon(Color.Parse("#EF4444"));
            _iconBusy = TrayIconGenerator.CreateStatusIcon(Color.Parse("#F59E0B"));
            _iconError = TrayIconGenerator.CreateStatusIcon(Color.Parse("#991B1B"));
            _iconStopped = TrayIconGenerator.CreateStatusIcon(Color.Parse("#6B7280"));

            _recorder = new RecorderService();
            _recorder.StateChanged += () => Dispatcher.UIThread.Post(UpdateTrayState);

            _mainWindow = new MainWindow(_recorder, RequestExitAsync)
            {
                Icon = _iconBusy
            };
            desktop.MainWindow = _mainWindow;

            SetupTrayIcon();
            SetupPosixSignals();

            _mainWindow.Show();
            _ = _recorder.StartAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void SetupTrayIcon()
    {
        var showItem = new NativeMenuItem("Show / Hide Window");
        showItem.Click += (_, _) => ToggleWindow();

        var stopItem = new NativeMenuItem("Stop & Exit");
        stopItem.Click += async (_, _) => await RequestExitAsync();

        var menu = new NativeMenu();
        menu.Add(showItem);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(stopItem);

        _trayIcon = new TrayIcon
        {
            Icon = _iconBusy,
            ToolTipText = "FairPlay — Initializing...",
            Menu = menu,
            IsVisible = true
        };
        _trayIcon.Clicked += (_, _) => ToggleWindow();

        TrayIcon.SetIcons(this, [_trayIcon]);
    }

    private void SetupPosixSignals()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        _sigTermReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            Dispatcher.UIThread.Post(() => _ = RequestExitAsync());
        });

        _sigHupReg = PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx =>
        {
            ctx.Cancel = true;
            Dispatcher.UIThread.Post(() => _ = RequestExitAsync());
        });
    }

    private void ToggleWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        if (_mainWindow.IsVisible)
        {
            _mainWindow.Hide();
        }
        else
        {
            _mainWindow.Show();
            _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
        }
    }

    private void UpdateTrayState()
    {
        if (_trayIcon is null || _recorder is null)
        {
            return;
        }

        (WindowIcon? icon, string tooltip) = _recorder.State switch
        {
            RecorderState.Initializing => (_iconBusy, "FairPlay — Initializing..."),
            RecorderState.Recording => (_iconRecording, "FairPlay — Recording in progress"),
            RecorderState.Stopping => (_iconBusy, "FairPlay — Stopping..."),
            RecorderState.Stopped => (_iconStopped, "FairPlay — Stopped"),
            RecorderState.Error => (_iconError, "FairPlay — Recording error"),
            _ => (_iconStopped, "FairPlay")
        };

        _trayIcon.Icon = icon;
        _trayIcon.ToolTipText = tooltip;
        if (_mainWindow is not null && icon is not null)
        {
            _mainWindow.Icon = icon;
        }
    }

    private async Task RequestExitAsync()
    {
        if (Interlocked.Exchange(ref _exiting, 1) != 0)
        {
            return;
        }

        if (_recorder is not null)
        {
            await _recorder.DisposeAsync();
        }

        _sigTermReg?.Dispose();
        _sigHupReg?.Dispose();

        if (_trayIcon is not null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
        }

        if (_mainWindow is not null)
        {
            _mainWindow.AllowClose = true;
            _mainWindow.Close();
        }

        _desktop?.Shutdown();
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (Interlocked.Exchange(ref _exiting, 1) != 0)
        {
            return;
        }

        _recorder?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _sigTermReg?.Dispose();
        _sigHupReg?.Dispose();
        _trayIcon?.Dispose();
    }
}
