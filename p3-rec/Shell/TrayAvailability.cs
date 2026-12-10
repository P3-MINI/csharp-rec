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

    /// <summary>Returns whether a StatusNotifier host is active, or null when the bus could not be asked.</summary>
    private static bool? ProbeSessionBus()
    {
        try
        {
            var cts = new CancellationTokenSource(ProbeTimeout);
            CancellationToken token = cts.Token;
            Task<bool> probe = Task.Run(() => IsStatusNotifierHostAvailableAsync(token), CancellationToken.None);
            // Dispose cts only after probe finishes so a timed-out task never hits ObjectDisposedException.
            AsyncCleanup.ObserveFaultAndDispose(probe, cts);
            if (!probe.Wait(ProbeTimeout))
            {
                try
                {
                    cts.Cancel();
                }
                catch
                {
                    // Ignore if already disposed by completion continuation.
                }

                return null;
            }

            return probe.Result;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> IsStatusNotifierHostAvailableAsync(CancellationToken cancellationToken)
    {
        string? address = Address.Session;
        if (string.IsNullOrWhiteSpace(address))
        {
            // Avalonia's Linux tray requires a D-Bus session bus; without one, no tray icon can register.
            return false;
        }

        using var connection = new Connection(address);
        // Aborting a hung connect/call on timeout disposes the underlying socket cleanly.
        using CancellationTokenRegistration cancelRegistration = cancellationToken.Register(
            static state =>
            {
                try
                {
                    ((Connection)state!).Dispose();
                }
                catch
                {
                    // Ignore dispose race.
                }
            },
            connection);

        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            // Unreachable session bus means Avalonia's DBusTrayIconImpl cannot connect either.
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();

        MessageBuffer nameCheck;
        using (MessageWriter writer = connection.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: "org.freedesktop.DBus",
                path: "/org/freedesktop/DBus",
                @interface: "org.freedesktop.DBus",
                member: "NameHasOwner",
                signature: "s");
            writer.WriteString(StatusNotifierWatcher);
            nameCheck = writer.CreateMessage();
        }

        bool watcherOwned = await connection.CallMethodAsync(
            nameCheck,
            static (Message reply, object? _) => reply.GetBodyReader().ReadBool(),
            null).ConfigureAwait(false);

        if (!watcherOwned)
        {
            return false;
        }

        // Also check IsStatusNotifierHostRegistered when exposed; a watcher without a host cannot display icons.
        try
        {
            MessageBuffer hostProp;
            using (MessageWriter writer = connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: StatusNotifierWatcher,
                    path: "/StatusNotifierWatcher",
                    @interface: "org.freedesktop.DBus.Properties",
                    member: "Get",
                    signature: "ss");
                writer.WriteString(StatusNotifierWatcher);
                writer.WriteString("IsStatusNotifierHostRegistered");
                hostProp = writer.CreateMessage();
            }

            return await connection.CallMethodAsync(
                hostProp,
                static (Message reply, object? _) =>
                {
                    Reader reader = reply.GetBodyReader();
                    return reader.ReadVariantValue().GetBool();
                },
                null).ConfigureAwait(false);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            // Watcher exists even if the optional property query is unsupported; never treat a timeout as true.
            return true;
        }
    }
}
