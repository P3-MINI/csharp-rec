using System.Runtime.InteropServices;
using p3_rec;
using Xunit;

namespace p3_rec.Tests;

public sealed class RecordingCollaboratorsTests
{
    [Fact]
    public async Task RecordingEndpointResolver_MapsTimeoutNetworkServerAndPathRejectionCleanly()
    {
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        var options = RecorderOptions.Default;

        var timeoutResolver = new RecordingEndpointResolver(
            new StubSmsApiClient((_, _) => throw new SmsApiException(SmsApiFailureKind.Timeout, "Timed out")),
            env,
            options,
            NullRecorderDiagnostics.Instance);
        EndpointResolutionResult timeout = await timeoutResolver.ResolveAsync("s1", isRestart: false, () => false, CancellationToken.None);
        Assert.Contains("connect to recording server", timeout.Error, StringComparison.Ordinal);

        var networkResolver = new RecordingEndpointResolver(
            new StubSmsApiClient((_, _) => throw new SmsApiException(SmsApiFailureKind.Network, "Cannot connect to server")),
            env,
            options,
            NullRecorderDiagnostics.Instance);
        EndpointResolutionResult network = await networkResolver.ResolveAsync("s1", isRestart: true, () => false, CancellationToken.None);
        Assert.Contains("reconnect", network.Error, StringComparison.Ordinal);
        Assert.Contains("Cannot connect to server", network.Error, StringComparison.Ordinal);

        var badPathResolver = new RecordingEndpointResolver(
            new StubSmsApiClient((_, _) => Task.FromResult(new SmsCreateRecordingResponse(
                "10.0.0.1", "lab-09", "secret.ts", new SmsRecordingPaths(null, "/tmp/evil/secret.ts"), null))),
            env,
            options,
            NullRecorderDiagnostics.Instance);
        EndpointResolutionResult rejected = await badPathResolver.ResolveAsync("s1", isRestart: false, () => false, CancellationToken.None);
        Assert.Null(rejected.Path);
        Assert.Equal("lab-09", rejected.Hostname);
        Assert.NotNull(rejected.Error);
        Assert.DoesNotContain("secret.ts", rejected.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecordingSessionFactory_ImmediateProcessExit_ReturnsFailedAndClosesOutput()
    {
        var storage = FakeRecordingStorage.InMemory(out NonClosingMemoryStream captured);
        var deadProcess = new FakeFFmpegProcess();
        deadProcess.CompleteWithExit(1, "Immediate failure");
        var runner = new FakeFFmpegRunner(_ => deadProcess);
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        var factory = new RecordingSessionFactory(
            storage,
            runner,
            env,
            RecorderOptions.Default,
            TimeProvider.System,
            NullRecorderDiagnostics.Instance);

        SessionStartResult result = await factory.StartAsync(
            sessionId: 1,
            recordingPath: "/home2/samba/p3/test.ts",
            onInterrupted: static (_, _, _) => { },
            cancellationToken: CancellationToken.None);

        Assert.Equal(SessionStartStatus.Failed, result.Status);
        Assert.Contains("Immediate failure", result.Error, StringComparison.Ordinal);
        Assert.True(captured.WasDisposed);
        Assert.True(deadProcess.Disposed);
    }

    [Fact]
    public void SessionRecoveryCoordinator_FormatExhaustedRestartMessage_HandlesZeroSingularAndPlural()
    {
        Assert.Equal("boom", SessionRecoveryCoordinator.FormatExhaustedRestartMessage("boom", 0));
        Assert.Contains("1 restart attempt.", SessionRecoveryCoordinator.FormatExhaustedRestartMessage("boom", 1), StringComparison.Ordinal);
        Assert.Contains("3 restart attempts.", SessionRecoveryCoordinator.FormatExhaustedRestartMessage("boom", 3), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Windows", null, null, null, true)]
    [InlineData("Linux", "x11", null, ":0", true)]
    [InlineData("Linux", "wayland", "wayland-0", ":0", true)]
    [InlineData("Linux", "wayland", "wayland-0", null, false)]
    [InlineData("Linux", "x11", null, "", false)]
    [InlineData("OSX", null, null, ":0", false)]
    public void App_ShouldEnableBorderOverlay_RequiresWindowsOrLinuxX11Display(
        string os,
        string? sessionType,
        string? waylandDisplay,
        string? x11Display,
        bool expected)
    {
        var env = new FakeHostEnvironment
        {
            Platform = os switch
            {
                "Windows" => OSPlatform.Windows,
                "Linux" => OSPlatform.Linux,
                _ => OSPlatform.OSX
            }
        };
        env.EnvironmentVariables["XDG_SESSION_TYPE"] = sessionType;
        env.EnvironmentVariables["WAYLAND_DISPLAY"] = waylandDisplay;
        env.EnvironmentVariables["DISPLAY"] = x11Display;

        Assert.Equal(expected, App.ShouldEnableBorderOverlay(env));
    }

    [Fact]
    public async Task StreamTeardown_HungFlushAndDispose_RespectsBoundedTimeoutAndLogsWarnings()
    {
        var time = new ManualTimeProvider();
        var diag = new ListDiagnostics();
        var stream = new HangingFlushDisposeStream(hangFlush: true, hangDispose: true);

        Task teardown = StreamTeardown.DisposeAsync(
            stream,
            flushFirst: true,
            flushDisposeTimeout: TimeSpan.FromSeconds(2),
            time,
            diag);

        await stream.FlushStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await time.WaitForActiveTimerAsync(TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(2));

        await stream.DisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await time.WaitForActiveTimerAsync(TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(2));

        await teardown.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, stream.FlushCalls);
        Assert.Equal(1, stream.DisposeCalls);
        Assert.Equal(2, diag.Warnings.Count);
        stream.Release();
    }

    [Fact]
    public async Task StreamTeardown_FlushFirstFalse_SkipsFlushAndSwallowsDisposeErrors()
    {
        var diag = new ListDiagnostics();
        var stream = new ThrowingDisposeStream();

        await StreamTeardown.DisposeAsync(
            stream,
            flushFirst: false,
            flushDisposeTimeout: TimeSpan.FromSeconds(1),
            TimeProvider.System,
            diag);

        Assert.Equal(0, stream.FlushCalls);
        Assert.Equal(1, stream.DisposeCalls);
        Assert.Single(diag.Warnings);
    }

    [Fact]
    public void NativeAbiContracts_Win32ByHandleFileInfoAndPosixFlagsMatchOsHeaders()
    {
        Assert.Equal(52, Marshal.SizeOf<Win32.ByHandleFileInformation>());
        Assert.Equal(256, Marshal.SizeOf<Posix.StatxBuf>());
        Assert.Equal(0x10000, Posix.DirectoryFlagFor(Architecture.X64));
        Assert.Equal(0x20000, Posix.NoFollowFlagFor(Architecture.X64));
        Assert.Equal(0x4000, Posix.DirectoryFlagFor(Architecture.Arm64));
        Assert.Equal(0x8000, Posix.NoFollowFlagFor(Architecture.Arm64));
    }

    private sealed class ListDiagnostics : IRecorderDiagnostics
    {
        public List<string> Warnings { get; } = [];
        public void Info(string message) { }
        public void Warn(string message) { lock (Warnings) { Warnings.Add(message); } }
        public void Error(string message, Exception? exception = null) { }
    }

    private sealed class HangingFlushDisposeStream(bool hangFlush, bool hangDispose) : Stream
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FlushStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DisposeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int FlushCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public void Release() => _release.TrySetResult();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushCalls++;
            FlushStarted.TrySetResult();
            if (hangFlush)
            {
                await _release.Task.ConfigureAwait(false);
            }
        }

        public override async ValueTask DisposeAsync()
        {
            DisposeCalls++;
            DisposeStarted.TrySetResult();
            if (hangDispose)
            {
                await _release.Task.ConfigureAwait(false);
            }
        }
    }

    private sealed class ThrowingDisposeStream : Stream
    {
        public int FlushCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushCalls++;
            return Task.CompletedTask;
        }

        public override ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return ValueTask.FromException(new IOException("SMB disconnected"));
        }
    }

    private sealed class StubSmsApiClient(
        Func<string, CancellationToken, Task<SmsCreateRecordingResponse>> handler) : ISmsApiClient
    {
        public Task<SmsCreateRecordingResponse> CreateRecordingAsync(string username, CancellationToken cancellationToken = default) =>
            handler(username, cancellationToken);
    }

    [Fact]
    public async Task RecorderLifecycleGate_SerializesControlTasksDrainsOnStopAndDisposesAtomically()
    {
        using var gate = new RecorderLifecycleGate();
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task startTask = gate.ExecuteStartAsync(CancellationToken.None, async runToken =>
        {
            Assert.False(runToken.IsCancellationRequested);
            startEntered.TrySetResult();
            await startRelease.Task;
        });

        await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.ExecuteStartAsync(CancellationToken.None, _ => Task.CompletedTask));

        // Pause cancels the current runToken and deduplicates concurrent callers.
        var pauseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausingSnap = new RecorderStateSnapshot(1, RecorderState.Pausing, "lab", 0, 8, 0, null);
        bool runCanceled = false;

        Task pause1 = gate.ExecutePauseAsync(
            () => pausingSnap,
            async (snap, cancelRunAsync, clearSlot) =>
            {
                Assert.Same(pausingSnap, snap);
                await cancelRunAsync();
                runCanceled = true;
                pauseEntered.TrySetResult();
                await pauseRelease.Task;
                clearSlot();
            });

        await pauseEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(runCanceled);
        Task pause2 = gate.ExecutePauseAsync(() => pausingSnap, (_, _, _) => Task.CompletedTask);
        Assert.Same(pause1, pause2);

        // Stop drains all in-flight control tasks before finishing.
        bool drained = false;
        Task stopTask = gate.ExecuteStopAsync(async () =>
        {
            await gate.RequestStopAndCancelAsync();
            await gate.AwaitAllInFlightControlTasksAsync();
            drained = true;
        });

        Assert.False(drained);
        startRelease.SetResult();
        pauseRelease.SetResult();
        await Task.WhenAll(startTask, pause1, stopTask).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(drained);
        Assert.True(gate.IsStopRequested);

        // Concurrent/repeated TryDispose succeeds exactly once.
        Assert.True(gate.TryDispose());
        Assert.False(gate.TryDispose());
        Assert.True(gate.IsDisposed);
    }

    [Fact]
    public async Task RecorderLifecycleGate_PreCanceledStartRemainsStartableAndResumeDeduplicatesAndBlocksDuringPause()
    {
        using var gate = new RecorderLifecycleGate();

        // Pre-canceled start does not burn the one-shot start slot.
        await gate.ExecuteStartAsync(new CancellationToken(canceled: true), _ => Task.CompletedTask);
        bool started = false;
        await gate.ExecuteStartAsync(CancellationToken.None, _ =>
        {
            started = true;
            return Task.CompletedTask;
        });
        Assert.True(started);

        // Resume deduplicates concurrent callers while in flight.
        var resumeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int resumeRuns = 0;

        Task r1 = gate.ExecuteResumeAsync(
            () => true,
            CancellationToken.None,
            async (_, clearSlot) =>
            {
                resumeRuns++;
                resumeEntered.TrySetResult();
                await resumeRelease.Task;
                clearSlot();
            });

        await resumeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task r2 = gate.ExecuteResumeAsync(() => true, CancellationToken.None, (_, _) =>
        {
            resumeRuns++;
            return Task.CompletedTask;
        });
        Assert.Same(r1, r2);
        resumeRelease.SetResult();
        await r1.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, resumeRuns);

        // Resume is ignored while a Pause is still active.
        var pauseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausingSnap = new RecorderStateSnapshot(2, RecorderState.Pausing, "lab", 0, 8, 0, null);
        Task p1 = gate.ExecutePauseAsync(
            () => pausingSnap,
            async (_, _, clearSlot) =>
            {
                pauseEntered.TrySetResult();
                await pauseRelease.Task;
                clearSlot();
            });
        await pauseEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        bool resumeRanDuringPause = false;
        await gate.ExecuteResumeAsync(() => true, CancellationToken.None, (_, _) =>
        {
            resumeRanDuringPause = true;
            return Task.CompletedTask;
        });
        Assert.False(resumeRanDuringPause);

        pauseRelease.SetResult();
        await p1.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void RecorderStateMachine_StatefulTransitionsFreezeClockRollbackResumeAndIsolateSubscribers()
    {
        var time = new ManualTimeProvider();
        var options = new RecorderOptions { MaxRestartAttempts = 2 };
        var sm = new RecorderStateMachine("lab-01", options, time);

        Assert.Equal(RecorderState.Ready, sm.GetSnapshot().State);
        Assert.Equal(TimeSpan.Zero, sm.Elapsed);

        Assert.NotNull(sm.TryTransition(RecorderState.Initializing, stopRequested: false));
        Assert.NotNull(sm.TryTransitionToRecording(startClock: true, stopRequested: false));
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30), sm.Elapsed);

        // Pausing freezes elapsed at 30 s.
        Assert.NotNull(sm.TryTransition(RecorderState.Pausing, stopRequested: false));
        Assert.NotNull(sm.TryTransition(RecorderState.Paused, stopRequested: false));
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(TimeSpan.FromSeconds(30), sm.Elapsed);

        // Caller-cancelled Resume rolls Initializing back to Paused without advancing elapsed.
        Assert.NotNull(sm.TryTransition(RecorderState.Initializing, stopRequested: false));
        RecorderStateSnapshot? rolledBack = sm.TryRollbackResumeToPaused(stopRequested: false);
        Assert.NotNull(rolledBack);
        Assert.Equal(RecorderState.Paused, rolledBack.State);
        Assert.Equal(TimeSpan.FromSeconds(30), sm.Elapsed);

        // Planned display restart does not burn consecutive failure attempts; failures exhaust at MaxRestartAttempts.
        Assert.NotNull(sm.TryTransition(RecorderState.Initializing, stopRequested: false));
        Assert.NotNull(sm.TryTransitionToRecording(startClock: true, stopRequested: false));
        time.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(TimeSpan.FromSeconds(45), sm.Elapsed);

        Assert.True(sm.TryBeginRestartAttempt(plannedAttempt: true, stopRequested: false, out int plannedAttemptNum, out RecorderStateSnapshot? plannedSnap, out bool plannedExhausted));
        Assert.False(plannedExhausted);
        Assert.True(plannedSnap!.IsPlannedRestart);
        Assert.Equal(0, plannedAttemptNum);

        Assert.NotNull(sm.TryTransitionToRecording(startClock: false, stopRequested: false));
        Assert.True(sm.TryBeginRestartAttempt(plannedAttempt: false, stopRequested: false, out int attempt1, out _, out bool ex1));
        Assert.False(ex1);
        Assert.Equal(1, attempt1);

        Assert.NotNull(sm.TryTransitionToRecording(startClock: false, stopRequested: false));
        Assert.True(sm.TryBeginRestartAttempt(plannedAttempt: false, stopRequested: false, out int attempt2, out _, out bool ex2));
        Assert.False(ex2);
        Assert.Equal(2, attempt2);

        Assert.NotNull(sm.TryTransitionToRecording(startClock: false, stopRequested: false));
        Assert.False(sm.TryBeginRestartAttempt(plannedAttempt: false, stopRequested: false, out _, out _, out bool ex3));
        Assert.True(ex3);

        RecorderStateSnapshot? errorSnap = sm.TryTransitionToError("exhausted", stopRequested: false);
        Assert.NotNull(errorSnap);
        Assert.Equal(RecorderState.Error, sm.GetSnapshot().State);

        // Notify delivers to subsequent subscribers even when an earlier subscriber throws.
        var delivered = new List<RecorderState>();
        Action<RecorderStateSnapshot> handlers = _ => throw new InvalidOperationException("boom");
        handlers += snap => delivered.Add(snap.State);
        RecorderStateMachine.Notify(handlers, errorSnap, NullRecorderDiagnostics.Instance);
        Assert.Equal([RecorderState.Error], delivered);
    }
}
