namespace p3_rec;

public enum WindowCloseDecision
{
    AllowClose,
    HideToTray,
    Minimize,
    Cancel,
    RequestExit,
    ConfirmExit
}

/// <summary>Presentation-neutral status category; the view maps it to colours and icons.</summary>
public enum StatusKind
{
    Ready,
    Busy,
    Recording,
    Paused,
    Error,
    Stopped
}

/// <summary>Primary recording action exposed in the tray menu for the current state.</summary>
public enum TrayRecordAction
{
    None,
    Start,
    Pause,
    Resume
}

/// <summary>Which confirmation the student sees before the app exits.</summary>
public enum ExitConfirmationKind
{
    None,
    CancelStartup,
    StopRecording,
    ExitWhilePaused,
    ExitWithoutRecording
}

/// <summary>Text of a modal confirmation dialog (exit or pause).</summary>
public sealed record ExitPrompt(string Title, string Heading, string Detail, string KeepLabel, string ExitLabel);
