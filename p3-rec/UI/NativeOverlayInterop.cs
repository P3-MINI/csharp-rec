using Avalonia.Platform;

namespace p3_rec;

/// <summary>
/// Turns an already-opened border strip window into a click-through, always-on-top overlay pinned to exact
/// physical pixels. Best effort: failures leave a normal window and never affect recording.
/// </summary>
internal static class NativeOverlayInterop
{
    public static void MakeClickThroughOverlay(IPlatformHandle? handle, ScreenBorderEdge edge)
    {
        if (handle is null || handle.Handle == nint.Zero)
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                ApplyWindows(handle.Handle, edge);
            }
            else if (OperatingSystem.IsLinux() && string.Equals(handle.HandleDescriptor, "XID", StringComparison.Ordinal))
            {
                ApplyX11(handle.Handle, edge);
            }
        }
        catch
        {
            // Best-effort native hint.
        }
    }

    private static void ApplyWindows(nint hwnd, ScreenBorderEdge edge)
    {
        nint currentStyle = Win32.GetWindowLongPtr(hwnd, Win32.GwlExStyle);
        nint updatedStyle = (nint)(currentStyle.ToInt64() |
            Win32.WsExTransparent | Win32.WsExToolWindow | Win32.WsExLayered | Win32.WsExNoActivate);
        Win32.SetWindowLongPtr(hwnd, Win32.GwlExStyle, updatedStyle);

        // WS_EX_LAYERED windows stay invisible until SetLayeredWindowAttributes sets their opacity.
        Win32.SetLayeredWindowAttributes(hwnd, 0, 255, Win32.LwaAlpha);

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

    private static void ApplyX11(nint window, ScreenBorderEdge edge)
    {
        nint display = X11.XOpenDisplay(nint.Zero);
        if (display == nint.Zero)
        {
            return;
        }

        try
        {
            // Empty input shape: clicks on the strip pass straight through to the window below.
            X11.XShapeCombineRectangles(display, window, X11.ShapeInput, 0, 0, nint.Zero, 0, X11.ShapeSet, X11.Unsorted);

            // Window managers keep normal windows out of panel (strut) areas: KWin re-places a strip that would
            // overlap the taskbar, e.g. the bottom edge lands mid-screen. Dock-type windows may sit anywhere and
            // stay above normal windows. The type is only read at map time, so re-map, then pin the exact bounds.
            nint typeAtom = X11.XInternAtom(display, "_NET_WM_WINDOW_TYPE", false);
            nint dockAtom = X11.XInternAtom(display, "_NET_WM_WINDOW_TYPE_DOCK", false);
            nint atomType = X11.XInternAtom(display, "ATOM", false);
            if (typeAtom != nint.Zero && dockAtom != nint.Zero && atomType != nint.Zero)
            {
                X11.XChangeProperty(display, window, typeAtom, atomType, 32, X11.PropModeReplace, [dockAtom], 1);
                X11.XUnmapWindow(display, window);
                X11.XMapWindow(display, window);
            }

            X11.XMoveResizeWindow(
                display,
                window,
                edge.Position.X,
                edge.Position.Y,
                (uint)Math.Max(1, edge.PixelWidth),
                (uint)Math.Max(1, edge.PixelHeight));
            X11.XSync(display, false);
        }
        finally
        {
            X11.XCloseDisplay(display);
        }
    }
}
