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
        public int DisposeCount { get; private set; }
        public int DisplayNotifications { get; private set; }

        public string Username => "student1";
        public TimeSpan Elapsed => TimeSpan.Zero;
        public event Action<RecorderStateSnapshot>? StateChanged { add { } remove { } }
        public RecorderStateSnapshot GetSnapshot() => new(0, RecorderState.Initializing, "lab", 0, 8, 0, null);

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            StartCount++;
            return Task.CompletedTask;
        }

        public Task StopAsync() => Task.CompletedTask;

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
        (RecorderHost host, List<FakeRecorder> created) = CreateHost(_ => new FakeRecorder(blockDispose: true));
        var ui = new FakeExitUi();
        var coordinator = new ShutdownCoordinator(host, ui, TimeSpan.FromMilliseconds(100));

        await coordinator.RequestExitAsync(requireConfirmation: false).WaitAsync(TimeSpan.FromSeconds(3));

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

        Assert.True(results.Count(static won => won) <= 1);
        debouncer.Dispose();
    }

    [Fact]
    public async Task BackgroundWorkTracker_CloseRejectsNewWorkAndDrainWaitsForRunning()
    {
        var tracker = new BackgroundWorkTracker("test work", NullRecorderDiagnostics.Instance, () => false);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(tracker.TryRun(() => gate.Task));

        tracker.Close();
        Assert.False(tracker.TryRun(() => Task.CompletedTask));
        Assert.False(await tracker.DrainAsync(TimeSpan.FromMilliseconds(50), TimeProvider.System));

        gate.SetResult();
        Assert.True(await tracker.DrainAsync(TimeSpan.FromSeconds(2), TimeProvider.System));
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
