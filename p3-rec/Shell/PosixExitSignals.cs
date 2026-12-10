using System.Runtime.InteropServices;

namespace p3_rec;

/// <summary>
/// Turns SIGTERM/SIGHUP/SIGINT (logout, terminal close, Ctrl+C) into a graceful exit request so the
/// recording is flushed. While that exit runs, further signals are swallowed too, so a second SIGTERM
/// (terminal closed, then logind) cannot kill the process mid-save. Keep it alive until the save is done;
/// SIGKILL remains the hard stop.
/// </summary>
internal sealed class PosixExitSignals : IDisposable
{
    private readonly List<PosixSignalRegistration> _registrations = [];

    public PosixExitSignals(Func<bool> isAlreadyExiting, Action requestExit)
    {
        ArgumentNullException.ThrowIfNull(isAlreadyExiting);
        ArgumentNullException.ThrowIfNull(requestExit);

        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            foreach (PosixSignal signal in (PosixSignal[])[PosixSignal.SIGTERM, PosixSignal.SIGHUP, PosixSignal.SIGINT])
            {
                _registrations.Add(PosixSignalRegistration.Create(signal, ctx =>
                {
                    ctx.Cancel = true;
                    if (!isAlreadyExiting())
                    {
                        requestExit();
                    }
                }));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (PosixSignalRegistration registration in _registrations)
        {
            registration.Dispose();
        }

        _registrations.Clear();
    }
}
