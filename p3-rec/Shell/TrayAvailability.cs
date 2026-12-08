using System.Runtime.InteropServices;
using Tmds.DBus.Protocol;

namespace p3_rec;

internal static class TrayAvailability
{
    private const string StatusNotifierWatcher = "org.kde.StatusNotifierWatcher";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1);

    private static readonly string[] LinuxDesktopsWithStatusNotifierHost =
        ["KDE", "Cinnamon", "LXQt", "Budgie", "ubuntu"];

    /// <summary>
    /// Windows and macOS always have a tray. On Linux the tray works only when a StatusNotifier host is running,
    /// so ask the session bus; a stock GNOME or an Ubuntu with the AppIndicator extension disabled has none, and
    /// "Hide to Tray" there would hide the window with no way back. Only when the bus cannot be asked does the
    /// desktop name decide.
    /// </summary>
    public static bool Detect(IHostEnvironment environment, Func<bool?>? probeStatusNotifierHost = null)
    {
        ArgumentNullException.ThrowIfNull(environment);

        if (environment.Platform == OSPlatform.Windows || environment.Platform == OSPlatform.OSX)
        {
            return true;
        }

        bool? hostRunning = (probeStatusNotifierHost ?? ProbeSessionBus)();
        if (hostRunning is bool known)
        {
            return known;
        }

        string? desktop = environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
        return !string.IsNullOrWhiteSpace(desktop) &&
               LinuxDesktopsWithStatusNotifierHost.Any(name => desktop.Contains(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns whether the StatusNotifierWatcher name is owned, or null when the bus could not be asked.</summary>
    private static bool? ProbeSessionBus()
    {
        try
        {
            Task<bool> probe = Task.Run(NameHasOwnerAsync);
            return probe.Wait(ProbeTimeout) ? probe.Result : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> NameHasOwnerAsync()
    {
        string? address = Address.Session;
        if (string.IsNullOrWhiteSpace(address))
        {
            throw new InvalidOperationException("No D-Bus session bus.");
        }

        using var connection = new Connection(address);
        await connection.ConnectAsync().ConfigureAwait(false);

        MessageBuffer message;
        using (MessageWriter writer = connection.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: "org.freedesktop.DBus",
                path: "/org/freedesktop/DBus",
                @interface: "org.freedesktop.DBus",
                member: "NameHasOwner",
                signature: "s");
            writer.WriteString(StatusNotifierWatcher);
            message = writer.CreateMessage();
        }

        return await connection.CallMethodAsync(
            message,
            static (Message reply, object? _) => reply.GetBodyReader().ReadBool(),
            null).ConfigureAwait(false);
    }
}
