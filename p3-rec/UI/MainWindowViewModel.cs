using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace p3_rec;

public sealed class MainWindowViewModel : INotifyPropertyChanged, IDisposable
{
    private const string StopAndExitTooltip = "Stop recording and exit FairPlay";
    private const string ExitTooltip = "Exit FairPlay Recorder";

    private readonly IUiDispatcher _dispatcher;
    private readonly IHostEnvironment _environment;
    private readonly TimeProvider _timeProvider;
    private readonly string? _logFilePath;
    private readonly bool _isMockMode;
    private bool _trayAvailable;

    private IRecorderStatus _recorder;
    private Action<RecorderStateSnapshot>? _activeHandler;
    private long _recorderGeneration;
    private long _lastAppliedSequence = -1;
    private bool _stoppingRequested;
    private RecorderState _lastState;
    private int _totalRestartCount;
    private bool _disposed;

    private string _hostname;
    private string _hideButtonText;
    private string _elapsedText = "—";
    private string _statusText = "Ready to record";
    private StatusKind _statusKind = StatusKind.Ready;
    private string _errorMessage = string.Empty;
    private bool _isErrorVisible;
    private bool _isBusy;
    private bool _isCaptureNoticeVisible = true;
    private bool _isStartVisible = true;
    private bool _isResumeVisible;
    private bool _isPauseVisible;
    private bool _isPauseEnabled;
    private bool _isHideVisible;
    private bool _isHideEnabled;
    private bool _isRetryVisible;
    private bool _isStopEnabled = true;
    private string _stopButtonText = ExitConfirmationCatalog.ExitText;
    private string _stopButtonTooltip = ExitTooltip;
    private string _hintText;
    private string _trayTooltip = "FairPlay — Ready to record";
    private string _trayMenuStatusText = "Status: Ready";
    private TrayRecordAction _trayRecordAction = TrayRecordAction.Start;
    private string? _trayRecordActionText = "Start Recording";
    private bool _isTimerActive;
    private bool _isBorderEnabled;

    public MainWindowViewModel(
        IRecorderStatus recorder,
        IUiDispatcher dispatcher,
        IHostEnvironment environment,
        bool trayAvailable = true,
        bool isMockMode = false,
        string? version = null,
        TimeProvider? timeProvider = null,
        string? logFilePath = null,
        bool borderOverlaySupported = true,
        bool borderEnabled = true)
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
        IsBorderOverlaySupported = borderOverlaySupported;
        _isBorderEnabled = borderOverlaySupported && borderEnabled;

        RecorderStateSnapshot initial = _recorder.GetSnapshot();
        Username = _recorder.Username;
        _hostname = initial.Hostname;
        VersionText = $"v{version ?? AppMetadata.Version}";
        _hideButtonText = _trayAvailable ? "Hide to Tray" : "Minimize";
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
    public string HideButtonText { get => _hideButtonText; private set => SetField(ref _hideButtonText, value); }
    public string CaptureNoticeText => "Screen video only • No audio";
    public string ErrorCalloutText => "Recording is NOT active. Please inform your TA.";

    public RecorderState State => _lastState;
    public bool TrayAvailable => _trayAvailable;
    public bool IsMockMode => _isMockMode;
    public bool IsBorderOverlaySupported { get; }
    public bool IsBorderEnabled { get => _isBorderEnabled; set => SetField(ref _isBorderEnabled, value); }

    /// <summary>What the student must confirm before the app exits from the current state (Error and Paused included).</summary>
    public ExitConfirmationKind ExitConfirmation =>
        ExitConfirmationCatalog.GetConfirmationKind(_lastState, _stoppingRequested);

    public bool RequiresExitConfirmation => ExitConfirmation != ExitConfirmationKind.None;

    public bool CanPause => !_stoppingRequested && _lastState is RecorderState.Recording or RecorderState.Restarting;

    /// <summary>Falls back from hide-to-tray to minimize when tray registration fails at runtime.</summary>
    public void DisableTray()
    {
        if (!_trayAvailable)
        {
            return;
        }

        _trayAvailable = false;
        OnPropertyChanged(nameof(TrayAvailable));
        HideButtonText = "Minimize";
        if (!_stoppingRequested && _lastState is RecorderState.Initializing or RecorderState.Recording)
        {
            HintText = HideHint;
        }
    }

    private string HideHint => _trayAvailable ? "Closing hides to tray" : "Closing minimizes window";

    public string Hostname { get => _hostname; private set => SetField(ref _hostname, value); }
    public string ElapsedText { get => _elapsedText; private set => SetField(ref _elapsedText, value); }
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public StatusKind StatusKind { get => _statusKind; private set => SetField(ref _statusKind, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetField(ref _errorMessage, value); }
    public bool IsErrorVisible { get => _isErrorVisible; private set => SetField(ref _isErrorVisible, value); }
    public bool IsBusy { get => _isBusy; private set => SetField(ref _isBusy, value); }
    public bool IsCaptureNoticeVisible { get => _isCaptureNoticeVisible; private set => SetField(ref _isCaptureNoticeVisible, value); }
    public bool IsStartVisible { get => _isStartVisible; private set => SetField(ref _isStartVisible, value); }
    public bool IsResumeVisible { get => _isResumeVisible; private set => SetField(ref _isResumeVisible, value); }
    public bool IsPauseVisible { get => _isPauseVisible; private set => SetField(ref _isPauseVisible, value); }
    public bool IsPauseEnabled { get => _isPauseEnabled; private set => SetField(ref _isPauseEnabled, value); }
    public bool IsHideVisible { get => _isHideVisible; private set => SetField(ref _isHideVisible, value); }
    public bool IsHideEnabled { get => _isHideEnabled; private set => SetField(ref _isHideEnabled, value); }
    public bool IsRetryVisible { get => _isRetryVisible; private set => SetField(ref _isRetryVisible, value); }
    public bool IsStopEnabled { get => _isStopEnabled; private set => SetField(ref _isStopEnabled, value); }
    public string StopButtonText { get => _stopButtonText; private set => SetField(ref _stopButtonText, value); }
    public string StopButtonTooltip { get => _stopButtonTooltip; private set => SetField(ref _stopButtonTooltip, value); }
    public string HintText { get => _hintText; private set => SetField(ref _hintText, value); }
    public string TrayTooltip { get => _trayTooltip; private set => SetField(ref _trayTooltip, value); }
    public string TrayMenuStatusText { get => _trayMenuStatusText; private set => SetField(ref _trayMenuStatusText, value); }
    public TrayRecordAction TrayRecordAction { get => _trayRecordAction; private set => SetField(ref _trayRecordAction, value); }
    public string? TrayRecordActionText { get => _trayRecordActionText; private set => SetField(ref _trayRecordActionText, value); }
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

    public void MarkStoppingRequested()
    {
        _stoppingRequested = true;
        IsStartVisible = false;
        IsResumeVisible = false;
        IsPauseEnabled = false;
        IsStopEnabled = false;
        IsHideEnabled = false;
        IsRetryVisible = false;
        TrayRecordAction = TrayRecordAction.None;
        TrayRecordActionText = null;
        OnConfirmationChanged();
    }

    public WindowCloseDecision EvaluateClosing(bool allowClose, bool isOsOrAppShutdown) =>
        ExitConfirmationCatalog.EvaluateClosing(_lastState, _trayAvailable, allowClose, isOsOrAppShutdown);

    public string BuildDiagnosticSummary() =>
        DiagnosticSummaryBuilder.Build(
            new DiagnosticContext(
                VersionText,
                _isMockMode,
                Username,
                Hostname,
                _trayAvailable,
                _logFilePath,
                _lastState,
                _totalRestartCount,
                ElapsedText,
                ErrorMessage),
            _environment,
            _timeProvider);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnsubscribeFromCurrentRecorder();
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

    internal void ApplySnapshot(RecorderStateSnapshot snapshot, bool notifyErrorTransition)
    {
        // Reject out-of-order snapshots delivered after a newer transition already updated the UI.
        if (snapshot.Sequence <= _lastAppliedSequence)
        {
            return;
        }

        // Do not let non-shutdown snapshots overwrite UI after exit was requested.
        if (_stoppingRequested && snapshot.State is not (RecorderState.Stopping or RecorderState.Stopped))
        {
            return;
        }

        _lastAppliedSequence = snapshot.Sequence;
        RecorderState previousState = _lastState;
        _lastState = snapshot.State;
        _totalRestartCount = snapshot.TotalRestartCount;
        Hostname = snapshot.Hostname;
        ElapsedText = ElapsedTextFor(snapshot.State, _recorder.Elapsed);

        Apply(StatePresentationMapper.Describe(snapshot, _isMockMode, HideHint));

        OnPropertyChanged(nameof(State));
        OnConfirmationChanged();

        if (notifyErrorTransition &&
            snapshot.State == RecorderState.Error &&
            previousState != RecorderState.Error)
        {
            ErrorTransitioned?.Invoke();
        }
    }

    private static string ElapsedTextFor(RecorderState state, TimeSpan elapsed) =>
        state is RecorderState.Ready or RecorderState.Initializing && elapsed == TimeSpan.Zero
            ? "—"
            : FormatElapsed(elapsed);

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

    private void Apply(StatePresentation p)
    {
        string mockPrefix = _isMockMode ? "[MOCK] " : string.Empty;
        StatusKind = p.Kind;
        StatusText = p.StatusText;
        ErrorMessage = p.ErrorMessage;
        IsErrorVisible = p.Kind == StatusKind.Error;
        IsBusy = p.IsBusy;
        IsCaptureNoticeVisible = p.IsCaptureNoticeVisible;
        IsStartVisible = p.IsStartVisible;
        IsResumeVisible = p.IsResumeVisible;
        IsPauseVisible = p.IsPauseVisible;
        IsPauseEnabled = p.IsPauseEnabled;
        IsHideVisible = p.IsHideVisible;
        IsHideEnabled = p.IsHideEnabled;
        IsRetryVisible = p.IsRetryVisible;
        IsStopEnabled = p.IsStopEnabled;
        StopButtonText = p.IsExitOnly ? ExitConfirmationCatalog.ExitText : ExitConfirmationCatalog.StopAndExitText;
        StopButtonTooltip = p.StopTooltipOverride ?? (p.IsExitOnly ? ExitTooltip : StopAndExitTooltip);
        HintText = p.HintText;
        TrayTooltip = $"{mockPrefix}FairPlay — {p.TrayStatus}";
        TrayMenuStatusText = $"Status: {p.TrayMenuStatus}";
        TrayRecordAction = p.TrayRecordAction;
        TrayRecordActionText = StatePresentationMapper.TrayActionLabelFor(p.TrayRecordAction);
        IsTimerActive = p.IsTimerActive;
    }

    private void OnConfirmationChanged()
    {
        OnPropertyChanged(nameof(ExitConfirmation));
        OnPropertyChanged(nameof(RequiresExitConfirmation));
        OnPropertyChanged(nameof(CanPause));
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
