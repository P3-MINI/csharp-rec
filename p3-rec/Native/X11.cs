using System.Runtime.InteropServices;

namespace p3_rec;

/// <summary>Xlib/XShape entry points used by the border overlay (Linux only).</summary>
internal static partial class X11
{
    private const string LibX11 = "libX11.so.6";
    private const string LibXext = "libXext.so.6";

    public const int PropModeReplace = 0;
    public const int ShapeSet = 0;
    public const int ShapeInput = 2;
    public const int Unsorted = 0;
    public const nuint CWOverrideRedirect = 1 << 9;

    // Standard LP64 XSetWindowAttributes layout from <X11/Xlib.h>.
    [StructLayout(LayoutKind.Sequential)]
    public struct XSetWindowAttributes
    {
        public nint BackgroundPixmap;
        public nuint BackgroundPixel;
        public nint BorderPixmap;
        public nuint BorderPixel;
        public int BitGravity;
        public int WinGravity;
        public int BackingStore;
        public nuint BackingPlanes;
        public nuint BackingPixel;
        public int SaveUnder;
        public nint EventMask;
        public nint DoNotPropagateMask;
        public int OverrideRedirect;
        public nint Colormap;
        public nint Cursor;
    }

    [LibraryImport(LibX11)]
    public static partial nint XOpenDisplay(nint displayName);

    [LibraryImport(LibX11)]
    public static partial int XCloseDisplay(nint display);

    [LibraryImport(LibX11)]
    public static partial int XSync(nint display, [MarshalAs(UnmanagedType.Bool)] bool discard);

    [LibraryImport(LibX11, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint XInternAtom(nint display, string atomName, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

    [LibraryImport(LibX11)]
    public static partial int XChangeProperty(
        nint display,
        nint window,
        nint property,
        nint type,
        int format,
        int mode,
        nint[] data,
        int nElements);

    [LibraryImport(LibX11)]
    public static partial int XChangeWindowAttributes(
        nint display,
        nint window,
        nuint valueMask,
        ref XSetWindowAttributes attributes);

    [LibraryImport(LibX11)]
    public static partial int XMoveResizeWindow(nint display, nint window, int x, int y, uint width, uint height);

    [LibraryImport(LibX11)]
    public static partial int XRaiseWindow(nint display, nint window);

    [LibraryImport(LibXext)]
    public static partial void XShapeCombineRectangles(
        nint display,
        nint dest,
        int destKind,
        int xOff,
        int yOff,
        nint rectangles,
        int nRects,
        int op,
        int ordering);
}
