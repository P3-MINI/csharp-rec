using p3_rec;
using Xunit;

namespace p3_rec.Tests;

public sealed class RestartPolicyAndWatchdogTests
{
    [Fact]
    public void RestartPolicy_ConsumesAttemptsUntilConsecutiveLimit()
    {
        var policy = new RestartPolicy(RecorderOptions.Default with { MaxRestartAttempts = 2, MaxTotalRestarts = null });

        Assert.True(policy.TryBeginAttempt(out int first));
        Assert.True(policy.TryBeginAttempt(out int second));
        Assert.False(policy.TryBeginAttempt(out _));

        Assert.Equal(1, first);
        Assert.Equal(2, second);
        Assert.True(policy.IsExhausted);
        Assert.Equal(2, policy.TotalRestarts);
    }

    [Fact]
    public void RestartPolicy_StableSessionResetsConsecutiveButNotTotal()
    {
        var policy = new RestartPolicy(RecorderOptions.Default with
        {
            MaxRestartAttempts = 1,
            MaxTotalRestarts = null,
            RestartStabilityWindow = TimeSpan.FromSeconds(60)
        });

        Assert.True(policy.TryBeginAttempt(out _));
        policy.OnSessionEnded(TimeSpan.FromSeconds(10));
        Assert.True(policy.IsExhausted);

        policy.OnSessionEnded(TimeSpan.FromSeconds(61));
        Assert.False(policy.IsExhausted);
        Assert.Equal(0, policy.ConsecutiveFailures);
        Assert.Equal(1, policy.TotalRestarts);
    }

    [Fact]
    public void RestartPolicy_OptionalTotalCapIsEnforced()
    {
        var policy = new RestartPolicy(RecorderOptions.Default with
        {
            MaxRestartAttempts = 1,
            MaxTotalRestarts = 2,
            RestartStabilityWindow = TimeSpan.FromSeconds(1)
        });

        Assert.True(policy.TryBeginAttempt(out _));
        policy.OnSessionEnded(TimeSpan.FromSeconds(5));
        Assert.True(policy.TryBeginAttempt(out _));
        policy.OnSessionEnded(TimeSpan.FromSeconds(5));

        Assert.True(policy.IsExhausted);
        Assert.False(policy.TryBeginAttempt(out _));
    }

    [Fact]
    public void RestartPolicy_BackoffIsCappedAndZeroForPlannedAttempts()
    {
        var policy = new RestartPolicy(RecorderOptions.Default);

        Assert.Equal(TimeSpan.Zero, policy.GetBackoffDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(2), policy.GetBackoffDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(16), policy.GetBackoffDelay(4));
        Assert.Equal(TimeSpan.FromSeconds(30), policy.GetBackoffDelay(8));
    }

    [Fact]
    public void StallWatchdog_ReportsIdleTargetOnceAndRearms()
    {
        var target = new FakeTarget { IdleTime = TimeSpan.FromSeconds(25) };
        var stalled = new List<FakeTarget>();
        var watchdog = new StallWatchdog<FakeTarget>(
            TimeSpan.FromSeconds(20),
            TimeProvider.System,
            NullRecorderDiagnostics.Instance,
            () => target,
            stalled.Add);

        watchdog.Check();
        watchdog.Check();

        Assert.Single(stalled);
        Assert.Equal(1, target.ResetCount);
    }

    [Fact]
    public void StallWatchdog_IgnoresActiveOrMissingTarget()
    {
        FakeTarget? target = null;
        int reports = 0;
        var watchdog = new StallWatchdog<FakeTarget>(
            TimeSpan.FromSeconds(20),
            TimeProvider.System,
            NullRecorderDiagnostics.Instance,
            () => target,
            _ => reports++);

        watchdog.Check();
        target = new FakeTarget { IdleTime = TimeSpan.FromSeconds(5) };
        watchdog.Check();

        Assert.Equal(0, reports);
    }

    [Fact]
    public async Task StallWatchdog_DisabledWhenTimeoutIsZero()
    {
        var watchdog = new StallWatchdog<FakeTarget>(
            TimeSpan.Zero,
            TimeProvider.System,
            NullRecorderDiagnostics.Instance,
            () => null,
            _ => { });

        watchdog.Start(CancellationToken.None);

        Assert.False(watchdog.IsEnabled);
        await watchdog.Completion.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task StallWatchdog_KeepsRunningAfterACheckThrows()
    {
        var time = new ManualTimeProvider();
        int calls = 0;
        var secondCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdog = new StallWatchdog<FakeTarget>(
            TimeSpan.FromSeconds(10),
            time,
            NullRecorderDiagnostics.Instance,
            () =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new InvalidOperationException("transient");
                }

                secondCheck.TrySetResult();
                return null;
            },
            _ => { });
        using var cts = new CancellationTokenSource();

        watchdog.Start(cts.Token);
        await time.AdvanceUntilAsync(secondCheck.Task, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
        cts.Cancel();

        Assert.True(calls >= 2);
    }

    [Theory]
    [InlineData(RecorderState.Ready, RecorderState.Initializing, true)]
    [InlineData(RecorderState.Ready, RecorderState.Stopping, true)]
    [InlineData(RecorderState.Ready, RecorderState.Paused, false)]
    [InlineData(RecorderState.Initializing, RecorderState.Initializing, false)]
    [InlineData(RecorderState.Initializing, RecorderState.Recording, true)]
    [InlineData(RecorderState.Recording, RecorderState.Restarting, true)]
    [InlineData(RecorderState.Recording, RecorderState.Pausing, true)]
    [InlineData(RecorderState.Restarting, RecorderState.Pausing, true)]
    [InlineData(RecorderState.Pausing, RecorderState.Paused, true)]
    [InlineData(RecorderState.Pausing, RecorderState.Stopping, true)]
    [InlineData(RecorderState.Paused, RecorderState.Initializing, true)]
    [InlineData(RecorderState.Paused, RecorderState.Stopping, true)]
    [InlineData(RecorderState.Paused, RecorderState.Recording, false)]
    [InlineData(RecorderState.Restarting, RecorderState.Recording, true)]
    [InlineData(RecorderState.Recording, RecorderState.Error, true)]
    [InlineData(RecorderState.Error, RecorderState.Error, true)]
    [InlineData(RecorderState.Error, RecorderState.Recording, false)]
    [InlineData(RecorderState.Error, RecorderState.Stopped, false)]
    [InlineData(RecorderState.Recording, RecorderState.Stopping, true)]
    [InlineData(RecorderState.Stopping, RecorderState.Stopped, true)]
    [InlineData(RecorderState.Stopping, RecorderState.Recording, false)]
    [InlineData(RecorderState.Stopped, RecorderState.Stopped, false)]
    [InlineData(RecorderState.Stopped, RecorderState.Restarting, false)]
    public void RecorderStateMachine_TransitionTable(RecorderState from, RecorderState to, bool allowed)
    {
        Assert.Equal(allowed, RecorderStateMachine.CanTransition(from, to));
    }

    private sealed class FakeTarget : IProgressTracked
    {
        public TimeSpan IdleTime { get; set; }
        public int ResetCount { get; private set; }

        public void ResetIdleTimer()
        {
            ResetCount++;
            IdleTime = TimeSpan.Zero;
        }
    }
}
