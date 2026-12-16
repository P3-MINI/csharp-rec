using System.Runtime.InteropServices;
using p3_rec;
using Xunit;

namespace p3_rec.Tests;

public sealed class MainWindowViewModelTests
{
    private sealed class StubRecorder : IRecorderStatus
    {
        private long _seq;
        private RecorderStateSnapshot _snapshot = new(0, RecorderState.Initializing, "lab-01", 0, 4, 0, null);

        public string Username => "student1";
        public TimeSpan Elapsed { get; set; } = TimeSpan.Zero;

        public event Action<RecorderStateSnapshot>? StateChanged;

        public RecorderStateSnapshot GetSnapshot() => _snapshot;

        public RecorderStateSnapshot Push(
            RecorderState state,
            int consecutiveAttempt = 0,
            int totalRestarts = 0,
            string? error = null,
            string hostname = "lab-01")
        {
            _seq++;
            _snapshot = new RecorderStateSnapshot(_seq, state, hostname, consecutiveAttempt, 4, totalRestarts, error);
            StateChanged?.Invoke(_snapshot);
            return _snapshot;
        }

        public void EmitRaw(RecorderStateSnapshot snapshot) => StateChanged?.Invoke(snapshot);

    }

    [Fact]
    public void ViewModel_ProjectsAllStatesAndShowsConsecutiveAttemptWithinBounds()
    {
        var stub = new StubRecorder();
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        using var vm = new MainWindowViewModel(
            stub,
            new ImmediateUiDispatcher(),
            trayAvailable: true,
            isMockMode: false,
            version: "2.0.0",
            environment: env);

        int errorTransitions = 0;
        vm.ErrorTransitioned += () => errorTransitions++;

        Assert.Equal("FairPlay Recorder", vm.WindowTitle);
        Assert.Equal("v2.0.0", vm.VersionText);
        Assert.Equal("—", vm.ElapsedText);
        Assert.True(vm.IsBusy);
        Assert.True(vm.RequiresExitConfirmation);

        stub.Elapsed = TimeSpan.FromMinutes(12);
        stub.Push(RecorderState.Recording, hostname: "lab-remote");
        Assert.Equal("Recording in progress", vm.StatusText);
        Assert.Equal("00:12:00", vm.ElapsedText);
        Assert.False(vm.IsBusy);
        Assert.True(vm.IsTimerActive);
        Assert.False(vm.IsRetryVisible);

        // Even with 5 total restarts after a stability reset, UI must show consecutive "attempt 1 of 4".
        stub.Push(RecorderState.Restarting, consecutiveAttempt: 1, totalRestarts: 5);
        Assert.Contains("attempt 1 of 4", vm.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("attempt 5 of 4", vm.StatusText, StringComparison.Ordinal);
        Assert.True(vm.IsBusy);
        Assert.True(vm.RequiresExitConfirmation);

        stub.Push(RecorderState.Stopping);
        Assert.Equal("Stopping...", vm.StatusText);
        Assert.True(vm.IsBusy);
        Assert.False(vm.IsStopEnabled);
        Assert.False(vm.RequiresExitConfirmation);

        stub.Push(RecorderState.Error, totalRestarts: 5, error: "Network share dropped");
        Assert.Equal("Recording error", vm.StatusText);
        Assert.True(vm.IsErrorVisible);
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsCaptureNoticeVisible);
        Assert.True(vm.IsRetryVisible);
        Assert.False(vm.IsHideVisible);
        Assert.False(vm.IsTimerActive);
        Assert.Equal("Exit", vm.StopButtonText);
        Assert.Equal("Exit FairPlay Recorder", vm.StopButtonTooltip);
        Assert.Contains("TA", vm.HintText, StringComparison.Ordinal);
        Assert.Equal(ExitConfirmationKind.ExitWithoutRecording, vm.ExitConfirmation);
        Assert.Equal(1, errorTransitions);

        // Repeated error update should not re-trigger ErrorTransitioned.
        stub.Push(RecorderState.Error, totalRestarts: 5, error: "Network share dropped");
        Assert.Equal(1, errorTransitions);

        stub.Push(RecorderState.Stopped);
        Assert.False(vm.IsErrorVisible);
        Assert.False(vm.IsHideVisible);
        Assert.Equal("Exit", vm.StopButtonText);
    }

    [Fact]
    public void ViewModel_PlannedDisplayChangeRestart_ShowsDisplayChangedInsteadOfAttemptCounter()
    {
        var stub = new StubRecorder();
        using var vm = new MainWindowViewModel(stub, new ImmediateUiDispatcher(), new FakeHostEnvironment());

        stub.EmitRaw(new RecorderStateSnapshot(1, RecorderState.Recording, "lab-01", 0, 8, 0, null));
        stub.EmitRaw(new RecorderStateSnapshot(2, RecorderState.Restarting, "lab-01", 0, 8, 0, null, IsPlannedRestart: true));

        Assert.Equal("Restarting (display changed)...", vm.StatusText);
        Assert.Equal(StatusKind.Busy, vm.StatusKind);
        Assert.Contains("Display changed", vm.HintText, StringComparison.Ordinal);
        Assert.False(vm.IsErrorVisible);

        stub.EmitRaw(new RecorderStateSnapshot(3, RecorderState.Restarting, "lab-01", 1, 8, 1, null));
        Assert.Equal("Restarting (attempt 1 of 8)...", vm.StatusText);
    }

    [Theory]
    [InlineData(RecorderState.Ready, StatusKind.Ready)]
    [InlineData(RecorderState.Initializing, StatusKind.Busy)]
    [InlineData(RecorderState.Recording, StatusKind.Recording)]
    [InlineData(RecorderState.Restarting, StatusKind.Busy)]
    [InlineData(RecorderState.Pausing, StatusKind.Busy)]
    [InlineData(RecorderState.Paused, StatusKind.Paused)]
    [InlineData(RecorderState.Stopping, StatusKind.Busy)]
    [InlineData(RecorderState.Stopped, StatusKind.Stopped)]
    [InlineData(RecorderState.Error, StatusKind.Error)]
    public void ViewModel_MapsEveryRecorderStateToStatusKind(RecorderState state, StatusKind expected)
    {
        var stub = new StubRecorder();
        using var vm = new MainWindowViewModel(stub, new ImmediateUiDispatcher(), new FakeHostEnvironment());

        stub.Push(state);

        Assert.Equal(expected, vm.StatusKind);
    }

    [Theory]
    [InlineData(RecorderState.Ready, ExitConfirmationKind.None)]
    [InlineData(RecorderState.Initializing, ExitConfirmationKind.CancelStartup)]
    [InlineData(RecorderState.Recording, ExitConfirmationKind.StopRecording)]
    [InlineData(RecorderState.Restarting, ExitConfirmationKind.StopRecording)]
    [InlineData(RecorderState.Pausing, ExitConfirmationKind.StopRecording)]
    [InlineData(RecorderState.Paused, ExitConfirmationKind.ExitWhilePaused)]
    [InlineData(RecorderState.Error, ExitConfirmationKind.ExitWithoutRecording)]
    [InlineData(RecorderState.Stopped, ExitConfirmationKind.None)]
    public void ViewModel_ExitConfirmationCoversErrorState(RecorderState state, ExitConfirmationKind expected)
    {
        var stub = new StubRecorder();
        using var vm = new MainWindowViewModel(stub, new ImmediateUiDispatcher(), new FakeHostEnvironment());

        stub.Push(state);

        Assert.Equal(expected, vm.ExitConfirmation);
        Assert.Equal(expected != ExitConfirmationKind.None, vm.RequiresExitConfirmation);
    }

    [Fact]
    public void ExitPrompts_HaveExamFacingWording()
    {
        ExitPrompt error = ExitConfirmationCatalog.GetExitPrompt(ExitConfirmationKind.ExitWithoutRecording)!;
        ExitPrompt stop = ExitConfirmationCatalog.GetExitPrompt(ExitConfirmationKind.StopRecording)!;

        Assert.Contains("NOT active", error.Detail, StringComparison.Ordinal);
        Assert.Contains("TA", error.Detail, StringComparison.Ordinal);
        Assert.Equal("Keep Recording", stop.KeepLabel);
        Assert.Equal("Stop & Exit", stop.ExitLabel);
        Assert.Null(ExitConfirmationCatalog.GetExitPrompt(ExitConfirmationKind.None));
    }

    [Fact]
    public void ViewModel_RejectsOutOfOrderStaleSequenceSnapshots()
    {
        var stub = new StubRecorder();
        using var vm = new MainWindowViewModel(stub, new ImmediateUiDispatcher(), new FakeHostEnvironment());

        var recordingSnap = new RecorderStateSnapshot(Sequence: 2, RecorderState.Recording, "lab-01", 0, 4, 0, null);
        var errorSnap = new RecorderStateSnapshot(Sequence: 3, RecorderState.Error, "lab-01", 0, 4, 0, "ffmpeg died");

        // Error (seq 3) arrives BEFORE delayed Recording (seq 2).
        stub.EmitRaw(errorSnap);
        stub.EmitRaw(recordingSnap);

        Assert.Equal(RecorderState.Error, vm.State);
        Assert.True(vm.IsErrorVisible);
        Assert.Equal("ffmpeg died", vm.ErrorMessage);
    }

    [Fact]
    public void ViewModel_ReplaceRecorderIgnoresQueuedSnapshotsFromOldRecorder()
    {
        var queuedActions = new Queue<Action>();
        var deferredDispatcher = new DeferredDispatcher(queuedActions);

        var oldRecorder = new StubRecorder();
        using var vm = new MainWindowViewModel(oldRecorder, deferredDispatcher, new FakeHostEnvironment());

        // Old recorder emits an Error that gets queued on UI dispatcher.
        oldRecorder.Push(RecorderState.Error, error: "old error");
        Assert.Single(queuedActions);

        // User clicks Retry -> ViewModel switches to newRecorder BEFORE the queued old action runs.
        var newRecorder = new StubRecorder();
        vm.ReplaceRecorder(newRecorder);
        Assert.Equal(RecorderState.Initializing, vm.State);

        // Now flush the stale queued action from oldRecorder — it MUST be ignored.
        while (queuedActions.TryDequeue(out Action? action))
        {
            action();
        }

        Assert.Equal(RecorderState.Initializing, vm.State);
        Assert.False(vm.IsErrorVisible);
    }

    [Fact]
    public void MarkStoppingRequested_ClearsConfirmationAndBlocksStaleActiveSnapshots()
    {
        var stub = new StubRecorder();
        using var vm = new MainWindowViewModel(stub, new ImmediateUiDispatcher(), new FakeHostEnvironment());
        stub.Push(RecorderState.Recording);

        Assert.True(vm.RequiresExitConfirmation);
        vm.MarkStoppingRequested();
        Assert.False(vm.RequiresExitConfirmation);
        Assert.False(vm.IsStopEnabled);

        // Late Recording AND late Error snapshots cannot re-enable buttons after stop was requested.
        stub.Push(RecorderState.Recording);
        Assert.False(vm.IsStopEnabled);

        stub.Push(RecorderState.Error, error: "late teardown error");
        Assert.False(vm.IsStopEnabled);
        Assert.False(vm.IsErrorVisible);

        stub.Elapsed = TimeSpan.FromMinutes(3);
        vm.RefreshElapsed();
        Assert.Equal("00:03:00", vm.ElapsedText);
    }

    [Fact]
    public void EvaluateClosing_RespectsShutdownTrayAvailabilityAndErrorConfirmation()
    {
        var stub = new StubRecorder();
        using var withTray = new MainWindowViewModel(stub, new ImmediateUiDispatcher(), new FakeHostEnvironment(), trayAvailable: true);
        using var noTray = new MainWindowViewModel(stub, new ImmediateUiDispatcher(), new FakeHostEnvironment(), trayAvailable: false);

        stub.Push(RecorderState.Recording);
        Assert.Equal(WindowCloseDecision.HideToTray, withTray.EvaluateClosing(allowClose: false, isOsOrAppShutdown: false));
        Assert.Equal(WindowCloseDecision.Minimize, noTray.EvaluateClosing(allowClose: false, isOsOrAppShutdown: false));
        Assert.Equal(WindowCloseDecision.AllowClose, withTray.EvaluateClosing(allowClose: false, isOsOrAppShutdown: true));
        Assert.Equal(WindowCloseDecision.AllowClose, withTray.EvaluateClosing(allowClose: true, isOsOrAppShutdown: false));

        stub.Push(RecorderState.Stopping);
        Assert.Equal(WindowCloseDecision.Cancel, withTray.EvaluateClosing(allowClose: false, isOsOrAppShutdown: false));

        stub.Push(RecorderState.Error, error: "boom");
        Assert.Equal(WindowCloseDecision.ConfirmExit, withTray.EvaluateClosing(allowClose: false, isOsOrAppShutdown: false));

        stub.Push(RecorderState.Stopped);
        Assert.Equal(WindowCloseDecision.RequestExit, withTray.EvaluateClosing(allowClose: false, isOsOrAppShutdown: false));
    }

    [Fact]
    public void BuildDiagnosticSummary_IncludesLinuxDisplayVarsAndLogPath()
    {
        var stub = new StubRecorder();
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        env.EnvironmentVariables["XDG_SESSION_TYPE"] = "x11";
        env.EnvironmentVariables["XDG_CURRENT_DESKTOP"] = "GNOME";
        env.EnvironmentVariables["DISPLAY"] = ":0";
        env.EnvironmentVariables["WAYLAND_DISPLAY"] = "wayland-0";
        var time = new ManualTimeProvider();

        using var vm = new MainWindowViewModel(
            stub,
            new ImmediateUiDispatcher(),
            trayAvailable: false,
            isMockMode: true,
            version: "2.0.0",
            environment: env,
            timeProvider: time,
            logFilePath: "/home/student/.local/share/p3-rec/p3-rec.log");

        stub.Push(RecorderState.Error, totalRestarts: 2, error: "Sample sanitized error");
        string summary = vm.BuildDiagnosticSummary();

        Assert.Contains("[MOCK — NOT RECORDING]", vm.WindowTitle, StringComparison.Ordinal);
        Assert.Contains("WAYLAND_DISPLAY=wayland-0", summary, StringComparison.Ordinal);
        Assert.Contains("XDG_CURRENT_DESKTOP=GNOME", summary, StringComparison.Ordinal);
        Assert.Contains("TrayAvailable: False", summary, StringComparison.Ordinal);
        Assert.Contains("LogFile: /home/student/.local/share/p3-rec/p3-rec.log", summary, StringComparison.Ordinal);
        Assert.Contains("restarts: 2", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void ScreenBorderGeometry_StandardMonitor_ProducesFourNonOverlappingEdges()
    {
        var bounds = new Avalonia.PixelRect(0, 0, 1920, 1080);
        ScreenBorderEdge[] edges = ScreenBorderGeometry.ComputeMonitorEdges(bounds, scaling: 1.0, borderThicknessDip: 4.0);

        Assert.Equal(4, edges.Length);

        // Top
        Assert.Equal(new Avalonia.PixelPoint(0, 0), edges[0].Position);
        Assert.Equal(1920, edges[0].PixelWidth);
        Assert.Equal(4, edges[0].PixelHeight);

        // Bottom
        Assert.Equal(new Avalonia.PixelPoint(0, 1076), edges[1].Position);
        Assert.Equal(1920, edges[1].PixelWidth);
        Assert.Equal(4, edges[1].PixelHeight);

        // Left (starts below top, ends above bottom -> no corner overlap)
        Assert.Equal(new Avalonia.PixelPoint(0, 4), edges[2].Position);
        Assert.Equal(4, edges[2].PixelWidth);
        Assert.Equal(1072, edges[2].PixelHeight);

        // Right
        Assert.Equal(new Avalonia.PixelPoint(1916, 4), edges[3].Position);
        Assert.Equal(4, edges[3].PixelWidth);
        Assert.Equal(1072, edges[3].PixelHeight);
    }

    [Fact]
    public void ScreenBorderGeometry_HiDpiNegativeOffsetMonitor_ScalesPixelsAndDipsAccurately()
    {
        var bounds = new Avalonia.PixelRect(-2560, 0, 2560, 1440);
        ScreenBorderEdge[] edges = ScreenBorderGeometry.ComputeMonitorEdges(bounds, scaling: 1.5, borderThicknessDip: 4.0);

        Assert.Equal(4, edges.Length);
        // 4.0 DIP * 1.5 = 6 physical px
        Assert.Equal(new Avalonia.PixelPoint(-2560, 0), edges[0].Position);
        Assert.Equal(6, edges[0].PixelHeight);
        Assert.Equal(4.0, edges[0].DipHeight, precision: 2);

        Assert.Equal(new Avalonia.PixelPoint(-2560, 1434), edges[1].Position);
        Assert.Equal(new Avalonia.PixelPoint(-6, 6), edges[3].Position);
        Assert.Equal(1428, edges[3].PixelHeight);
    }

    [Fact]
    public void ScreenBorderGeometry_InvalidBounds_ReturnsEmpty()
    {
        Assert.Empty(ScreenBorderGeometry.ComputeMonitorEdges(new Avalonia.PixelRect(0, 0, 0, 1080), 1.0));
        Assert.Empty(ScreenBorderGeometry.ComputeMonitorEdges(new Avalonia.PixelRect(0, 0, 1920, -1), 1.0));
    }

    [Fact]
    public void ViewModel_ReadyPausingPausedAndResume_ProjectControlsPromptsAndCumulativeElapsed()
    {
        var stub = new StubRecorder();
        using var vm = new MainWindowViewModel(stub, new ImmediateUiDispatcher(), new FakeHostEnvironment());

        // Ready state: Start visible, Exit without confirmation, tray action = Start Recording.
        stub.Push(RecorderState.Ready);
        Assert.Equal(StatusKind.Ready, vm.StatusKind);
        Assert.Equal("Ready to record", vm.StatusText);
        Assert.True(vm.IsStartVisible);
        Assert.False(vm.IsPauseVisible);
        Assert.False(vm.IsResumeVisible);
        Assert.False(vm.IsHideVisible);
        Assert.False(vm.IsTimerActive);
        Assert.False(vm.RequiresExitConfirmation);
        Assert.Equal("Exit", vm.StopButtonText);
        Assert.Equal(TrayRecordAction.Start, vm.TrayRecordAction);
        Assert.Equal("Start Recording", vm.TrayRecordActionText);
        Assert.Equal(WindowCloseDecision.RequestExit, vm.EvaluateClosing(allowClose: false, isOsOrAppShutdown: false));

        // Recording: Pause enabled, Start/Resume hidden.
        stub.Elapsed = TimeSpan.FromSeconds(75);
        stub.Push(RecorderState.Recording);
        Assert.False(vm.IsStartVisible);
        Assert.True(vm.IsPauseVisible);
        Assert.True(vm.IsPauseEnabled);
        Assert.True(vm.CanPause);
        Assert.Equal(TrayRecordAction.Pause, vm.TrayRecordAction);
        Assert.Equal("Pause Recording", vm.TrayRecordActionText);

        // Pausing: busy indicator, controls disabled, closing canceled, still requires exit confirmation.
        stub.Push(RecorderState.Pausing);
        Assert.True(vm.IsBusy);
        Assert.False(vm.IsPauseEnabled);
        Assert.False(vm.IsStopEnabled);
        Assert.False(vm.IsTimerActive);
        Assert.Equal(TrayRecordAction.None, vm.TrayRecordAction);
        Assert.Equal(ExitConfirmationKind.StopRecording, vm.ExitConfirmation);
        Assert.Equal(WindowCloseDecision.Cancel, vm.EvaluateClosing(allowClose: false, isOsOrAppShutdown: false));

        // Paused: Resume visible, Elapsed frozen, Exit requires confirmation.
        stub.Push(RecorderState.Paused);
        Assert.Equal(StatusKind.Paused, vm.StatusKind);
        Assert.Equal("Recording paused", vm.StatusText);
        Assert.True(vm.IsResumeVisible);
        Assert.False(vm.IsPauseVisible);
        Assert.False(vm.IsTimerActive);
        Assert.Equal("00:01:15", vm.ElapsedText);
        Assert.Equal(ExitConfirmationKind.ExitWhilePaused, vm.ExitConfirmation);
        Assert.True(vm.RequiresExitConfirmation);
        Assert.Equal(TrayRecordAction.Resume, vm.TrayRecordAction);
        Assert.Equal("Resume Recording", vm.TrayRecordActionText);
        Assert.Equal(WindowCloseDecision.ConfirmExit, vm.EvaluateClosing(allowClose: false, isOsOrAppShutdown: false));

        // Resuming (Initializing with non-zero elapsed) preserves the frozen elapsed instead of flashing "—".
        stub.Push(RecorderState.Initializing);
        Assert.Equal("00:01:15", vm.ElapsedText);

        // MarkStoppingRequested clears TrayRecordAction immediately.
        vm.MarkStoppingRequested();
        Assert.Equal(TrayRecordAction.None, vm.TrayRecordAction);
        Assert.Null(vm.TrayRecordActionText);

        // Prompts for Pause and ExitWhilePaused carry clear exam-facing copy.
        Assert.Contains("NOT be recorded", ExitConfirmationCatalog.PausePrompt.Detail, StringComparison.Ordinal);
        ExitPrompt pausedExit = ExitConfirmationCatalog.GetExitPrompt(ExitConfirmationKind.ExitWhilePaused)!;
        Assert.Contains("paused", pausedExit.Heading, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ViewModel_DisableTray_FallsBackToMinimizeAndUpdatesHints()
    {
        var stub = new StubRecorder();
        using var vm = new MainWindowViewModel(stub, new ImmediateUiDispatcher(), new FakeHostEnvironment(), trayAvailable: true);
        stub.Push(RecorderState.Recording);
        Assert.True(vm.TrayAvailable);
        Assert.Equal("Hide to Tray", vm.HideButtonText);
        Assert.Equal(WindowCloseDecision.HideToTray, vm.EvaluateClosing(allowClose: false, isOsOrAppShutdown: false));

        vm.DisableTray();

        Assert.False(vm.TrayAvailable);
        Assert.Equal("Minimize", vm.HideButtonText);
        Assert.Contains("minimizes", vm.HintText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(WindowCloseDecision.Minimize, vm.EvaluateClosing(allowClose: false, isOsOrAppShutdown: false));
    }

    [Fact]
    public void ViewModel_BorderToggle_RespectsInitialOptionSupportAndNotifiesChanges()
    {
        var stub = new StubRecorder();
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        using var enabledVm = new MainWindowViewModel(
            stub,
            new ImmediateUiDispatcher(),
            env,
            borderOverlaySupported: true,
            borderEnabled: true);
        Assert.True(enabledVm.IsBorderOverlaySupported);
        Assert.True(enabledVm.IsBorderEnabled);

        var changed = new List<string?>();
        enabledVm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        enabledVm.IsBorderEnabled = false;
        Assert.False(enabledVm.IsBorderEnabled);
        Assert.Contains(nameof(MainWindowViewModel.IsBorderEnabled), changed);

        using var cliDisabledVm = new MainWindowViewModel(
            stub,
            new ImmediateUiDispatcher(),
            env,
            borderOverlaySupported: true,
            borderEnabled: false);
        Assert.True(cliDisabledVm.IsBorderOverlaySupported);
        Assert.False(cliDisabledVm.IsBorderEnabled);

        using var unsupportedVm = new MainWindowViewModel(
            stub,
            new ImmediateUiDispatcher(),
            env,
            borderOverlaySupported: false,
            borderEnabled: true);
        Assert.False(unsupportedVm.IsBorderOverlaySupported);
        Assert.False(unsupportedVm.IsBorderEnabled);
    }

    private sealed class DeferredDispatcher(Queue<Action> queue) : IUiDispatcher
    {
        public void Post(Action action) => queue.Enqueue(action);

        public Task InvokeAsync(Action action)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Enqueue(() =>
            {
                try
                {
                    action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }
    }
}
