using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;

namespace p3_rec;

/// <summary>
/// Presents recorder status outside the main window content: the tray icon, tooltip and menu,
/// and the window/taskbar icon. Commands are delegated to the window and the exit callback.
/// </summary>
internal sealed class TrayController : IDisposable
{
    private readonly Application _application;
    private readonly MainWindow _window;
    private readonly MainWindowViewModel _viewModel;
    private readonly Func<bool> _isExiting;
    private readonly Dictionary<StatusKind, WindowIcon> _icons;
    private readonly NativeMenuItem _statusItem;
    private readonly NativeMenuItem _toggleItem;
    private readonly NativeMenuItem _stopItem;
    private TrayIcon? _trayIcon;

    public TrayController(
        Application application,
        MainWindow window,
        MainWindowViewModel viewModel,
        Func<bool> isExiting,
        Action requestStopAndExit)
    {
        _application = application;
        _window = window;
        _viewModel = viewModel;
        _isExiting = isExiting;

        _icons = Enum.GetValues<StatusKind>().ToDictionary(
            kind => kind,
            kind =>
            {
                (Avalonia.Media.Color color, TrayIconGlyph glyph) = StatusTheme.IconFor(kind);
                return TrayIconGenerator.CreateStatusIcon(color, glyph);
            });

        _statusItem = new NativeMenuItem(viewModel.TrayMenuStatusText) { IsEnabled = false };
        _toggleItem = new NativeMenuItem(window.VisibilityToggleLabel);
        _toggleItem.Click += (_, _) => ToggleWindow();
        _stopItem = new NativeMenuItem(viewModel.StopButtonText);
        _stopItem.Click += (_, _) => requestStopAndExit();

        var menu = new NativeMenu
        {
            _statusItem,
            new NativeMenuItemSeparator(),
            _toggleItem,
            new NativeMenuItemSeparator(),
            _stopItem
        };

        _trayIcon = new TrayIcon
        {
            Icon = _icons[viewModel.StatusKind],
            ToolTipText = viewModel.TrayTooltip,
            Menu = menu,
            IsVisible = true
        };
        _trayIcon.Clicked += (_, _) => ToggleWindow();
        TrayIcon.SetIcons(application, [_trayIcon]);

        _window.Icon = _icons[viewModel.StatusKind];
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _window.PropertyChanged += OnWindowPropertyChanged;
    }

    public void RefreshToggleLabel() => _toggleItem.Header = _window.VisibilityToggleLabel;

    public void Dispose()
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _window.PropertyChanged -= OnWindowPropertyChanged;

        if (_trayIcon is null)
        {
            return;
        }

        try
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
            TrayIcon.SetIcons(_application, []);
        }
        catch
        {
            // Ignore tray teardown errors.
        }

        _trayIcon = null;
    }

    private void ToggleWindow()
    {
        if (_isExiting())
        {
            return;
        }

        _window.ToggleVisibility();
        RefreshToggleLabel();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Refresh on any change (cheap) rather than a hand-kept property list that can silently go stale;
        // only the once-per-second elapsed timer is skipped.
        if (_trayIcon is null || e.PropertyName == nameof(MainWindowViewModel.ElapsedText))
        {
            return;
        }

        WindowIcon icon = _icons[_viewModel.StatusKind];
        _trayIcon.Icon = icon;
        _trayIcon.ToolTipText = _viewModel.TrayTooltip;
        _statusItem.Header = _viewModel.TrayMenuStatusText;
        _stopItem.Header = _viewModel.StopButtonText;
        _stopItem.IsEnabled = _viewModel.IsStopEnabled;
        _window.Icon = icon;
        RefreshToggleLabel();
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty || e.Property == Window.WindowStateProperty)
        {
            RefreshToggleLabel();
        }
    }
}
