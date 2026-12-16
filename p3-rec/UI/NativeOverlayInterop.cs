using Avalonia.Controls;
using Avalonia.Platform;

namespace p3_rec;

/// <summary>
/// Configures border strip windows as click-through, non-activating, always-on-top overlays pinned to
/// exact physical pixels. Best effort: failures never affect recording.
/// </summary>
internal static class NativeOverlayInterop
{
    private const uint WindowsOverlayChromeStyles =
        Win32.WsCaption | Win32.WsBorder | Win32.WsDlgFrame | Win32.WsSysMenu |
        Win32.WsThickFrame | Win32.WsMinimizeBox | Win32.WsMaximizeBox;

    private const uint WindowsOverlayExStyle =
        Win32.WsExTransparent | Win32.WsExToolWindow | Win32.WsExLayered | Win32.WsExNoActivate;

    // ICCCM WM_HINTS: flags = InputHint (1), input = False (0), followed by 7 zero fields.
    private static readonly nint[] NoInputWmHints = [1, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>Holds a single X11 display connection for a batch of border strip updates (no-op on Windows).</summary>
    public sealed class BatchSession : IDisposable
    {
        private nint _x11Display;
        private nint _wmHintsAtom;

        internal BatchSession()
        {
            if (OperatingSystem.IsLinux())
            {
                try
                {
                    _x11Display = X11.XOpenDisplay(nint.Zero);
                    if (_x11Display != nint.Zero)
                    {
                        _wmHintsAtom = X11.XInternAtom(_x11Display, "WM_HINTS", false);
                    }
                }
                catch
                {
                    _x11Display = nint.Zero;
                }
            }
        }

        internal nint X11Display => _x11Display;
        internal nint WmHintsAtom => _wmHintsAtom;

        public void Flush()
        {
            if (_x11Display != nint.Zero)
            {
                try
                {
                    X11.XSync(_x11Display, false);
                }
                catch
                {
                    // Best effort.
                }
            }
        }

        public void Dispose()
        {
            nint display = Interlocked.Exchange(ref _x11Display, nint.Zero);
            if (display != nint.Zero)
            {
                try
                {
                    X11.XSync(display, false);
                    X11.XCloseDisplay(display);
                }
                catch
                {
                    // Best effort.
                }
            }
        }
    }

    public static BatchSession BeginBatch() => new();

    /// <summary>
    /// Applies platform hints before <see cref="Window.Show"/> so Avalonia/X11 read the overlay styles at map time
    /// without needing an unmap/remap cycle or entering window-manager tiling/dock areas.
    /// On Windows, also pre-positions and pre-sizes the hidden HWND onto the target monitor so mixed-DPI layouts
    /// do not trigger spurious WM_DPICHANGED rebuild loops.
    /// </summary>
    public static void PrepareBeforeShow(Window window, ScreenBorderEdge edge, BatchSession? batch = null)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Force a pure WS_POPUP window (no WS_CAPTION/WS_THICKFRAME) so Windows never clamps thin
                // 4px border strips to SM_CYMINTRACK (~39px) or adds non-client chrome.
                Win32Properties.AddWindowStylesCallback(
                    window,
                    static (style, exStyle) => ((style & ~WindowsOverlayChromeStyles) | Win32.WsPopup, exStyle | WindowsOverlayExStyle));

                IPlatformHandle? handle = window.TryGetPlatformHandle();
                if (handle is not null && handle.Handle != nint.Zero)
                {
                    Win32.SetWindowPos(
                        handle.Handle,
                        nint.Zero,
                        edge.Position.X,
                        edge.Position.Y,
                        edge.PixelWidth,
                        edge.PixelHeight,
                        Win32.SwpNoActivate | Win32.SwpNoZOrder);
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                IPlatformHandle? handle = window.TryGetPlatformHandle();
                if (handle is not null && handle.Handle != nint.Zero &&
                    string.Equals(handle.HandleDescriptor, "XID", StringComparison.Ordinal))
                {
                    ApplyX11BeforeShow(handle.Handle, edge, batch);
                }
            }
        }
        catch
        {
            // Best-effort native hint.
        }
    }

    /// <summary>Pins exact physical pixel bounds and top z-order after the window opens.</summary>
    public static void ApplyAfterOpen(IPlatformHandle? handle, ScreenBorderEdge edge, BatchSession? batch = null)
    {
        if (handle is null || handle.Handle == nint.Zero)
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                ApplyWindowsAfterOpen(handle.Handle, edge);
            }
            else if (OperatingSystem.IsLinux() && string.Equals(handle.HandleDescriptor, "XID", StringComparison.Ordinal))
            {
                ApplyX11AfterOpen(handle.Handle, edge, batch);
            }
        }
        catch
        {
            // Best-effort native hint.
        }
    }

    /// <summary>Raises all X11 override-redirect strips in one X11 round-trip so newly raised windows do not obscure them.</summary>
    public static void RaiseAllX11(IReadOnlyList<Window> windows)
    {
        if (!OperatingSystem.IsLinux() || windows.Count == 0)
        {
            return;
        }

        nint display = nint.Zero;
        try
        {
            display = X11.XOpenDisplay(nint.Zero);
            if (display == nint.Zero)
            {
                return;
            }

            foreach (Window window in windows)
            {
                IPlatformHandle? handle = window.TryGetPlatformHandle();
                if (handle is not null && handle.Handle != nint.Zero &&
                    string.Equals(handle.HandleDescriptor, "XID", StringComparison.Ordinal))
                {
                    X11.XRaiseWindow(display, handle.Handle);
                }
            }

            X11.XSync(display, false);
        }
        catch
        {
            // Best effort.
        }
        finally
        {
            if (display != nint.Zero)
            {
                try
                {
                    X11.XCloseDisplay(display);
                }
                catch
                {
                    // Ignore close errors.
                }
            }
        }
    }

    private static void ApplyWindowsAfterOpen(nint hwnd, ScreenBorderEdge edge)
    {
        long currentStyle = Win32.GetWindowLongPtr(hwnd, Win32.GwlStyle).ToInt64();
        long updatedStyle = (currentStyle & ~(long)WindowsOverlayChromeStyles) | Win32.WsPopup;
        if (updatedStyle != currentStyle)
        {
            Win32.SetWindowLongPtr(hwnd, Win32.GwlStyle, (nint)updatedStyle);
        }

        long currentExStyle = Win32.GetWindowLongPtr(hwnd, Win32.GwlExStyle).ToInt64();
        long updatedExStyle = currentExStyle | WindowsOverlayExStyle;
        if (updatedExStyle != currentExStyle)
        {
            Win32.SetWindowLongPtr(hwnd, Win32.GwlExStyle, (nint)updatedExStyle);
        }

        // WS_EX_LAYERED windows need SetLayeredWindowAttributes unless backed by DirectComposition (WS_EX_NOREDIRECTIONBITMAP).
        if ((updatedExStyle & Win32.WsExNoRedirectionBitmap) == 0)
        {
            Win32.SetLayeredWindowAttributes(hwnd, 0, 255, Win32.LwaAlpha);
        }

        // Exact physical pixel bounds (bypasses the minimum window size for thin 4px strips).
        Win32.SetWindowPos(
            hwnd,
            Win32.HwndTopMost,
            edge.Position.X,
            edge.Position.Y,
            edge.PixelWidth,
            edge.PixelHeight,
            Win32.SwpNoActivate | Win32.SwpFrameChanged | Win32.SwpShowWindow);
    }

    private static void ApplyX11BeforeShow(nint window, ScreenBorderEdge edge, BatchSession? batch)
    {
        nint display = batch?.X11Display ?? nint.Zero;
        bool ownsDisplay = display == nint.Zero;
        if (ownsDisplay)
        {
            display = X11.XOpenDisplay(nint.Zero);
            if (display == nint.Zero)
            {
                return;
            }
        }

        try
        {
            // override_redirect=True bypasses WM management so strips sit at exact screen edges across all
            // workspaces without entering i3 dock/tiling areas, drawing Xfwm4 dock shadows, or appearing in Alt+Tab.
            var attrs = new X11.XSetWindowAttributes { OverrideRedirect = 1 };
            X11.XChangeWindowAttributes(display, window, X11.CWOverrideRedirect, ref attrs);

            // Explicitly set ICCCM WM_HINTS.input = 0 so strips are never focusable.
            nint wmHintsAtom = batch is not null && batch.WmHintsAtom != nint.Zero
                ? batch.WmHintsAtom
                : X11.XInternAtom(display, "WM_HINTS", false);
            if (wmHintsAtom != nint.Zero)
            {
                X11.XChangeProperty(display, window, wmHintsAtom, wmHintsAtom, 32, X11.PropModeReplace, NoInputWmHints, NoInputWmHints.Length);
            }

            // Empty input shape: clicks on the strip pass straight through to the window below.
            X11.XShapeCombineRectangles(display, window, X11.ShapeInput, 0, 0, nint.Zero, 0, X11.ShapeSet, X11.Unsorted);

            X11.XMoveResizeWindow(
                display,
                window,
                edge.Position.X,
                edge.Position.Y,
                (uint)Math.Max(1, edge.PixelWidth),
                (uint)Math.Max(1, edge.PixelHeight));
            X11.XRaiseWindow(display, window);

            if (ownsDisplay)
            {
                X11.XSync(display, false);
            }
        }
        finally
        {
            if (ownsDisplay)
            {
                X11.XCloseDisplay(display);
            }
        }
    }

    private static void ApplyX11AfterOpen(nint window, ScreenBorderEdge edge, BatchSession? batch)
    {
        nint display = batch?.X11Display ?? nint.Zero;
        bool ownsDisplay = display == nint.Zero;
        if (ownsDisplay)
        {
            display = X11.XOpenDisplay(nint.Zero);
            if (display == nint.Zero)
            {
                return;
            }
        }

        try
        {
            X11.XShapeCombineRectangles(display, window, X11.ShapeInput, 0, 0, nint.Zero, 0, X11.ShapeSet, X11.Unsorted);
            X11.XMoveResizeWindow(
                display,
                window,
                edge.Position.X,
                edge.Position.Y,
                (uint)Math.Max(1, edge.PixelWidth),
                (uint)Math.Max(1, edge.PixelHeight));
            X11.XRaiseWindow(display, window);
            if (ownsDisplay)
            {
                X11.XSync(display, false);
            }
        }
        finally
        {
            if (ownsDisplay)
            {
                X11.XCloseDisplay(display);
            }
        }
    }
}
