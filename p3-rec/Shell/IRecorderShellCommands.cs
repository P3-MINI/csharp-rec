namespace p3_rec;

/// <summary>Shell-level commands invoked by the main window and tray menu.</summary>
public interface IRecorderShellCommands
{
    Task RequestStartAsync();
    Task RequestPauseAsync();
    Task RequestResumeAsync();
    Task RequestRetryAsync();
    Task RequestExitAsync(bool requireConfirmation);
}
