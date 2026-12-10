using Avalonia.Controls;

namespace p3_rec;

/// <summary>
/// Registers a Windows shutdown block reason while recording is active so Windows shows why logout
/// is briefly delayed while FairPlay flushes the recording.
/// </summary>
internal static class WindowsShutdownBlocker
{
    private const string Reason = "Saving FairPlay screen recording...";

    public static void SetActive(Window? window, bool active)
    {
        if (!OperatingSystem.IsWindows() || window is null)
        {
            return;
        }

        try
        {
            nint hwnd = window.TryGetPlatformHandle()?.Handle ?? nint.Zero;
            if (hwnd == nint.Zero)
            {
                return;
            }

            if (active)
            {
                Win32.ShutdownBlockReasonCreate(hwnd, Reason);
            }
            else
            {
                Win32.ShutdownBlockReasonDestroy(hwnd);
            }
        }
        catch
        {
            // Best-effort only.
        }
    }
}
