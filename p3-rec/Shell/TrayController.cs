using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;

namespace p3_rec;

/// <summary>
/// Presents recorder status outside the main window content: the window/taskbar icon,
/// and (when the desktop provides a tray host) the tray icon, tooltip, and menu.
/// </summary>
internal sealed class TrayController : IDisposable
{
    private readonly Application _application;
    private readonly MainWindow _window;
    private readonly MainWindowViewModel _viewModel;
    private readonly IRecorderShellCommands _commands;
    private readonly Func<bool> _isExiting;
    private readonly Dictionary<StatusKind, WindowIcon> _icons;
    private NativeMenuItem? _statusItem;
    private NativeMenuItem? _toggleItem;
    private NativeMenuItem? _recordActionItem;
    private NativeMenuItem? _borderItem;
    private NativeMenuItem? _stopItem;
    private TrayIcon? _trayIcon;

    public bool IsTrayRegistered { get; }

    public TrayController(
        Application application,
        MainWindow window,
        MainWindowViewModel viewModel,
        IRecorderShellCommands commands,
        Func<bool> isExiting,
        bool registerTrayIcon = true,
        IRecorderDiagnostics? diagnostics = null)
    {
        _application = application;
        _window = window;
        _viewModel = viewModel;
        _commands = commands;
        _isExiting = isExiting;

        _icons = Enum.GetValues<StatusKind>().ToDictionary(
            kind => kind,
            kind =>
            {
                (Avalonia.Media.Color color, TrayIconGlyph glyph) = StatusTheme.IconFor(kind);
                return TrayIconGenerator.CreateStatusIcon(color, glyph);
            });

        if (registerTrayIcon)
        {
            IsTrayRegistered = TryRegisterTrayIcon(application, window, viewModel, diagnostics ?? NullRecorderDiagnostics.Instance);
        }

        // Always attach window/taskbar status icon and ViewModel sync even if system tray registration failed.
        _window.Icon = _icons[viewModel.StatusKind];
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _window.PropertyChanged += OnWindowPropertyChanged;
        _window.ConfirmationDialogStateChanged += OnConfirmationDialogStateChanged;
    }

    private bool TryRegisterTrayIcon(
        Application application,
        MainWindow window,
        MainWindowViewModel viewModel,
        IRecorderDiagnostics diagnostics)
    {
        TrayIcon? icon = null;
        try
        {
            _statusItem = new NativeMenuItem(viewModel.TrayMenuStatusText) { IsEnabled = false };
            _toggleItem = new NativeMenuItem(window.VisibilityToggleLabel) { IsEnabled = !_isExiting() };
            _toggleItem.Click += (_, _) => ToggleWindow();

            _recordActionItem = new NativeMenuItem(viewModel.TrayRecordActionText ?? "Start Recording");
            _recordActionItem.Click += (_, _) => DispatchRecordAction();
            RefreshRecordActionItem();

            _stopItem = new NativeMenuItem(viewModel.StopButtonText) { IsEnabled = viewModel.IsStopEnabled };
            _stopItem.Click += (_, _) => AsyncCleanup.ObserveFault(_commands.RequestExitAsync(requireConfirmation: true));

            var menu = new NativeMenu
            {
                _statusItem,
                new NativeMenuItemSeparator(),
                _toggleItem,
                _recordActionItem
            };

            if (viewModel.IsBorderOverlaySupported)
            {
                _borderItem = new NativeMenuItem("Show Recording Border")
                {
                    ToggleType = NativeMenuItemToggleType.CheckBox,
                    IsChecked = viewModel.IsBorderEnabled,
                    IsEnabled = !_isExiting()
                };
                _borderItem.Click += (_, _) =>
                {
                    if (!_isExiting())
                    {
                        _viewModel.IsBorderEnabled = !_viewModel.IsBorderEnabled;
                    }
                };
                menu.Add(_borderItem);
            }

            menu.Add(new NativeMenuItemSeparator());
            menu.Add(_stopItem);

            icon = new TrayIcon
            {
                Icon = _icons[viewModel.StatusKind],
                ToolTipText = viewModel.TrayTooltip,
                Menu = menu,
                IsVisible = true
            };
            icon.Clicked += (_, _) => ToggleWindow();
            TrayIcon.SetIcons(application, [icon]);
            _trayIcon = icon;
            return true;
        }
        catch (Exception ex)
        {
            diagnostics.Warn($"System tray icon registration failed ({ex.GetType().Name}); falling back to minimize.");
            if (icon is not null)
            {
                try
                {
                    icon.IsVisible = false;
                    icon.Dispose();
                }
                catch
                {
                    // Ignore partial tray cleanup failure.
                }
            }

            _trayIcon = null;
            _statusItem = null;
            _toggleItem = null;
            _recordActionItem = null;
            _borderItem = null;
            _stopItem = null;
            return false;
        }
    }

    public void RefreshToggleLabel()
    {
        if (_toggleItem is not null)
        {
            _toggleItem.Header = _window.VisibilityToggleLabel;
            _toggleItem.IsEnabled = !_isExiting();
        }
    }

    public void Dispose()
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _window.PropertyChanged -= OnWindowPropertyChanged;
        _window.ConfirmationDialogStateChanged -= OnConfirmationDialogStateChanged;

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

    private void DispatchRecordAction()
    {
        if (_isExiting() || _window.HasActiveConfirmationDialog)
        {
            return;
        }

        Task action = _viewModel.TrayRecordAction switch
        {
            TrayRecordAction.Start => _commands.RequestStartAsync(),
            TrayRecordAction.Pause => _commands.RequestPauseAsync(),
            TrayRecordAction.Resume => _commands.RequestResumeAsync(),
            _ => Task.CompletedTask
        };
        AsyncCleanup.ObserveFault(action);
    }

    private void RefreshRecordActionItem()
    {
        if (_recordActionItem is null)
        {
            return;
        }

        string? label = _viewModel.TrayRecordActionText;
        bool visible = !string.IsNullOrEmpty(label);
        _recordActionItem.IsVisible = visible;
        _recordActionItem.IsEnabled = visible && !_isExiting() && !_window.HasActiveConfirmationDialog;
        if (visible)
        {
            _recordActionItem.Header = label;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        try
        {
            switch (e.PropertyName)
            {
                case nameof(MainWindowViewModel.StatusKind):
                {
                    WindowIcon icon = _icons[_viewModel.StatusKind];
                    _window.Icon = icon;
                    if (_trayIcon is not null)
                    {
                        _trayIcon.Icon = icon;
                    }
                    break;
                }

                case nameof(MainWindowViewModel.TrayTooltip):
                    if (_trayIcon is not null)
                    {
                        _trayIcon.ToolTipText = _viewModel.TrayTooltip;
                    }
                    break;

                case nameof(MainWindowViewModel.TrayMenuStatusText):
                    if (_statusItem is not null)
                    {
                        _statusItem.Header = _viewModel.TrayMenuStatusText;
                    }
                    break;

                case nameof(MainWindowViewModel.TrayRecordActionText):
                case nameof(MainWindowViewModel.TrayRecordAction):
                    RefreshRecordActionItem();
                    break;

                case nameof(MainWindowViewModel.StopButtonText):
                    if (_stopItem is not null)
                    {
                        _stopItem.Header = _viewModel.StopButtonText;
                    }
                    break;

                case nameof(MainWindowViewModel.IsBorderEnabled):
                    if (_borderItem is not null)
                    {
                        _borderItem.IsChecked = _viewModel.IsBorderEnabled;
                    }
                    break;

                case nameof(MainWindowViewModel.IsStopEnabled):
                    if (_stopItem is not null)
                    {
                        _stopItem.IsEnabled = _viewModel.IsStopEnabled;
                    }
                    if (_borderItem is not null)
                    {
                        _borderItem.IsEnabled = !_isExiting();
                    }
                    RefreshToggleLabel();
                    RefreshRecordActionItem();
                    break;

                case nameof(MainWindowViewModel.State):
                case nameof(MainWindowViewModel.IsHideEnabled):
                case nameof(MainWindowViewModel.IsHideVisible):
                    RefreshToggleLabel();
                    RefreshRecordActionItem();
                    break;
            }
        }
        catch
        {
            // Tray / icon update failures must never interrupt an active recording.
        }
    }

    private void OnConfirmationDialogStateChanged()
    {
        try
        {
            RefreshToggleLabel();
            RefreshRecordActionItem();
        }
        catch
        {
            // Ignore tray label update errors.
        }
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty || e.Property == Window.WindowStateProperty)
        {
            try
            {
                RefreshToggleLabel();
            }
            catch
            {
                // Ignore tray label update errors.
            }
        }
    }
}
