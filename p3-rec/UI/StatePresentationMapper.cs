namespace p3_rec;

/// <summary>Everything the window and tray show for one recorder state, decided in one place.</summary>
internal sealed record StatePresentation(
    StatusKind Kind,
    string StatusText,
    string TrayStatus,
    string TrayMenuStatus,
    string HintText,
    string ErrorMessage = "",
    bool IsBusy = false,
    bool IsCaptureNoticeVisible = true,
    bool IsStartVisible = false,
    bool IsResumeVisible = false,
    bool IsPauseVisible = false,
    bool IsPauseEnabled = false,
    bool IsHideVisible = true,
    bool IsHideEnabled = true,
    bool IsRetryVisible = false,
    bool IsStopEnabled = true,
    bool IsExitOnly = false,
    string? StopTooltipOverride = null,
    TrayRecordAction TrayRecordAction = TrayRecordAction.None,
    bool IsTimerActive = true);

internal static class StatePresentationMapper
{
    public static string? TrayActionLabelFor(TrayRecordAction action) => action switch
    {
        TrayRecordAction.Start => "Start Recording",
        TrayRecordAction.Pause => "Pause Recording",
        TrayRecordAction.Resume => "Resume Recording",
        _ => null
    };

    public static StatePresentation Describe(RecorderStateSnapshot snapshot, bool isMockMode, string hideHint)
    {
        switch (snapshot.State)
        {
            case RecorderState.Ready:
                return new(
                    StatusKind.Ready,
                    isMockMode ? "Ready to record (mock mode)" : "Ready to record",
                    "Ready to record",
                    isMockMode ? "Ready (MOCK)" : "Ready",
                    "Click Start to begin recording",
                    IsStartVisible: true,
                    IsHideVisible: false,
                    IsHideEnabled: false,
                    IsExitOnly: true,
                    TrayRecordAction: TrayRecordAction.Start,
                    IsTimerActive: false);

            case RecorderState.Recording:
                return new(
                    StatusKind.Recording,
                    isMockMode ? "Recording (mock mode)" : "Recording in progress",
                    "Recording in progress",
                    isMockMode ? "Recording (MOCK)" : "Recording in progress",
                    hideHint,
                    IsPauseVisible: true,
                    IsPauseEnabled: true,
                    TrayRecordAction: TrayRecordAction.Pause);

            case RecorderState.Restarting:
            {
                string attempt = snapshot.IsPlannedRestart
                    ? "display changed"
                    : snapshot.MaxRestartAttempts > 0
                        ? $"attempt {snapshot.ConsecutiveRestartAttempt} of {snapshot.MaxRestartAttempts}"
                        : $"attempt {snapshot.TotalRestartCount}";
                return new(
                    StatusKind.Busy,
                    $"Restarting ({attempt})...",
                    $"Restarting ({attempt})...",
                    $"Restarting ({attempt})...",
                    snapshot.IsPlannedRestart
                        ? "Display changed — restarting..."
                        : "Interrupted — recovering...",
                    IsBusy: true,
                    IsPauseVisible: true,
                    IsPauseEnabled: true,
                    TrayRecordAction: TrayRecordAction.Pause);
            }

            case RecorderState.Pausing:
                return new(
                    StatusKind.Busy,
                    "Pausing...",
                    "Pausing...",
                    "Pausing...",
                    "Saving recording segment, please wait...",
                    IsBusy: true,
                    IsCaptureNoticeVisible: false,
                    IsPauseVisible: true,
                    IsPauseEnabled: false,
                    IsHideEnabled: false,
                    IsStopEnabled: false,
                    StopTooltipOverride: "Pausing recording...",
                    IsTimerActive: false);

            case RecorderState.Paused:
                return new(
                    StatusKind.Paused,
                    isMockMode ? "Recording paused (mock mode)" : "Recording paused",
                    "Paused",
                    isMockMode ? "Paused (MOCK)" : "Paused",
                    "Recording is paused — click Resume to continue",
                    IsCaptureNoticeVisible: false,
                    IsResumeVisible: true,
                    IsHideVisible: false,
                    IsHideEnabled: false,
                    IsExitOnly: true,
                    TrayRecordAction: TrayRecordAction.Resume,
                    IsTimerActive: false);

            case RecorderState.Stopping:
                return new(
                    StatusKind.Busy,
                    "Stopping...",
                    "Stopping...",
                    "Stopping...",
                    "Saving recording, please wait...",
                    IsBusy: true,
                    IsCaptureNoticeVisible: false,
                    IsHideVisible: false,
                    IsHideEnabled: false,
                    IsStopEnabled: false,
                    StopTooltipOverride: "Stopping recording...",
                    IsTimerActive: false);

            case RecorderState.Stopped:
                return new(
                    StatusKind.Stopped,
                    "Recording stopped",
                    "Stopped",
                    "Stopped",
                    string.Empty,
                    IsCaptureNoticeVisible: false,
                    IsHideVisible: false,
                    IsHideEnabled: false,
                    IsExitOnly: true,
                    IsTimerActive: false);

            case RecorderState.Error:
                return new(
                    StatusKind.Error,
                    "Recording error",
                    "Recording error",
                    "Error (NOT recording)",
                    "Show this error to your TA, or click Retry",
                    ErrorMessage: snapshot.ErrorMessage ?? "Unknown error",
                    IsCaptureNoticeVisible: false,
                    IsHideVisible: false,
                    IsHideEnabled: false,
                    IsRetryVisible: true,
                    IsExitOnly: true,
                    IsTimerActive: false);

            default:
                return new(
                    StatusKind.Busy,
                    "Initializing...",
                    "Initializing...",
                    "Initializing...",
                    hideHint,
                    IsBusy: true);
        }
    }
}
