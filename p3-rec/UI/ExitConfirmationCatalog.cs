namespace p3_rec;

/// <summary>
/// Exam-facing exit and pause confirmation copy and window close policy, separated from reactive ViewModel plumbing.
/// </summary>
internal static class ExitConfirmationCatalog
{
    public const string StopAndExitText = "Stop & Exit";
    public const string ExitText = "Exit";

    public static ExitPrompt PausePrompt { get; } = new(
        "Pause Recording?",
        "Pause screen recording?",
        "Your screen will NOT be recorded while paused. Only pause if permitted by your TA.",
        "Keep Recording",
        "Pause");

    public static ExitConfirmationKind GetConfirmationKind(RecorderState state, bool stoppingRequested) =>
        stoppingRequested
            ? ExitConfirmationKind.None
            : state switch
            {
                RecorderState.Initializing => ExitConfirmationKind.CancelStartup,
                RecorderState.Recording or RecorderState.Restarting or RecorderState.Pausing => ExitConfirmationKind.StopRecording,
                RecorderState.Paused => ExitConfirmationKind.ExitWhilePaused,
                RecorderState.Error => ExitConfirmationKind.ExitWithoutRecording,
                _ => ExitConfirmationKind.None
            };

    /// <summary>Exam-facing wording of the exit confirmation; null when no confirmation is needed.</summary>
    public static ExitPrompt? GetExitPrompt(ExitConfirmationKind kind) => kind switch
    {
        ExitConfirmationKind.CancelStartup => new(
            "Cancel Startup?",
            "Cancel initialization and exit FairPlay?",
            "FairPlay is still connecting to the recording server.",
            "Keep Waiting",
            StopAndExitText),
        ExitConfirmationKind.StopRecording => new(
            "Stop Recording?",
            "Stop recording and exit FairPlay?",
            "Only stop recording when your lab or exam is finished.",
            "Keep Recording",
            StopAndExitText),
        ExitConfirmationKind.ExitWhilePaused => new(
            "Exit FairPlay?",
            "Recording is paused. Exit FairPlay?",
            "Only exit when your lab or exam is finished, or click Resume to continue recording.",
            "Stay Open",
            ExitText),
        ExitConfirmationKind.ExitWithoutRecording => new(
            "Exit FairPlay?",
            "Exit without an active recording?",
            "Recording is NOT active. Make sure your TA has seen this error or click Retry instead.",
            "Stay Open",
            ExitText),
        _ => null
    };

    public static WindowCloseDecision EvaluateClosing(
        RecorderState state,
        bool trayAvailable,
        bool allowClose,
        bool isOsOrAppShutdown)
    {
        if (allowClose || isOsOrAppShutdown)
        {
            return WindowCloseDecision.AllowClose;
        }

        if (state.IsActive())
        {
            return trayAvailable ? WindowCloseDecision.HideToTray : WindowCloseDecision.Minimize;
        }

        return state switch
        {
            RecorderState.Ready or RecorderState.Stopped => WindowCloseDecision.RequestExit,
            RecorderState.Pausing or RecorderState.Stopping => WindowCloseDecision.Cancel,
            RecorderState.Paused or RecorderState.Error => WindowCloseDecision.ConfirmExit,
            _ => WindowCloseDecision.AllowClose
        };
    }
}
