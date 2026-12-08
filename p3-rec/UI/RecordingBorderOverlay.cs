using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;

namespace p3_rec;

/// <summary>
/// Displays a Teams-style click-through yellow border around every connected screen while recording.
/// Uses 4 thin opaque edge strips per screen so it works reliably on both Windows and Linux X11
/// (even without a desktop compositor) without stealing focus or intercepting clicks.
/// </summary>
internal sealed class RecordingBorderOverlay : IDisposable
{
    private static readonly IBrush BorderBrush = new ImmutableSolidColorBrush(Color.Parse("#FACC15"));

    private readonly Window _hostWindow;
    private readonly List<Window> _edgeWindows = [];
    private bool _visible;
    private bool _disposed;

    public RecordingBorderOverlay(Window hostWindow)
    {
        ArgumentNullException.ThrowIfNull(hostWindow);
        _hostWindow = hostWindow;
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
        RebuildEdgeWindows();
    }

    public void Hide()
    {
        _visible = false;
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
        _hostWindow.Screens.Changed -= OnScreensChanged;
        CloseEdgeWindows();
    }

    private void OnScreensChanged(object? sender, EventArgs e)
    {
        if (_visible && !_disposed)
        {
            RebuildEdgeWindows();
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

        foreach (Screen screen in screens)
        {
            ScreenBorderEdge[] edges = ScreenBorderGeometry.ComputeMonitorEdges(screen.Bounds, screen.Scaling);
            foreach (ScreenBorderEdge edge in edges)
            {
                Window strip = CreateEdgeWindow(edge);
                _edgeWindows.Add(strip);
                strip.Show();
            }
        }
    }

    private static Window CreateEdgeWindow(ScreenBorderEdge edge)
    {
        var window = new Window
        {
            Title = "FairPlay Recording Border",
            SystemDecorations = SystemDecorations.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            IsHitTestVisible = false,
            CanResize = false,
            Topmost = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = BorderBrush,
            MinWidth = 1,
            MinHeight = 1,
            Width = edge.DipWidth,
            Height = edge.DipHeight,
            Position = edge.Position
        };

        window.Opened += (_, _) => NativeOverlayInterop.MakeClickThroughOverlay(window.TryGetPlatformHandle(), edge);
        return window;
    }

    private void CloseEdgeWindows()
    {
        foreach (Window window in _edgeWindows)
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

        _edgeWindows.Clear();
    }
}
