using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Threading;

namespace p3_rec;

/// <summary>
/// Displays a Teams-style click-through yellow border around every connected screen while recording.
/// Uses 4 thin opaque edge strips per screen so it works reliably on both Windows and Linux X11
/// (even without a desktop compositor) without stealing focus or intercepting clicks.
/// </summary>
internal sealed class RecordingBorderOverlay : IDisposable
{
    private static readonly IBrush BorderBrush = new ImmutableSolidColorBrush(Color.Parse("#FACC15"));
    private static readonly TimeSpan RebuildDebounce = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan X11RaiseInterval = TimeSpan.FromSeconds(2);

    private readonly Window _hostWindow;
    private readonly IRecorderDiagnostics _diagnostics;
    private readonly DispatcherTimer _rebuildTimer;
    private readonly DispatcherTimer? _x11RaiseTimer;
    private readonly List<Window> _edgeWindows = [];
    private bool _visible;
    private bool _closingProgrammatically;
    private bool _disposed;

    public RecordingBorderOverlay(Window hostWindow, IRecorderDiagnostics? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(hostWindow);
        _hostWindow = hostWindow;
        _diagnostics = diagnostics ?? NullRecorderDiagnostics.Instance;
        _rebuildTimer = new DispatcherTimer { Interval = RebuildDebounce };
        _rebuildTimer.Tick += OnRebuildTimerTick;
        if (OperatingSystem.IsLinux())
        {
            // Keep override-redirect strips above newly raised windows on non-composited/tiling X11 WMs.
            _x11RaiseTimer = new DispatcherTimer { Interval = X11RaiseInterval };
            _x11RaiseTimer.Tick += OnX11RaiseTimerTick;
        }

        _hostWindow.Screens.Changed += OnScreensChanged;
    }

    public void Show()
    {
        if (_disposed)
        {
            return;
        }

        if (_visible && _edgeWindows.Count > 0)
        {
            return;
        }

        _visible = true;
        RebuildEdgeWindowsSafely();
        _x11RaiseTimer?.Start();
    }

    public void Hide()
    {
        _visible = false;
        _rebuildTimer.Stop();
        _x11RaiseTimer?.Stop();
        CloseEdgeWindows();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _visible = false;
        _rebuildTimer.Stop();
        _rebuildTimer.Tick -= OnRebuildTimerTick;
        if (_x11RaiseTimer is not null)
        {
            _x11RaiseTimer.Stop();
            _x11RaiseTimer.Tick -= OnX11RaiseTimerTick;
        }

        _hostWindow.Screens.Changed -= OnScreensChanged;
        CloseEdgeWindows();
    }

    private void OnScreensChanged(object? sender, EventArgs e) => ScheduleRebuild();

    private void ScheduleRebuild()
    {
        if (!_visible || _disposed)
        {
            return;
        }

        // Collapse RandR / multi-monitor / WM_DPICHANGED bursts into one rebuild after the OS finishes resizing.
        _rebuildTimer.Stop();
        _rebuildTimer.Start();
    }

    private void OnRebuildTimerTick(object? sender, EventArgs e)
    {
        _rebuildTimer.Stop();
        if (_visible && !_disposed)
        {
            RebuildEdgeWindowsSafely();
        }
    }

    private void OnX11RaiseTimerTick(object? sender, EventArgs e)
    {
        if (_visible && !_disposed && _edgeWindows.Count > 0)
        {
            NativeOverlayInterop.RaiseAllX11(_edgeWindows);
        }
    }

    private void RebuildEdgeWindowsSafely()
    {
        try
        {
            RebuildEdgeWindows();
        }
        catch (Exception ex)
        {
            _diagnostics.Warn($"Recording border overlay could not be displayed ({ex.GetType().Name}).");
            CloseEdgeWindows();
        }
    }

    private void RebuildEdgeWindows()
    {
        CloseEdgeWindows();

        IReadOnlyList<Screen> screens = _hostWindow.Screens.All;
        if (screens.Count == 0 && _hostWindow.Screens.Primary is Screen primary)
        {
            screens = [primary];
        }

        using NativeOverlayInterop.BatchSession batch = NativeOverlayInterop.BeginBatch();

        // Mirrored displays report identical Bounds; draw only one border per distinct monitor rectangle.
        var seenBounds = new HashSet<PixelRect>();
        foreach (Screen screen in screens)
        {
            if (!seenBounds.Add(screen.Bounds))
            {
                continue;
            }

            double expectedScale = screen.Scaling > 0 ? screen.Scaling : 1.0;
            ScreenBorderEdge[] edges = ScreenBorderGeometry.ComputeMonitorEdges(screen.Bounds, expectedScale);
            foreach (ScreenBorderEdge edge in edges)
            {
                Window strip = CreateEdgeWindow(edge, expectedScale, batch);
                _edgeWindows.Add(strip);
                NativeOverlayInterop.PrepareBeforeShow(strip, edge, batch);
                batch.Flush();
                strip.Show();
            }
        }
    }

    private Window CreateEdgeWindow(ScreenBorderEdge edge, double expectedScale, NativeOverlayInterop.BatchSession batch)
    {
        var window = new Window
        {
            Title = "FairPlay Recording Border",
            SystemDecorations = SystemDecorations.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            IsHitTestVisible = false,
            // On Linux X11, leave CanResize=true (no decorations + empty input shape prevent user resizing) so
            // X11Window does not lock truncated PMinSize==PMaxSize hints on fractional HiDPI displays.
            // On Windows, keep CanResize=false so Avalonia does not attach WS_THICKFRAME / non-client chrome.
            CanResize = !OperatingSystem.IsWindows(),
            Topmost = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = BorderBrush,
            MinWidth = 1,
            MinHeight = 1,
            Width = edge.DipWidth,
            Height = edge.DipHeight,
            Position = edge.Position
        };

        window.Opened += (_, _) =>
        {
            NativeOverlayInterop.ApplyAfterOpen(window.TryGetPlatformHandle(), edge, batch);
            if (OperatingSystem.IsLinux())
            {
                // Re-apply exact-pixel XMoveResizeWindow after Avalonia flushes its own X11 connection,
                // preventing Avalonia's truncated HiDPI XResizeWindow from racing BatchSession's socket.
                Dispatcher.UIThread.Post(() =>
                {
                    if (_visible && !_disposed && window.IsVisible)
                    {
                        NativeOverlayInterop.ApplyAfterOpen(window.TryGetPlatformHandle(), edge);
                    }
                }, DispatcherPriority.Background);
            }
        };
        window.ScalingChanged += (_, _) =>
        {
            if (!_visible || _disposed)
            {
                return;
            }

            // If WM_DPICHANGED merely converged onto expectedScale (mixed-DPI initial move), re-pin exact
            // pixel bounds after Avalonia's suggested-rect SetWindowPos instead of triggering a rebuild loop.
            if (Math.Abs(window.DesktopScaling - expectedScale) < 0.001)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_visible && !_disposed)
                    {
                        NativeOverlayInterop.ApplyAfterOpen(window.TryGetPlatformHandle(), edge);
                    }
                });
            }
            else
            {
                ScheduleRebuild();
            }
        };
        window.Closing += (_, e) =>
        {
            if (!_closingProgrammatically && _visible && !_disposed &&
                e.CloseReason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown))
            {
                e.Cancel = true;
            }
        };
        window.Closed += (_, _) => _edgeWindows.Remove(window);
        return window;
    }

    private void CloseEdgeWindows()
    {
        Window[] snapshot = _edgeWindows.ToArray();
        _edgeWindows.Clear();

        _closingProgrammatically = true;
        try
        {
            foreach (Window window in snapshot)
            {
                try
                {
                    window.Close();
                }
                catch
                {
                    // Ignore window close errors during teardown.
                }
            }
        }
        finally
        {
            _closingProgrammatically = false;
        }
    }
}
