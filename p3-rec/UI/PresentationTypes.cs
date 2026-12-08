namespace p3_rec;

public enum WindowCloseDecision
{
    AllowClose,
    HideToTray,
    Minimize,
    Cancel,
    RequestExit,
    ConfirmExitFromError
}

/// <summary>Presentation-neutral status category; the view maps it to colours and icons.</summary>
public enum StatusKind
{
    Busy,
    Recording,
    Error,
    Stopped
}

/// <summary>Which confirmation the student sees before the app exits.</summary>
public enum ExitConfirmationKind
{
    None,
    CancelStartup,
    StopRecording,
    ExitWithoutRecording
}

/// <summary>Text of an exit confirmation dialog.</summary>
public sealed record ExitPrompt(string Title, string Heading, string Detail, string KeepLabel, string ExitLabel);
