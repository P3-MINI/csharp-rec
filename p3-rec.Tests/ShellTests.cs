using System.Runtime.InteropServices;
using p3_rec;
using Xunit;

namespace p3_rec.Tests;

public sealed class ShellTests
{
    private sealed class FakeRecorder : IRecorderService
    {
        private readonly TaskCompletionSource _disposeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeRecorder(bool blockDispose = false)
        {
            if (!blockDispose)
            {
                _disposeGate.TrySetResult();
            }
        }

        public int StartCount { get; private set; }
        public int PauseCount { get; private set; }
        public int ResumeCount { get; private set; }
        public int StopCount { get; private set; }
        public int DisposeCount { get; private set; }
        public int DisplayNotifications { get; private set; }

        public string Username => "student1";
        public TimeSpan Elapsed => TimeSpan.Zero;
        public event Action<RecorderStateSnapshot>? StateChanged { add { } remove { } }
        public RecorderStateSnapshot GetSnapshot() => new(0, RecorderState.Ready, "lab", 0, 8, 0, null);

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            StartCount++;
            return Task.CompletedTask;
        }

        public Task PauseAsync()
        {
            PauseCount++;
            return Task.CompletedTask;
        }

        public Task ResumeAsync(CancellationToken cancellationToken = default)
        {
            ResumeCount++;
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            StopCount++;
            return Task.CompletedTask;
        }

        public void NotifyDisplayConfigurationChanged() => DisplayNotifications++;

        public void ReleaseDispose() => _disposeGate.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            DisposeCount++;
            await _disposeGate.Task;
        }
    }

    private sealed class FakeExitUi : IExitUi
    {
        public List<string> Calls { get; } = [];
        public bool RequiresExitConfirmation { get; set; }
        public bool ConfirmResult { get; set; } = true;

        public Task<bool> ConfirmExitAsync()
        {
            Calls.Add("confirm");
            return Task.FromResult(ConfirmResult);
        }

        public Task PrepareForExitAsync()
        {
            Calls.Add("prepare");
            return Task.CompletedTask;
        }

        public Task CompleteExitAsync()
        {
            Calls.Add("complete");
            return Task.CompletedTask;
        }

        public void PrepareForOsShutdown() => Calls.Add("os-prepare");

        public void ReleaseUi() => Calls.Add("release");
    }

    private static (RecorderHost Host, List<FakeRecorder> Created) CreateHost(Func<int, FakeRecorder>? make = null)
    {
        var created = new List<FakeRecorder>();
        var host = new RecorderHost(() =>
        {
            FakeRecorder r = make?.Invoke(created.Count) ?? new FakeRecorder();
            created.Add(r);
            return r;
        });
        return (host, created);
    }

    [Fact]
    public async Task RecorderHost_Retry_SwapsRebindsDisposesPreviousAndStartsNext()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost();
        host.Start();
        IRecorderService? rebound = null;

        bool retried = await host.RetryAsync(next => rebound = next);

        Assert.True(retried);
        Assert.Equal(2, created.Count);
        Assert.Same(created[1], host.Current);
        Assert.Same(created[1], rebound);
        Assert.Equal(1, created[0].DisposeCount);
        Assert.Equal(1, created[1].StartCount);
    }

    [Fact]
    public async Task RecorderHost_RetryAfterShutdownBegan_IsIgnored()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost();
        host.BeginShutdown();

        Assert.False(await host.RetryAsync(_ => { }));
        Assert.Single(created);
    }

    [Fact]
    public async Task RecorderHost_ShutdownDuringRetry_NeverStartsNewRecorderAndDisposesBoth()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost(i => new FakeRecorder(blockDispose: i == 0));

        Task<bool> retry = host.RetryAsync(_ => { });
        Task shutdown = host.ShutdownAsync();
        created[0].ReleaseDispose();

        Assert.False(await retry.WaitAsync(TimeSpan.FromSeconds(2)));
        await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, created[1].StartCount);
        Assert.Equal(1, created[0].DisposeCount);
        Assert.Equal(1, created[1].DisposeCount);
    }

    [Fact]
    public async Task RecorderHost_ShutdownIsIdempotent_AndBlocksDisplayNotifications()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost();
        host.NotifyDisplayConfigurationChanged();

        Task first = host.ShutdownAsync();
        Task second = host.ShutdownAsync();
        await first;
        host.NotifyDisplayConfigurationChanged();

        Assert.Same(first, second);
        Assert.Equal(1, created[0].DisposeCount);
        Assert.Equal(1, created[0].DisplayNotifications);
    }

    [Fact]
    public async Task ShutdownCoordinator_DeclinedConfirmation_KeepsRecording()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost();
        var ui = new FakeExitUi { RequiresExitConfirmation = true, ConfirmResult = false };
        var coordinator = new ShutdownCoordinator(host, ui, TimeSpan.FromSeconds(1));

        await coordinator.RequestExitAsync(requireConfirmation: true);

        Assert.False(coordinator.IsExiting);
        Assert.Equal(["confirm"], ui.Calls);
        Assert.Equal(0, created[0].DisposeCount);
    }

    [Fact]
    public async Task ShutdownCoordinator_ConfirmedExit_RunsSequenceOnceInOrder()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost();
        var ui = new FakeExitUi { RequiresExitConfirmation = true };
        var coordinator = new ShutdownCoordinator(host, ui, TimeSpan.FromSeconds(1));

        await coordinator.RequestExitAsync(requireConfirmation: true);
        await coordinator.RequestExitAsync(requireConfirmation: false);
        coordinator.HandleOsShutdownRequested();

        Assert.True(coordinator.IsExiting);
        Assert.Equal(["confirm", "prepare", "complete"], ui.Calls);
        Assert.Equal(1, created[0].DisposeCount);
    }

    [Fact]
    public async Task ShutdownCoordinator_HungRecorderTeardown_StillCompletesUiAfterLimit()
    {
        var time = new ManualTimeProvider();
        (RecorderHost host, List<FakeRecorder> created) = CreateHost(_ => new FakeRecorder(blockDispose: true));
        var ui = new FakeExitUi();
        var coordinator = new ShutdownCoordinator(host, ui, TimeSpan.FromSeconds(10), timeProvider: time);

        Task exitTask = coordinator.RequestExitAsync(requireConfirmation: false);
        await time.WaitForActiveTimerAsync(TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(10));
        await exitTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(["prepare", "complete"], ui.Calls);
        created[0].ReleaseDispose();
    }

    [Fact]
    public void ShutdownCoordinator_OsShutdown_FlushesRecorderAndReleasesUi()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost();
        var ui = new FakeExitUi();
        var coordinator = new ShutdownCoordinator(host, ui, TimeSpan.FromSeconds(1));

        coordinator.HandleOsShutdownRequested();

        Assert.True(coordinator.IsExiting);
        Assert.True(host.IsShuttingDown);
        Assert.Equal(["os-prepare", "release"], ui.Calls);
        Assert.Equal(1, created[0].DisposeCount);
    }

    [Theory]
    [InlineData("KDE", true)]
    [InlineData("ubuntu:GNOME", true)]
    [InlineData("X-Cinnamon", true)]
    [InlineData("GNOME", false)]
    [InlineData("XFCE", false)]
    [InlineData(null, false)]
    public void TrayAvailability_LinuxWithoutBusAnswer_FallsBackToDesktopName(string? desktop, bool expected)
    {
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        env.EnvironmentVariables["XDG_CURRENT_DESKTOP"] = desktop;

        Assert.Equal(expected, TrayAvailability.Detect(env, probeStatusNotifierHost: () => null));
    }

    [Theory]
    [InlineData("ubuntu:GNOME", false, false)] // Ubuntu with the AppIndicator extension disabled
    [InlineData("GNOME", true, true)]          // GNOME with an AppIndicator extension installed
    [InlineData("KDE", true, true)]
    public void TrayAvailability_LinuxBusAnswer_WinsOverDesktopName(string desktop, bool hostRunning, bool expected)
    {
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        env.EnvironmentVariables["XDG_CURRENT_DESKTOP"] = desktop;

        Assert.Equal(expected, TrayAvailability.Detect(env, probeStatusNotifierHost: () => hostRunning));
    }

    [Fact]
    public void TrayAvailability_WindowsAndMac_AlwaysAvailable()
    {
        Assert.True(TrayAvailability.Detect(new FakeHostEnvironment { Platform = OSPlatform.Windows }, () => false));
        Assert.True(TrayAvailability.Detect(new FakeHostEnvironment { Platform = OSPlatform.OSX }, () => false));
    }

    [Fact]
    public async Task Debouncer_OnlyLastCallInBurstWins()
    {
        var time = new ManualTimeProvider();
        using var debouncer = new Debouncer(TimeSpan.FromSeconds(2), time);

        Task<bool> first = debouncer.WaitAsync(CancellationToken.None);
        Task<bool> second = debouncer.WaitAsync(CancellationToken.None);
        await time.WaitForActiveTimerAsync(TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(2));

        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Debouncer_CancelledOrDisposed_ReturnsFalse()
    {
        var time = new ManualTimeProvider();
        var debouncer = new Debouncer(TimeSpan.FromSeconds(2), time);
        using var cts = new CancellationTokenSource();

        Task<bool> pending = debouncer.WaitAsync(cts.Token);
        cts.Cancel();
        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(2)));

        debouncer.Dispose();
        Assert.False(await debouncer.WaitAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Debouncer_RapidBurstNeverThrowsFromDisposedTokenSources()
    {
        var debouncer = new Debouncer(TimeSpan.FromMilliseconds(20), TimeProvider.System);
        var calls = Enumerable.Range(0, 200)
            .Select(_ => Task.Run(() => debouncer.WaitAsync(CancellationToken.None)))
            .ToArray();

        bool[] results = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(true, results);
        debouncer.Dispose();
    }

    [Fact]
    public async Task BackgroundWorkTracker_CloseRejectsNewWorkAndDrainWaitsForRunning()
    {
        var time = new ManualTimeProvider();
        var tracker = new BackgroundWorkTracker("test work", NullRecorderDiagnostics.Instance, () => false);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(tracker.TryRun(() => gate.Task));

        tracker.Close();
        Assert.False(tracker.TryRun(() => Task.CompletedTask));

        Task<bool> timedDrain = tracker.DrainAsync(TimeSpan.FromSeconds(5), time);
        await time.WaitForActiveTimerAsync(TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(await timedDrain.WaitAsync(TimeSpan.FromSeconds(2)));

        gate.SetResult();
        Assert.True(await tracker.DrainAsync(TimeSpan.FromSeconds(2), time));
    }

    [Fact]
    public async Task BackgroundWorkTracker_FailingWorkIsLoggedNotThrown()
    {
        var diagnostics = new RecordingDiagnostics();
        var tracker = new BackgroundWorkTracker("test work", diagnostics, () => false);

        tracker.TryRun(() => throw new InvalidOperationException("boom"));
        await tracker.WhenAll().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains(diagnostics.Errors, e => e.Contains("test work", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShutdownCoordinator_LogsExitRequestAndCancellation()
    {
        (RecorderHost host, _) = CreateHost();
        var diagnostics = new RecordingDiagnostics();
        var ui = new FakeExitUi { RequiresExitConfirmation = true, ConfirmResult = false };
        var coordinator = new ShutdownCoordinator(host, ui, TimeSpan.FromSeconds(1), diagnostics);

        await coordinator.RequestExitAsync(requireConfirmation: true);
        ui.ConfirmResult = true;
        await coordinator.RequestExitAsync(requireConfirmation: true);

        Assert.Contains(diagnostics.Infos, m => m.Contains("cancelled", StringComparison.Ordinal));
        Assert.Contains(diagnostics.Infos, m => m.Contains("Exit requested", StringComparison.Ordinal));
    }

    [Fact]
    public void ShutdownCoordinator_OsShutdown_StillFlushesRecorderWhenUiPreparationThrows()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost();
        var ui = new ThrowingOsPrepareUi();
        var coordinator = new ShutdownCoordinator(host, ui, TimeSpan.FromSeconds(1));

        coordinator.HandleOsShutdownRequested();

        Assert.True(coordinator.IsExiting);
        Assert.True(host.IsShuttingDown);
        Assert.Equal(1, created[0].DisposeCount);
        Assert.True(ui.ReleaseCalled);
    }

    [Fact]
    public async Task RecorderHost_ShutdownRacingDuringFactoryCreation_DisposesNewRecorderWithoutStarting()
    {
        var created = new List<FakeRecorder>();
        RecorderHost? host = null;
        host = new RecorderHost(() =>
        {
            var r = new FakeRecorder();
            created.Add(r);
            if (created.Count == 2)
            {
                // Simulate shutdown beginning while the retry factory is running (would deadlock if _lock were held).
                host!.BeginShutdown();
            }

            return r;
        });

        bool retried = await host.RetryAsync(_ => { });

        Assert.False(retried);
        Assert.Equal(2, created.Count);
        Assert.Equal(0, created[1].StartCount);
        Assert.Equal(1, created[1].DisposeCount);
    }

    [Fact]
    public async Task RecorderHost_ThrowingOnReplaced_StillDisposesPreviousAndDoesNotDeadlockShutdown()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.RetryAsync(_ => throw new InvalidOperationException("binding failure")));

        Assert.Equal(2, created.Count);
        Assert.Equal(1, created[0].DisposeCount);

        // ShutdownAsync must complete immediately without hanging on an uncompleted pending-dispose task.
        await host.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, created[1].DisposeCount);
    }

    [Fact]
    public void ShutdownCoordinator_DuplicateOsShutdownRunsOnce_AndRejectsInvalidTimeout()
    {
        (RecorderHost host, _) = CreateHost();
        var ui = new FakeExitUi();

        Assert.Throws<ArgumentOutOfRangeException>(() => new ShutdownCoordinator(host, ui, TimeSpan.Zero));

        var coordinator = new ShutdownCoordinator(host, ui, TimeSpan.FromSeconds(1));
        coordinator.HandleOsShutdownRequested();
        coordinator.HandleOsShutdownRequested();

        Assert.Equal(["os-prepare", "release"], ui.Calls);
    }

    [Fact]
    public async Task RecorderHost_PauseAndResume_DelegatesWhenActiveAndIgnoresAfterShutdown()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost();

        await host.PauseAsync();
        await host.ResumeAsync();
        Assert.Equal(1, created[0].PauseCount);
        Assert.Equal(1, created[0].ResumeCount);

        host.BeginShutdown();
        await host.PauseAsync();
        await host.ResumeAsync();
        Assert.Equal(1, created[0].PauseCount);
        Assert.Equal(1, created[0].ResumeCount);
    }

    [Fact]
    public async Task RecorderHost_StartIsIdempotent_AndRetryDisposesPreviousBeforeRebinding()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost(i => new FakeRecorder(blockDispose: i == 0));

        host.Start();
        host.Start(); // duplicate click must not invoke StartAsync twice
        Assert.Equal(1, created[0].StartCount);

        bool reboundCalled = false;
        Task<bool> retryTask = host.RetryAsync(_ => reboundCalled = true);

        // Previous recorder is still disposing -> UI must NOT have been rebound to Ready yet.
        Assert.False(reboundCalled);
        created[0].ReleaseDispose();

        Assert.True(await retryTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(reboundCalled);
        Assert.Equal(1, created[0].DisposeCount);
        Assert.Equal(1, created[1].StartCount);
    }

    [Fact]
    public async Task RecorderHost_RetryAsync_AwaitsAsyncRebindCallbackAfterStartingReplacement()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost();
        int startCountWhenRebound = -1;
        var enteredRebind = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rebindGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<bool> retryTask = host.RetryAsync(async next =>
        {
            startCountWhenRebound = created[1].StartCount;
            enteredRebind.TrySetResult();
            await rebindGate.Task;
        });

        await enteredRebind.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(retryTask.IsCompleted);
        rebindGate.SetResult();

        Assert.True(await retryTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, startCountWhenRebound);
    }

    [Fact]
    public async Task RecorderHost_RetryAsync_ThrowingRebindCallback_StopsReplacementSoItNeverRunsUnbound()
    {
        (RecorderHost host, List<FakeRecorder> created) = CreateHost();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.RetryAsync(_ => Task.FromException(new InvalidOperationException("rebind boom"))));

        Assert.Equal(1, created[0].DisposeCount);
        Assert.Equal(1, created[1].StartCount);
        Assert.Equal(1, created[1].StopCount);

        await host.ShutdownAsync();
        Assert.Equal(1, created[1].DisposeCount);
    }

    [Fact]
    public async Task RecorderShellController_EnforcesGuardsConfirmsPauseAndMarshalsRetryRebind()
    {
        var recorders = new List<StatefulFakeRecorder>();
        var host = new RecorderHost(() =>
        {
            var r = new StatefulFakeRecorder();
            recorders.Add(r);
            return r;
        });

        using var vm = new MainWindowViewModel(
            host.Current,
            new ImmediateUiDispatcher(),
            new FakeHostEnvironment());

        bool exiting = false;
        bool dialogOpen = false;
        bool pauseConfirmed = false;
        int uiInvokes = 0;
        bool? exitConfirmArg = null;
        var countingDispatcher = new CountingUiDispatcher(() => uiInvokes++);

        var controller = new RecorderShellController(
            host,
            vm,
            countingDispatcher,
            isExiting: () => exiting,
            hasActiveConfirmationDialog: () => dialogOpen,
            confirmPauseAsync: () => Task.FromResult(pauseConfirmed && vm.CanPause),
            requestExitAsync: requireConfirm =>
            {
                exitConfirmArg = requireConfirm;
                return Task.CompletedTask;
            });

        // Dialog open blocks Start.
        dialogOpen = true;
        await controller.RequestStartAsync();
        Assert.Equal(0, recorders[0].StartCount);

        // Start succeeds once dialog closes.
        dialogOpen = false;
        await controller.RequestStartAsync();
        Assert.Equal(1, recorders[0].StartCount);
        recorders[0].Emit(RecorderState.Recording);
        Assert.True(vm.CanPause);

        // Declined pause confirmation leaves recording active.
        pauseConfirmed = false;
        await controller.RequestPauseAsync();
        Assert.Equal(0, recorders[0].PauseCount);

        // Confirmed pause invokes PauseAsync.
        pauseConfirmed = true;
        await controller.RequestPauseAsync();
        Assert.Equal(1, recorders[0].PauseCount);

        // Resume blocked while confirmation dialog is open, succeeds once closed.
        dialogOpen = true;
        await controller.RequestResumeAsync();
        Assert.Equal(0, recorders[0].ResumeCount);
        dialogOpen = false;
        await controller.RequestResumeAsync();
        Assert.Equal(1, recorders[0].ResumeCount);

        // Retry swaps recorder, starts replacement, and marshals ReplaceRecorder via IUiDispatcher.InvokeAsync.
        recorders[0].Emit(RecorderState.Error, "failed");
        await controller.RequestRetryAsync();
        Assert.Equal(2, recorders.Count);
        Assert.Equal(1, uiInvokes);
        Assert.Equal(1, recorders[0].DisposeCount);
        Assert.Equal(1, recorders[1].StartCount);
        Assert.Equal(RecorderState.Initializing, vm.State);

        // Exiting blocks Start/Pause/Resume/Retry.
        exiting = true;
        await controller.RequestStartAsync();
        await controller.RequestPauseAsync();
        await controller.RequestResumeAsync();
        await controller.RequestRetryAsync();
        Assert.Equal(2, recorders.Count);
        Assert.Equal(0, recorders[1].PauseCount);
        Assert.Equal(0, recorders[1].ResumeCount);

        await controller.RequestExitAsync(requireConfirmation: true);
        Assert.True(exitConfirmArg);
    }

    [Fact]
    public async Task RecorderShellController_SingleFlightPauseAndMidRetryExitGuards()
    {
        var recorders = new List<StatefulFakeRecorder>();
        var host = new RecorderHost(() =>
        {
            var r = new StatefulFakeRecorder();
            recorders.Add(r);
            return r;
        });

        using var vm = new MainWindowViewModel(host.Current, new ImmediateUiDispatcher(), new FakeHostEnvironment());
        recorders[0].Emit(RecorderState.Recording);

        bool exiting = false;
        int confirmCalls = 0;
        var confirmGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int uiInvokes = 0;

        var controller = new RecorderShellController(
            host,
            vm,
            new CountingUiDispatcher(() => uiInvokes++),
            isExiting: () => exiting,
            hasActiveConfirmationDialog: () => false,
            confirmPauseAsync: () =>
            {
                confirmCalls++;
                return confirmGate.Task;
            },
            requestExitAsync: _ => Task.CompletedTask);

        // Concurrent RequestPauseAsync invocations collapse to a single confirmation and single PauseAsync call.
        Task pause1 = controller.RequestPauseAsync();
        Task pause2 = controller.RequestPauseAsync();
        await pause2;
        Assert.Equal(1, confirmCalls);

        confirmGate.SetResult(true);
        await pause1;
        Assert.Equal(1, recorders[0].PauseCount);

        // If exit starts while Retry is waiting to rebind, ReplaceRecorder is skipped.
        recorders[0].Emit(RecorderState.Error, "boom");
        exiting = false;
        var exitingHost = new InterceptingRetryHost(() =>
        {
            exiting = true;
            return new StatefulFakeRecorder();
        });
        var exitController = new RecorderShellController(
            exitingHost,
            vm,
            new CountingUiDispatcher(() => uiInvokes++),
            isExiting: () => exiting,
            hasActiveConfirmationDialog: () => false,
            confirmPauseAsync: () => Task.FromResult(false),
            requestExitAsync: _ => Task.CompletedTask);

        await exitController.RequestRetryAsync();
        Assert.Equal(0, uiInvokes);
    }

    private sealed class CountingUiDispatcher(Action onInvoke) : IUiDispatcher
    {
        public void Post(Action action) => action();

        public Task InvokeAsync(Action action)
        {
            onInvoke();
            action();
            return Task.CompletedTask;
        }
    }

    private sealed class InterceptingRetryHost(Func<IRecorderService> makeNext) : IRecorderCommandHost
    {
        public void Start() { }
        public Task PauseAsync() => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
        public async Task<bool> RetryAsync(Func<IRecorderService, Task> onReplacedAsync)
        {
            await onReplacedAsync(makeNext());
            return true;
        }
    }

    private sealed class StatefulFakeRecorder : IRecorderService
    {
        private long _seq;
        private RecorderStateSnapshot _snapshot = new(0, RecorderState.Ready, "lab", 0, 8, 0, null);

        public int StartCount { get; private set; }
        public int PauseCount { get; private set; }
        public int ResumeCount { get; private set; }
        public int DisposeCount { get; private set; }

        public string Username => "student1";
        public TimeSpan Elapsed => TimeSpan.Zero;
        public event Action<RecorderStateSnapshot>? StateChanged;
        public RecorderStateSnapshot GetSnapshot() => _snapshot;

        public void Emit(RecorderState state, string? error = null)
        {
            _snapshot = new RecorderStateSnapshot(Interlocked.Increment(ref _seq), state, "lab", 0, 8, 0, error);
            StateChanged?.Invoke(_snapshot);
        }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            StartCount++;
            Emit(RecorderState.Initializing);
            return Task.CompletedTask;
        }

        public Task PauseAsync()
        {
            PauseCount++;
            return Task.CompletedTask;
        }

        public Task ResumeAsync(CancellationToken cancellationToken = default)
        {
            ResumeCount++;
            return Task.CompletedTask;
        }

        public Task StopAsync() => Task.CompletedTask;
        public void NotifyDisplayConfigurationChanged() { }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Debouncer_PreCancelledToken_DoesNotCancelActivePendingWait()
    {
        var time = new ManualTimeProvider();
        using var debouncer = new Debouncer(TimeSpan.FromSeconds(2), time);

        Task<bool> active = debouncer.WaitAsync(CancellationToken.None);
        await time.WaitForActiveTimerAsync(TimeSpan.FromSeconds(2));

        // A stale pre-cancelled token from an earlier cycle must return false without cancelling the active wait.
        Assert.False(await debouncer.WaitAsync(new CancellationToken(canceled: true)));

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(await active.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    private sealed class ThrowingOsPrepareUi : IExitUi
    {
        public bool RequiresExitConfirmation => false;
        public bool ReleaseCalled { get; private set; }
        public Task<bool> ConfirmExitAsync() => Task.FromResult(true);
        public Task PrepareForExitAsync() => Task.CompletedTask;
        public Task CompleteExitAsync() => Task.CompletedTask;
        public void PrepareForOsShutdown() => throw new InvalidOperationException("Overlay threw during OS shutdown");
        public void ReleaseUi() => ReleaseCalled = true;
    }

    private sealed class RecordingDiagnostics : IRecorderDiagnostics
    {
        public List<string> Infos { get; } = [];
        public List<string> Errors { get; } = [];
        public string? LogFilePath => null;

        public void Info(string message)
        {
            lock (Infos)
            {
                Infos.Add(message);
            }
        }

        public void Warn(string message) => Info(message);

        public void Error(string message, Exception? exception = null)
        {
            lock (Errors)
            {
                Errors.Add(message);
            }
        }
    }
}
