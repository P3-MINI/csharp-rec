using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace p3_rec;

public sealed class MainWindowViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly IUiDispatcher _dispatcher;
    private readonly IHostEnvironment _environment;
    private readonly TimeProvider _timeProvider;
    private readonly string? _logFilePath;
    private readonly bool _trayAvailable;
    private readonly bool _isMockMode;

    private IRecorderStatus _recorder;
    private Action<RecorderStateSnapshot>? _activeHandler;
    private long _recorderGeneration;
    private long _lastAppliedSequence = -1;
    private bool _stoppingRequested;
    private RecorderState _lastState;
    private int _totalRestartCount;
    private bool _disposed;

    private string _hostname;
    private string _elapsedText = "—";
    private string _statusText = "Initializing...";
    private StatusKind _statusKind = StatusKind.Busy;
    private string _errorMessage = string.Empty;
    private bool _isErrorVisible;
    private bool _isBusy = true;
    private bool _isCaptureNoticeVisible = true;
    private bool _isHideVisible = true;
    private bool _isHideEnabled = true;
    private bool _isRetryVisible;
    private bool _isStopEnabled = true;
    private string _stopButtonText = StopAndExitText;
    private string _stopButtonTooltip = StopAndExitTooltip;
    private string _hintText;
    private string _trayTooltip = "FairPlay — Initializing...";
    private string _trayMenuStatusText = "Status: Initializing...";
    private bool _isTimerActive = true;

    private const string StopAndExitText = "Stop & Exit";
    private const string StopAndExitTooltip = "Stop recording and exit FairPlay";
    private const string ExitText = "Exit";
    private const string ExitTooltip = "Exit FairPlay Recorder";

    public MainWindowViewModel(
        IRecorderStatus recorder,
        IUiDispatcher dispatcher,
        IHostEnvironment environment,
        bool trayAvailable = true,
        bool isMockMode = false,
        string? version = null,
        TimeProvider? timeProvider = null,
        string? logFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(environment);

        _recorder = recorder;
        _dispatcher = dispatcher;
        _environment = environment;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logFilePath = logFilePath;
        _trayAvailable = trayAvailable;
        _isMockMode = isMockMode;

        RecorderStateSnapshot initial = _recorder.GetSnapshot();
        Username = _recorder.Username;
        _hostname = initial.Hostname;
        VersionText = $"v{version ?? AppMetadata.Version}";
        HideButtonText = _trayAvailable ? "Hide to Tray" : "Minimize";
        _hintText = HideHint;
        WindowTitle = _isMockMode ? "[MOCK — NOT RECORDING] FairPlay Recorder" : "FairPlay Recorder";

        _lastState = initial.State;
        SubscribeToCurrentRecorder();
        ApplySnapshot(initial, notifyErrorTransition: false);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? ErrorTransitioned;

    public string WindowTitle { get; }
    public string Username { get; }
    public string VersionText { get; }
    public string HideButtonText { get; }
    public string CaptureNoticeText => "Screen video only • No audio";
    public string ErrorCalloutText => "Recording is NOT active. Please inform your TA.";

    public RecorderState State => _lastState;
    public bool TrayAvailable => _trayAvailable;
    public bool IsMockMode => _isMockMode;

    /// <summary>What the student must confirm before the app exits from the current state (Error included).</summary>
    public ExitConfirmationKind ExitConfirmation => _stoppingRequested
        ? ExitConfirmationKind.None
        : _lastState switch
        {
            RecorderState.Initializing => ExitConfirmationKind.CancelStartup,
            RecorderState.Recording or RecorderState.Restarting => ExitConfirmationKind.StopRecording,
            RecorderState.Error => ExitConfirmationKind.ExitWithoutRecording,
            _ => ExitConfirmationKind.None
        };

    public bool RequiresExitConfirmation => ExitConfirmation != ExitConfirmationKind.None;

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
        ExitConfirmationKind.ExitWithoutRecording => new(
            "Exit FairPlay?",
            "Exit without an active recording?",
            "Recording is NOT active. Make sure your TA has seen this error or click Retry instead.",
            "Stay Open",
            ExitText),
        _ => null
    };

    internal static bool IsActive(RecorderState state) =>
        state is RecorderState.Initializing or RecorderState.Recording or RecorderState.Restarting;

    private string HideHint => _trayAvailable ? "Closing hides to tray" : "Closing minimizes window";

    public string Hostname { get => _hostname; private set => SetField(ref _hostname, value); }
    public string ElapsedText { get => _elapsedText; private set => SetField(ref _elapsedText, value); }
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public StatusKind StatusKind { get => _statusKind; private set => SetField(ref _statusKind, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetField(ref _errorMessage, value); }
    public bool IsErrorVisible { get => _isErrorVisible; private set => SetField(ref _isErrorVisible, value); }
    public bool IsBusy { get => _isBusy; private set => SetField(ref _isBusy, value); }
    public bool IsCaptureNoticeVisible { get => _isCaptureNoticeVisible; private set => SetField(ref _isCaptureNoticeVisible, value); }
    public bool IsHideVisible { get => _isHideVisible; private set => SetField(ref _isHideVisible, value); }
    public bool IsHideEnabled { get => _isHideEnabled; private set => SetField(ref _isHideEnabled, value); }
    public bool IsRetryVisible { get => _isRetryVisible; private set => SetField(ref _isRetryVisible, value); }
    public bool IsStopEnabled { get => _isStopEnabled; private set => SetField(ref _isStopEnabled, value); }
    public string StopButtonText { get => _stopButtonText; private set => SetField(ref _stopButtonText, value); }
    public string StopButtonTooltip { get => _stopButtonTooltip; private set => SetField(ref _stopButtonTooltip, value); }
    public string HintText { get => _hintText; private set => SetField(ref _hintText, value); }
    public string TrayTooltip { get => _trayTooltip; private set => SetField(ref _trayTooltip, value); }
    public string TrayMenuStatusText { get => _trayMenuStatusText; private set => SetField(ref _trayMenuStatusText, value); }
    public bool IsTimerActive { get => _isTimerActive; private set => SetField(ref _isTimerActive, value); }

    public void ReplaceRecorder(IRecorderStatus newRecorder)
    {
        ArgumentNullException.ThrowIfNull(newRecorder);
        if (_disposed)
        {
            return;
        }

        UnsubscribeFromCurrentRecorder();
        _recorder = newRecorder;
        _recorderGeneration++;
        _lastAppliedSequence = -1;
        _stoppingRequested = false;

        SubscribeToCurrentRecorder();
        ApplySnapshot(_recorder.GetSnapshot(), notifyErrorTransition: false);
    }

    public void RefreshElapsed()
    {
        if (_disposed)
        {
            return;
        }

        ElapsedText = ElapsedTextFor(_lastState, _recorder.Elapsed);
    }

    private static string ElapsedTextFor(RecorderState state, TimeSpan elapsed) =>
        state == RecorderState.Initializing && elapsed == TimeSpan.Zero ? "—" : FormatElapsed(elapsed);

    public void MarkStoppingRequested()
    {
        _stoppingRequested = true;
        IsStopEnabled = false;
        IsHideEnabled = false;
        IsRetryVisible = false;
        OnConfirmationChanged();
    }

    public WindowCloseDecision EvaluateClosing(bool allowClose, bool isOsOrAppShutdown)
    {
        if (allowClose || isOsOrAppShutdown)
        {
            return WindowCloseDecision.AllowClose;
        }

        if (IsActive(_lastState))
        {
            return _trayAvailable ? WindowCloseDecision.HideToTray : WindowCloseDecision.Minimize;
        }

        return _lastState switch
        {
            RecorderState.Stopping => WindowCloseDecision.Cancel,
            RecorderState.Stopped => WindowCloseDecision.RequestExit,
            RecorderState.Error => WindowCloseDecision.ConfirmExitFromError,
            _ => WindowCloseDecision.AllowClose
        };
    }

    public string BuildDiagnosticSummary()
    {
        var lines = new List<string>
        {
            $"App: FairPlay Recorder {VersionText}{(_isMockMode ? " [MOCK]" : string.Empty)}",
            $"Time (UTC): {_timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)}",
            $"User: {Username}",
            $"Host: {Hostname}",
            $"OS: {RuntimeInformation.OSDescription} ({_environment.Platform})",
            $"TrayAvailable: {_trayAvailable}"
        };

        if (_environment.Platform == OSPlatform.Linux)
        {
            string session = _environment.GetEnvironmentVariable("XDG_SESSION_TYPE") ?? "(unset)";
            string desktop = _environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "(unset)";
            string display = _environment.GetEnvironmentVariable("DISPLAY") ?? "(unset)";
            string wayland = _environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "(unset)";
            lines.Add($"Display: XDG_SESSION_TYPE={session}, XDG_CURRENT_DESKTOP={desktop}, DISPLAY={display}, WAYLAND_DISPLAY={wayland}");
        }

        if (!string.IsNullOrWhiteSpace(_logFilePath))
        {
            lines.Add($"LogFile: {_logFilePath}");
        }

        lines.Add($"State: {_lastState} (restarts: {_totalRestartCount})");
        lines.Add($"Elapsed: {ElapsedText}");
        lines.Add($"Error: {(string.IsNullOrWhiteSpace(ErrorMessage) ? "(none)" : ErrorMessage)}");
        return string.Join(Environment.NewLine, lines);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnsubscribeFromCurrentRecorder();
    }

    private void SubscribeToCurrentRecorder()
    {
        long capturedGeneration = _recorderGeneration;
        Action<RecorderStateSnapshot> handler = snapshot =>
        {
            _dispatcher.Post(() =>
            {
                if (_disposed || capturedGeneration != _recorderGeneration)
                {
                    return;
                }

                ApplySnapshot(snapshot, notifyErrorTransition: true);
            });
        };

        _activeHandler = handler;
        _recorder.StateChanged += handler;
    }

    private void UnsubscribeFromCurrentRecorder()
    {
        if (_activeHandler is not null)
        {
            _recorder.StateChanged -= _activeHandler;
            _activeHandler = null;
        }
    }

    internal void ApplySnapshot(RecorderStateSnapshot snapshot, bool notifyErrorTransition)
    {
        // Reject out-of-order snapshots delivered after a newer transition already updated the UI.
        if (snapshot.Sequence <= _lastAppliedSequence)
        {
            return;
        }

        // Do not let an earlier active or late error snapshot overwrite UI after exit was requested.
        if (_stoppingRequested && (IsActive(snapshot.State) || snapshot.State == RecorderState.Error))
        {
            return;
        }

        _lastAppliedSequence = snapshot.Sequence;
        RecorderState previousState = _lastState;
        _lastState = snapshot.State;
        _totalRestartCount = snapshot.TotalRestartCount;
        Hostname = snapshot.Hostname;
        ElapsedText = ElapsedTextFor(snapshot.State, _recorder.Elapsed);

        Apply(DescribeState(snapshot));

        OnPropertyChanged(nameof(State));
        OnConfirmationChanged();

        if (notifyErrorTransition &&
            snapshot.State == RecorderState.Error &&
            previousState != RecorderState.Error)
        {
            ErrorTransitioned?.Invoke();
        }
    }

    /// <summary>Everything the window and tray show for one recorder state, decided in one place.</summary>
    private sealed record StatePresentation(
        StatusKind Kind,
        string StatusText,
        string TrayStatus,
        string TrayMenuStatus,
        string HintText,
        string ErrorMessage = "",
        bool IsBusy = false,
        bool IsCaptureNoticeVisible = true,
        bool IsHideVisible = true,
        bool IsHideEnabled = true,
        bool IsRetryVisible = false,
        bool IsStopEnabled = true,
        bool IsExitOnly = false,
        string? StopTooltipOverride = null,
        bool IsTimerActive = true);

    private StatePresentation DescribeState(RecorderStateSnapshot snapshot)
    {
        switch (snapshot.State)
        {
            case RecorderState.Recording:
                return new(
                    StatusKind.Recording,
                    _isMockMode ? "Recording (mock mode)" : "Recording in progress",
                    "Recording in progress",
                    _isMockMode ? "Recording (MOCK)" : "Recording in progress",
                    HideHint);

            case RecorderState.Restarting:
            {
                string attempt = snapshot.IsPlannedRestart
                    ? "display changed"
                    : snapshot.MaxRestartAttempts > 0
                        ? $"attempt {snapshot.ConsecutiveRestartAttempt} of {snapshot.MaxRestartAttempts}"
                        : $"attempt {snapshot.TotalRestartCount}";
                return new(
                    StatusKind.Busy,
                    $"Restarting recording ({attempt})...",
                    $"Restarting ({attempt})...",
                    $"Restarting ({attempt})...",
                    snapshot.IsPlannedRestart
                        ? "Screen layout changed — restarting capture..."
                        : "Temporary interruption — recovering automatically...",
                    IsBusy: true);
            }

            case RecorderState.Stopping:
                return new(
                    StatusKind.Busy,
                    "Stopping...",
                    "Stopping...",
                    "Stopping...",
                    "Saving recording, please wait...",
                    IsBusy: true,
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
                    HideHint,
                    IsBusy: true);
        }
    }

    private void Apply(StatePresentation p)
    {
        string mockPrefix = _isMockMode ? "[MOCK] " : string.Empty;
        StatusKind = p.Kind;
        StatusText = p.StatusText;
        ErrorMessage = p.ErrorMessage;
        IsErrorVisible = p.Kind == StatusKind.Error;
        IsBusy = p.IsBusy;
        IsCaptureNoticeVisible = p.IsCaptureNoticeVisible;
        IsHideVisible = p.IsHideVisible;
        IsHideEnabled = p.IsHideEnabled;
        IsRetryVisible = p.IsRetryVisible;
        IsStopEnabled = p.IsStopEnabled;
        StopButtonText = p.IsExitOnly ? ExitText : StopAndExitText;
        StopButtonTooltip = p.StopTooltipOverride ?? (p.IsExitOnly ? ExitTooltip : StopAndExitTooltip);
        HintText = p.HintText;
        TrayTooltip = $"{mockPrefix}FairPlay — {p.TrayStatus}";
        TrayMenuStatusText = $"Status: {p.TrayMenuStatus}";
        IsTimerActive = p.IsTimerActive;
    }

    private void OnConfirmationChanged()
    {
        OnPropertyChanged(nameof(ExitConfirmation));
        OnPropertyChanged(nameof(RequiresExitConfirmation));
    }

    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        int totalHours = (int)Math.Floor(elapsed.TotalHours);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{totalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}");
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        OnPropertyChanged(propertyName);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
