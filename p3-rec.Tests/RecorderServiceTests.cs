using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using p3_rec;
using Xunit;

namespace p3_rec.Tests;

public sealed class RecorderServiceTests
{
    private const string ValidSmsJson = """
        {
            "ip": "10.0.0.5",
            "hostname": "lab-remote-07",
            "filename": "secret-9f8e7d6c.ts",
            "path": {
                "linux": "/home2/samba/p3/secret-9f8e7d6c.ts",
                "windows": "\\\\nonus\\teachers\\p3\\secret-9f8e7d6c.ts"
            }
        }
        """;

    private static RecorderOptions FastTestOptions => RecorderOptions.Default with
    {
        GracefulStopTimeout = TimeSpan.FromMilliseconds(150),
        KillTimeout = TimeSpan.FromMilliseconds(150),
        CopyDrainTimeout = TimeSpan.FromMilliseconds(200),
        ExitDrainTimeout = TimeSpan.FromMilliseconds(200),
        FlushDisposeTimeout = TimeSpan.FromMilliseconds(200),
        StderrDrainTimeout = TimeSpan.FromMilliseconds(100),
        FlushInterval = TimeSpan.Zero,
        RestartDelay = TimeSpan.Zero,
        MaxRestartAttempts = 0,
        MaxTotalRestarts = 10,
        StallTimeout = TimeSpan.Zero,
        DisplayChangeDebounce = TimeSpan.Zero
    };

    private static string BuildSmsJson(string filename, string hostname = "lab-remote-07") => $$"""
        {
            "ip": "10.0.0.5",
            "hostname": "{{hostname}}",
            "filename": "{{filename}}",
            "path": {
                "linux": "/home2/samba/p3/{{filename}}",
                "windows": "\\\\nonus\\teachers\\p3\\{{filename}}"
            }
        }
        """;

    [Fact]
    public async Task FullLifecycle_MockedHttpRequest_CopiesBytesTracksElapsedAndStopsCleanly()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = FakeRecordingStorage.InMemory(out NonClosingMemoryStream captured);
        var fakeProcess = new FakeFFmpegProcess();
        var runner = new FakeFFmpegRunner(_ => fakeProcess);
        var env = new FakeHostEnvironment { Username = "student1", Hostname = "local-pc", Platform = OSPlatform.Linux };
        var time = new ManualTimeProvider();

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions, time);
        var snapshots = new ConcurrentQueue<RecorderStateSnapshot>();
        recorder.StateChanged += snap => snapshots.Enqueue(snap);

        await recorder.StartAsync();

        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.Equal("lab-remote-07", recorder.Hostname);
        Assert.Equal(1, handler.CallCount);
        Assert.Single(storage.OpenedPaths, "/home2/samba/p3/secret-9f8e7d6c.ts");

        byte[] payload = [0x47, 0x01, 0x02, 0x03, 0x04];
        fakeProcess.EmitStdout(payload);
        time.Advance(TimeSpan.FromSeconds(42));
        Assert.Equal(TimeSpan.FromSeconds(42), recorder.Elapsed);

        await recorder.StopAsync();

        Assert.Equal(RecorderState.Stopped, recorder.State);
        Assert.True(fakeProcess.QuitSent);
        Assert.False(fakeProcess.Killed);
        Assert.True(fakeProcess.Disposed);
        Assert.Equal(payload, captured.ToArray());

        time.Advance(TimeSpan.FromSeconds(100));
        Assert.Equal(TimeSpan.FromSeconds(42), recorder.Elapsed);

        RecorderStateSnapshot[] list = snapshots.ToArray();
        Assert.Equal([RecorderState.Initializing, RecorderState.Recording, RecorderState.Stopping, RecorderState.Stopped], list.Select(s => s.State));
        // Sequence numbers must be strictly increasing.
        for (int i = 1; i < list.Length; i++)
        {
            Assert.True(list[i].Sequence > list[i - 1].Sequence);
        }
    }

    [Fact]
    public async Task FullLifecycle_WindowsPlatform_ValidatesUncPathAndRecords()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = FakeRecordingStorage.InMemory(out NonClosingMemoryStream captured);
        var fakeProcess = new FakeFFmpegProcess();
        var runner = new FakeFFmpegRunner(_ => fakeProcess);
        var env = new FakeHostEnvironment { Username = "student1", Hostname = "win-lab", Platform = OSPlatform.Windows };

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);
        await recorder.StartAsync();

        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.Single(storage.OpenedPaths, @"\\nonus\teachers\p3\secret-9f8e7d6c.ts");

        fakeProcess.EmitStdout([0x47, 0x99]);
        await recorder.StopAsync();

        Assert.Equal(RecorderState.Stopped, recorder.State);
        Assert.Equal([0x47, 0x99], captured.ToArray());
    }

    [Fact]
    public async Task StartAsync_EnvironmentValidationFailure_FailsFastWithoutCallingSmsApi()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = FakeRecordingStorage.InMemory(out _);
        var realValidator = new FFmpegProcessRunner();
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess(), realValidator.ValidateEnvironment);
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        env.EnvironmentVariables["XDG_SESSION_TYPE"] = "wayland";

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);
        await recorder.StartAsync();

        Assert.Equal(RecorderState.Error, recorder.State);
        Assert.Contains("Wayland", recorder.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.CallCount);
        Assert.Equal(0, runner.StartCount);
    }

    [Fact]
    public async Task StartAsync_CalledTwice_ThrowsInvalidOperation()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = FakeRecordingStorage.InMemory(out _);
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);
        await recorder.StartAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.StartAsync());
    }

    [Fact]
    public async Task StartAsync_ExternalCancellation_DoesNotMisreportError()
    {
        using var cts = new CancellationTokenSource();
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            requestStarted.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = FakeRecordingStorage.InMemory(out _);
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);
        Task startTask = recorder.StartAsync(cts.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        cts.Cancel();
        await startTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.NotEqual(RecorderState.Error, recorder.State);
        Assert.Null(recorder.ErrorMessage);
    }

    [Fact]
    public async Task StartAsync_StorageFailure_DoesNotLeakSecretFilenameInErrorMessage()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = new FakeRecordingStorage(path =>
            throw new UnauthorizedAccessException($"Access to the path '{path}' is denied."));
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);
        await recorder.StartAsync();

        Assert.Equal(RecorderState.Error, recorder.State);
        Assert.Equal(0, runner.StartCount);
        Assert.NotNull(recorder.ErrorMessage);
        Assert.DoesNotContain("secret-9f8e7d6c", recorder.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/home2/samba/", recorder.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ThrottledFlushInterval_AvoidsFlushingEverySmallRead()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        var options = FastTestOptions with { FlushInterval = TimeSpan.FromSeconds(10), CopyBufferSize = 4096 };
        using var api = HttpSmsApiClient.Create(options, handler);
        var storage = FakeRecordingStorage.InMemory(out NonClosingMemoryStream captured);
        var fakeProcess = new FakeFFmpegProcess();
        var runner = new FakeFFmpegRunner(_ => fakeProcess);
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        var time = new ManualTimeProvider();

        await using var recorder = new RecorderService(api, storage, runner, env, options, time);
        await recorder.StartAsync();

        // Emit 3 tiny chunks (< bufferSize) within 10s -> wait deterministically for all 9 bytes, then verify 0 flushes.
        fakeProcess.EmitStdout([1, 2, 3]);
        fakeProcess.EmitStdout([4, 5, 6]);
        fakeProcess.EmitStdout([7, 8, 9]);
        await captured.WaitForLengthAsync(9, TimeSpan.FromSeconds(2));
        Assert.Equal(0, captured.FlushCount);

        // Advancing time past FlushInterval causes the next small write to flush BEFORE StopAsync is called.
        time.Advance(TimeSpan.FromSeconds(11));
        fakeProcess.EmitStdout([10]);
        await captured.WaitForFlushAsync(1, TimeSpan.FromSeconds(2));
        Assert.True(captured.FlushCount >= 1);

        await recorder.StopAsync();
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], captured.ToArray());
    }

    [Fact]
    public async Task MidRecordingStorageWriteError_ImmediatelyKillsFFmpegAndTransitionsToError()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var faultingStream = new FaultingOutputStream(
            failAfterBytes: 4,
            new IOException("SMB connection dropped to /home2/samba/p3/secret-9f8e7d6c.ts"));
        var storage = new FakeRecordingStorage(_ => faultingStream);
        var fakeProcess = new FakeFFmpegProcess(ignoreQuit: true);
        var runner = new FakeFFmpegRunner(_ => fakeProcess);
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);
        var errorReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.StateChanged += snap =>
        {
            if (snap.State == RecorderState.Error)
            {
                errorReached.TrySetResult();
            }
        };

        await recorder.StartAsync();
        fakeProcess.EmitStdout([1, 2, 3, 4]);
        fakeProcess.EmitStdout([5, 6, 7, 8]);

        await errorReached.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(RecorderState.Error, recorder.State);
        Assert.True(fakeProcess.Killed);
        Assert.False(fakeProcess.QuitSent);
        Assert.True(faultingStream.WasDisposed);
        Assert.DoesNotContain("secret-9f8e7d6c", recorder.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    private static FakeHttpMessageHandler SegmentHandler(string prefix)
    {
        int apiCalls = 0;
        return new FakeHttpMessageHandler((_, _) =>
        {
            int n = Interlocked.Increment(ref apiCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BuildSmsJson($"{prefix}-{n}.ts"), Encoding.UTF8, "application/json")
            });
        });
    }

    [Fact]
    public async Task MidRecordingStorageWriteError_WithRetriesAvailable_RestartsIntoNewSegment()
    {
        var options = FastTestOptions with { MaxRestartAttempts = 2 };
        using var api = HttpSmsApiClient.Create(options, SegmentHandler("wfail"));

        var secondStream = new NonClosingMemoryStream();
        int opens = 0;
        var storage = new FakeRecordingStorage(_ =>
            Interlocked.Increment(ref opens) == 1
                ? new FaultingOutputStream(0, new IOException("SMB dropped"))
                : secondStream);

        var processes = new List<FakeFFmpegProcess>();
        var runner = new FakeFFmpegRunner(_ =>
        {
            var p = new FakeFFmpegProcess(ignoreQuit: true);
            processes.Add(p);
            return p;
        });

        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        await using var recorder = new RecorderService(api, storage, runner, env, options);

        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.StateChanged += snap =>
        {
            if (snap.State == RecorderState.Recording && snap.TotalRestartCount == 1)
            {
                recovered.TrySetResult();
            }
        };

        await recorder.StartAsync();
        processes[0].EmitStdout([1, 2, 3]);
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(processes[0].Killed);
        Assert.Equal(["/home2/samba/p3/wfail-1.ts", "/home2/samba/p3/wfail-2.ts"], storage.OpenedPaths);

        processes[1].EmitStdout([4, 5]);
        await secondStream.WaitForLengthAsync(2, TimeSpan.FromSeconds(2));
        await recorder.StopAsync();
        Assert.Equal(RecorderState.Stopped, recorder.State);
        Assert.Equal([4, 5], secondStream.ToArray());
    }

    [Fact]
    public async Task StalledStorageWrite_WatchdogKillsSessionAndRestartsIntoNewSegment()
    {
        var options = FastTestOptions with
        {
            MaxRestartAttempts = 2,
            StallTimeout = TimeSpan.FromSeconds(20)
        };
        using var api = HttpSmsApiClient.Create(options, SegmentHandler("stall"));

        var stallingStream = new StallingOutputStream();
        var secondStream = new NonClosingMemoryStream();
        int opens = 0;
        var storage = new FakeRecordingStorage(_ =>
            Interlocked.Increment(ref opens) == 1 ? stallingStream : secondStream);

        var processes = new List<FakeFFmpegProcess>();
        var runner = new FakeFFmpegRunner(_ =>
        {
            var p = new FakeFFmpegProcess();
            processes.Add(p);
            return p;
        });

        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        var time = new ManualTimeProvider();
        await using var recorder = new RecorderService(api, storage, runner, env, options, time);

        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RecorderStateSnapshot? restartingSnap = null;
        recorder.StateChanged += snap =>
        {
            if (snap.State == RecorderState.Restarting)
            {
                restartingSnap ??= snap;
            }

            if (snap.State == RecorderState.Recording && snap.TotalRestartCount == 1)
            {
                recovered.TrySetResult();
            }
        };

        await recorder.StartAsync();
        processes[0].EmitStdout([1, 2, 3]);
        await stallingStream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // UI would still say "Recording"; advance virtual time until the watchdog notices and recovery completes.
        await time.AdvanceUntilAsync(recovered.Task, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        Assert.True(processes[0].Killed);
        Assert.False(processes[0].QuitSent);
        Assert.Equal(2, storage.OpenedPaths.Count);
        Assert.NotNull(restartingSnap);
        Assert.False(restartingSnap!.IsPlannedRestart);
        Assert.Equal(1, recorder.RestartCount);

        await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RecorderState.Stopped, recorder.State);
    }

    [Fact]
    public async Task HealthyRecording_WatchdogDoesNotRestartWhileDataFlows()
    {
        var options = FastTestOptions with { MaxRestartAttempts = 2, StallTimeout = TimeSpan.FromSeconds(20) };
        using var api = HttpSmsApiClient.Create(options, SegmentHandler("ok"));
        var storage = FakeRecordingStorage.InMemory(out NonClosingMemoryStream captured);
        var fakeProcess = new FakeFFmpegProcess();
        var runner = new FakeFFmpegRunner(_ => fakeProcess);
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        var time = new ManualTimeProvider();

        await using var recorder = new RecorderService(api, storage, runner, env, options, time);
        await recorder.StartAsync();

        for (int i = 1; i <= 12; i++)
        {
            fakeProcess.EmitStdout([(byte)i]);
            await captured.WaitForLengthAsync(i, TimeSpan.FromSeconds(2));
            time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(5);
        }

        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.Equal(0, recorder.RestartCount);
        Assert.Equal(1, runner.StartCount);
        await recorder.StopAsync();
    }

    [Fact]
    public async Task DisplayConfigurationChanged_RestartsCaptureWithoutCountingAsFailure()
    {
        var options = FastTestOptions with { MaxRestartAttempts = 0 };
        using var api = HttpSmsApiClient.Create(options, SegmentHandler("disp"));
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());

        var processes = new List<FakeFFmpegProcess>();
        var runner = new FakeFFmpegRunner(_ =>
        {
            var p = new FakeFFmpegProcess();
            processes.Add(p);
            return p;
        });

        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        await using var recorder = new RecorderService(api, storage, runner, env, options);

        var snapshots = new ConcurrentQueue<RecorderStateSnapshot>();
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.StateChanged += snap =>
        {
            snapshots.Enqueue(snap);
            if (snap.State == RecorderState.Recording && runner.StartCount == 2)
            {
                restarted.TrySetResult();
            }
        };

        await recorder.StartAsync();
        recorder.NotifyDisplayConfigurationChanged();
        await restarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        RecorderStateSnapshot planned = Assert.Single(snapshots, s => s.State == RecorderState.Restarting);
        Assert.True(planned.IsPlannedRestart);
        Assert.Equal(0, planned.ConsecutiveRestartAttempt);
        Assert.Equal(0, recorder.RestartCount);
        Assert.True(processes[0].QuitSent);
        Assert.False(processes[0].Killed);
        Assert.Equal(2, storage.OpenedPaths.Count);
        Assert.Null(recorder.ErrorMessage);

        await recorder.StopAsync();
    }

    private static async Task<(RecorderService Recorder, HttpSmsApiClient Api, List<FakeFFmpegProcess> Processes, TaskCompletionSource<RecorderStateSnapshot> Settled)>
        StartWithCrashAsync(RecorderOptions options, HttpMessageHandler handler, IRecordingStorage storage, int settleOnRestartCount, TimeProvider? timeProvider = null)
    {
        var api = HttpSmsApiClient.Create(options, handler);
        var processes = new List<FakeFFmpegProcess>();
        var runner = new FakeFFmpegRunner(_ =>
        {
            var p = new FakeFFmpegProcess();
            lock (processes)
            {
                processes.Add(p);
            }

            return p;
        });

        var recorder = new RecorderService(
            api,
            storage,
            runner,
            new FakeHostEnvironment { Platform = OSPlatform.Linux },
            options,
            timeProvider);
        var settled = new TaskCompletionSource<RecorderStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.StateChanged += snap =>
        {
            if (snap.State == RecorderState.Error ||
                (snap.State == RecorderState.Recording && snap.TotalRestartCount == settleOnRestartCount))
            {
                settled.TrySetResult(snap);
            }
        };

        await recorder.StartAsync();
        processes[0].CompleteWithExit(1, "crash");
        return (recorder, api, processes, settled);
    }

    [Fact]
    public async Task RestartLoop_SmsServerFailsDuringRetry_KeepsRetryingAndRecovers()
    {
        int calls = 0;
        var handler = new FakeHttpMessageHandler((_, _) =>
        {
            int n = Interlocked.Increment(ref calls);
            return Task.FromResult(n == 2
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(BuildSmsJson($"sms-{n}.ts"), Encoding.UTF8, "application/json")
                });
        });
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());

        (RecorderService recorder, HttpSmsApiClient api, _, TaskCompletionSource<RecorderStateSnapshot> settled) = await StartWithCrashAsync(
            FastTestOptions with { MaxRestartAttempts = 3 }, handler, storage, settleOnRestartCount: 2);
        using (api)
        await using (recorder)
        {
            RecorderStateSnapshot final = await settled.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(RecorderState.Recording, final.State);
            Assert.Equal(["/home2/samba/p3/sms-1.ts", "/home2/samba/p3/sms-3.ts"], storage.OpenedPaths);
        }
    }

    [Fact]
    public async Task RestartLoop_SessionStartFailsDuringRetry_KeepsRetryingAndRecovers()
    {
        int opens = 0;
        var storage = new FakeRecordingStorage(_ => Interlocked.Increment(ref opens) == 2
            ? throw new RecordingStorageException("Recording storage is not accessible.")
            : new NonClosingMemoryStream());

        (RecorderService recorder, HttpSmsApiClient api, _, TaskCompletionSource<RecorderStateSnapshot> settled) = await StartWithCrashAsync(
            FastTestOptions with { MaxRestartAttempts = 3 }, SegmentHandler("open"), storage, settleOnRestartCount: 2);
        using (api)
        await using (recorder)
        {
            RecorderStateSnapshot final = await settled.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(RecorderState.Recording, final.State);
            Assert.Equal(3, storage.OpenedPaths.Count);
        }
    }

    [Fact]
    public async Task RestartLoop_RetriesExhausted_ShowLastFailureInError()
    {
        var handler = new FakeHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(BuildSmsJson("only.ts"), Encoding.UTF8, "application/json")
        }));
        int opens = 0;
        var storage = new FakeRecordingStorage(_ => Interlocked.Increment(ref opens) == 1
            ? new NonClosingMemoryStream()
            : throw new RecordingStorageException("Recording storage is not accessible."));

        (RecorderService recorder, HttpSmsApiClient api, _, TaskCompletionSource<RecorderStateSnapshot> settled) = await StartWithCrashAsync(
            FastTestOptions with { MaxRestartAttempts = 2 }, handler, storage, settleOnRestartCount: -1);
        using (api)
        await using (recorder)
        {
            RecorderStateSnapshot final = await settled.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(RecorderState.Error, final.State);
            Assert.Contains("not accessible", final.ErrorMessage, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DisplayChange_AfterStableSession_RestoresRetryBudget()
    {
        // One retry allowed. Crash #1 uses it; a long healthy session then ends with a planned display restart,
        // which must reset the budget so crash #2 can still recover instead of going straight to Error.
        var options = FastTestOptions with
        {
            MaxRestartAttempts = 1,
            RestartStabilityWindow = TimeSpan.FromSeconds(60)
        };
        var time = new ManualTimeProvider();
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());
        (RecorderService recorder, HttpSmsApiClient api, List<FakeFFmpegProcess> processes, TaskCompletionSource<RecorderStateSnapshot> firstRecovery) =
            await StartWithCrashAsync(options, SegmentHandler("budget"), storage, settleOnRestartCount: 1, timeProvider: time);
        using (api)
        await using (recorder)
        {
            Assert.Equal(RecorderState.Recording, (await firstRecovery.Task.WaitAsync(TimeSpan.FromSeconds(3))).State);

            time.Advance(TimeSpan.FromSeconds(65)); // session #2 outlives the stability window deterministically
            var afterDisplay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var final = new TaskCompletionSource<RecorderStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            recorder.StateChanged += snap =>
            {
                if (snap.State == RecorderState.Recording && processes.Count == 3)
                {
                    afterDisplay.TrySetResult();
                }

                if (snap.State == RecorderState.Error || (snap.State == RecorderState.Recording && snap.TotalRestartCount == 2))
                {
                    final.TrySetResult(snap);
                }
            };

            recorder.NotifyDisplayConfigurationChanged();
            await afterDisplay.Task.WaitAsync(TimeSpan.FromSeconds(3));
            processes[2].CompleteWithExit(1, "crash right after display change");

            RecorderStateSnapshot result = await final.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(RecorderState.Recording, result.State);
        }
    }

    [Fact]
    public async Task SmsClientUnexpectedException_ShowsSafeMessageWithoutInternals()
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            throw new ArgumentException("Username cannot be empty.", "username"));
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());
        await using var recorder = new RecorderService(
            api, storage, runner, new FakeHostEnvironment { Platform = OSPlatform.Linux }, FastTestOptions);

        await recorder.StartAsync();

        Assert.Equal(RecorderState.Error, recorder.State);
        Assert.DoesNotContain("Parameter", recorder.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("TA", recorder.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisplayConfigurationChanged_WhenDisabled_DoesNothing()
    {
        var options = FastTestOptions with { RestartOnDisplayChange = false };
        using var api = HttpSmsApiClient.Create(options, SegmentHandler("off"));
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, options);
        await recorder.StartAsync();
        recorder.NotifyDisplayConfigurationChanged();

        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.Equal(1, runner.StartCount);
        await recorder.StopAsync();
        Assert.Equal(1, runner.StartCount);
    }

    [Fact]
    public async Task HungStorageOpen_TimesOutInsteadOfBlockingForever()
    {
        var options = FastTestOptions with { StorageOpenTimeout = TimeSpan.FromMilliseconds(200) };
        using var api = HttpSmsApiClient.Create(options, FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson));
        using var release = new ManualResetEventSlim(false);
        // Synchronous block, like FileStream ctor on a hung CIFS mount.
        var storage = new FakeRecordingStorage(_ =>
        {
            release.Wait(TimeSpan.FromSeconds(10));
            return new NonClosingMemoryStream();
        });
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, options);
        await recorder.StartAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(RecorderState.Error, recorder.State);
        Assert.Contains("did not respond", recorder.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-9f8e7d6c", recorder.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, runner.StartCount);
        release.Set();
    }

    [Fact]
    public async Task StalledStorageWrite_StopAsyncCompletesWithinBoundedTimeoutIncludingMonitors()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        var options = FastTestOptions with
        {
            CopyDrainTimeout = TimeSpan.FromMilliseconds(150),
            FlushDisposeTimeout = TimeSpan.FromMilliseconds(150)
        };
        using var api = HttpSmsApiClient.Create(options, handler);
        var stallingStream = new StallingOutputStream();
        var storage = new FakeRecordingStorage(_ => stallingStream);
        var fakeProcess = new FakeFFmpegProcess();
        var runner = new FakeFFmpegRunner(_ => fakeProcess);
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, options);
        await recorder.StartAsync();

        fakeProcess.EmitStdout([1, 2, 3, 4]);
        await stallingStream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(RecorderState.Stopped, recorder.State);
        Assert.True(stallingStream.WasDisposed);
    }

    [Fact]
    public async Task AbruptFFmpegDeath_SlowCopyDrainCanceledDuringCleanup_StillRecoversAutomatically()
    {
        int apiCalls = 0;
        var handler = new FakeHttpMessageHandler((_, _) =>
        {
            int n = Interlocked.Increment(ref apiCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BuildSmsJson($"drain-{n}.ts"), Encoding.UTF8, "application/json")
            });
        });

        var options = FastTestOptions with
        {
            MaxRestartAttempts = 2,
            RestartDelay = TimeSpan.Zero,
            CopyDrainTimeout = TimeSpan.FromMilliseconds(100),
            FlushDisposeTimeout = TimeSpan.FromMilliseconds(100)
        };
        using var api = HttpSmsApiClient.Create(options, handler);

        var stallingFirstStream = new StallingOutputStream();
        int opens = 0;
        var storage = new FakeRecordingStorage(_ =>
            Interlocked.Increment(ref opens) == 1 ? stallingFirstStream : new NonClosingMemoryStream());

        var processes = new List<FakeFFmpegProcess>();
        var runner = new FakeFFmpegRunner(_ =>
        {
            var p = new FakeFFmpegProcess();
            processes.Add(p);
            return p;
        });

        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        await using var recorder = new RecorderService(api, storage, runner, env, options);

        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.StateChanged += snap =>
        {
            if (snap.State == RecorderState.Recording && snap.TotalRestartCount == 1)
            {
                recovered.TrySetResult();
            }
        };

        await recorder.StartAsync();
        processes[0].EmitStdout([1, 2, 3]);
        await stallingFirstStream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // ffmpeg crashes while Session #1's copyTask is stalled -> CleanupLockedAsync cancels copyCts.
        // Session invalidation must prevent that cancellation from falsely aborting recovery into Error.
        processes[0].CompleteWithExit(1, "crash during slow write");

        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.Equal(1, recorder.RestartCount);
        Assert.Null(recorder.ErrorMessage);
    }

    [Fact]
    public async Task UnexpectedFFmpegCrash_ReportsStderrAndCleansUpStream()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = FakeRecordingStorage.InMemory(out NonClosingMemoryStream nonClosing);
        var fakeProcess = new FakeFFmpegProcess();
        var runner = new FakeFFmpegRunner(_ => fakeProcess);
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);
        var errorReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.StateChanged += snap =>
        {
            if (snap.State == RecorderState.Error)
            {
                errorReached.TrySetResult();
            }
        };

        await recorder.StartAsync();
        fakeProcess.CompleteWithExit(exitCode: 1, lastError: "Cannot open display :0.0");

        await errorReached.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(RecorderState.Error, recorder.State);
        Assert.Contains("Cannot open display :0.0", recorder.ErrorMessage, StringComparison.Ordinal);
        Assert.True(nonClosing.WasDisposed);
        Assert.True(fakeProcess.Disposed);
    }

    [Fact]
    public async Task StopAndDisposeDuringInFlightHttpRequest_CancelsCleanlyWithoutObjectDisposedException()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            requestStarted.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = FakeRecordingStorage.InMemory(out _);
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);

        Task startTask = recorder.StartAsync();
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        await recorder.DisposeAsync();
        await startTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(RecorderState.Stopped, recorder.State);
        Assert.Null(recorder.ErrorMessage);
        Assert.Equal(0, runner.StartCount);
        Assert.Empty(storage.OpenedPaths);
    }

    [Fact]
    public async Task HungFFmpegIgnoringQuit_IsForceKilledAfterGracefulTimeout()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = FakeRecordingStorage.InMemory(out _);
        var hungProcess = new FakeFFmpegProcess(ignoreQuit: true);
        var runner = new FakeFFmpegRunner(_ => hungProcess);
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);
        await recorder.StartAsync();

        await recorder.StopAsync();

        Assert.True(hungProcess.QuitSent);
        Assert.True(hungProcess.Killed);
        Assert.True(hungProcess.Disposed);
        Assert.Equal(RecorderState.Stopped, recorder.State);
    }

    [Fact]
    public async Task ThrowingStateChangedSubscriber_DoesNotBreakRecordingOrRecovery()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = FakeRecordingStorage.InMemory(out _);
        var fakeProcess = new FakeFFmpegProcess();
        var runner = new FakeFFmpegRunner(_ => fakeProcess);
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);
        var healthyReceived = new List<RecorderState>();
        recorder.StateChanged += _ => throw new InvalidOperationException("bad subscriber");
        recorder.StateChanged += snap => healthyReceived.Add(snap.State);

        await recorder.StartAsync();
        Assert.Equal(RecorderState.Recording, recorder.State);

        await recorder.StopAsync();
        Assert.Equal(RecorderState.Stopped, recorder.State);
        Assert.Contains(RecorderState.Initializing, healthyReceived);
        Assert.Contains(RecorderState.Recording, healthyReceived);
        Assert.Contains(RecorderState.Stopped, healthyReceived);
    }

    [Fact]
    public async Task AbruptFFmpegDeath_AutomaticallyRestartsIntoNewRecordingFileWithExponentialBackoff()
    {
        int apiCalls = 0;
        var handler = new FakeHttpMessageHandler((_, _) =>
        {
            int n = Interlocked.Increment(ref apiCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BuildSmsJson($"session-{n}.ts"), Encoding.UTF8, "application/json")
            });
        });

        var options = FastTestOptions with
        {
            MaxRestartAttempts = 3,
            RestartDelay = TimeSpan.FromSeconds(2),
            MaxRestartDelay = TimeSpan.FromSeconds(30)
        };
        using var api = HttpSmsApiClient.Create(options, handler);

        var streamsByPath = new ConcurrentDictionary<string, NonClosingMemoryStream>();
        var storage = new FakeRecordingStorage(path =>
        {
            var ms = new NonClosingMemoryStream();
            streamsByPath[path] = ms;
            return ms;
        });

        var processes = new List<FakeFFmpegProcess>();
        var runner = new FakeFFmpegRunner(_ =>
        {
            var proc = new FakeFFmpegProcess();
            processes.Add(proc);
            return proc;
        });

        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        var time = new ManualTimeProvider();
        await using var recorder = new RecorderService(api, storage, runner, env, options, time);

        var policy = new RestartPolicy(options);
        Assert.Equal(TimeSpan.FromSeconds(2), policy.GetBackoffDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(4), policy.GetBackoffDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(8), policy.GetBackoffDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(30), policy.GetBackoffDelay(6));

        var restarting1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recording1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.StateChanged += snap =>
        {
            if (snap.State == RecorderState.Restarting && snap.ConsecutiveRestartAttempt == 1) restarting1.TrySetResult();
            if (snap.State == RecorderState.Recording && snap.TotalRestartCount == 1) recording1.TrySetResult();
        };

        await recorder.StartAsync();
        processes[0].EmitStdout([1, 2, 3]);
        DateTimeOffset crashedAt = time.GetUtcNow();
        processes[0].CompleteWithExit(exitCode: 139, lastError: "Segmentation fault");

        await restarting1.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Other short timers (graceful quit, output drain) may be pending before the 2 s backoff timer exists,
        // so advance the manual clock in steps until recovery happens instead of firing one fixed jump.
        await time.AdvanceUntilAsync(recording1.Task, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5));
        Assert.True(time.GetUtcNow() - crashedAt >= TimeSpan.FromSeconds(2), "Backoff was skipped.");

        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.Equal(1, recorder.RestartCount);
        Assert.Equal(2, handler.CallCount);
        Assert.Equal(["/home2/samba/p3/session-1.ts", "/home2/samba/p3/session-2.ts"], storage.OpenedPaths);
        Assert.True(streamsByPath["/home2/samba/p3/session-1.ts"].WasDisposed);
        Assert.Equal([1, 2, 3], streamsByPath["/home2/samba/p3/session-1.ts"].ToArray());

        processes[1].EmitStdout([4, 5, 6]);
        await recorder.StopAsync();

        Assert.Equal(RecorderState.Stopped, recorder.State);
        Assert.Equal([4, 5, 6], streamsByPath["/home2/samba/p3/session-2.ts"].ToArray());
    }

    [Fact]
    public async Task AbruptFFmpegDeath_StabilityWindowResetsConsecutiveCounterAndEnforcesMaxTotalRestarts()
    {
        int apiCalls = 0;
        var handler = new FakeHttpMessageHandler((_, _) =>
        {
            int n = Interlocked.Increment(ref apiCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BuildSmsJson($"seg-{n}.ts"), Encoding.UTF8, "application/json")
            });
        });

        var options = FastTestOptions with
        {
            MaxRestartAttempts = 1,
            MaxTotalRestarts = 2,
            RestartDelay = TimeSpan.Zero,
            RestartStabilityWindow = TimeSpan.FromSeconds(60)
        };
        using var api = HttpSmsApiClient.Create(options, handler);
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());

        var processes = new List<FakeFFmpegProcess>();
        var runner = new FakeFFmpegRunner(_ =>
        {
            var proc = new FakeFFmpegProcess();
            processes.Add(proc);
            return proc;
        });

        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        var time = new ManualTimeProvider();
        await using var recorder = new RecorderService(api, storage, runner, env, options, time);

        var r1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r2Restarting = new TaskCompletionSource<RecorderStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var r2Recording = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exhausted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.StateChanged += snap =>
        {
            if (snap.State == RecorderState.Recording && snap.TotalRestartCount == 1) r1.TrySetResult();
            if (snap.State == RecorderState.Restarting && snap.TotalRestartCount == 2) r2Restarting.TrySetResult(snap);
            if (snap.State == RecorderState.Recording && snap.TotalRestartCount == 2) r2Recording.TrySetResult();
            if (snap.State == RecorderState.Error) exhausted.TrySetResult();
        };

        await recorder.StartAsync();
        processes[0].CompleteWithExit(1, "glitch 1");
        await r1.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Healthy past stability window -> consecutive counter resets to 0, so next restart is consecutive attempt 1 of 1!
        time.Advance(TimeSpan.FromSeconds(65));
        processes[1].CompleteWithExit(1, "glitch 2");

        RecorderStateSnapshot r2Snap = await r2Restarting.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, r2Snap.ConsecutiveRestartAttempt);
        Assert.Equal(2, r2Snap.TotalRestartCount);

        // Deterministically wait for session #3 to reach Recording before advancing clock and triggering glitch 3.
        await r2Recording.Task.WaitAsync(TimeSpan.FromSeconds(3));
        time.Advance(TimeSpan.FromSeconds(65));
        processes[2].CompleteWithExit(1, "glitch 3");

        await exhausted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RecorderState.Error, recorder.State);
        Assert.Equal(2, recorder.RestartCount);
    }

    [Fact]
    public async Task SimultaneousCopyErrorAndFFmpegExit_NeverTransitionsFromErrorBackToRecording()
    {
        var secondApiGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int apiCalls = 0;
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            int n = Interlocked.Increment(ref apiCalls);
            if (n == 2)
            {
                await secondApiGate.Task.WaitAsync(ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BuildSmsJson($"race-{n}.ts"), Encoding.UTF8, "application/json")
            };
        });

        // MaxRestartAttempts = 0 guarantees the first interruption transitions into terminal Error while the
        // competing interruption races against it.
        var options = FastTestOptions with { MaxRestartAttempts = 0, RestartDelay = TimeSpan.Zero };
        using var api = HttpSmsApiClient.Create(options, handler);

        int openCount = 0;
        var storage = new FakeRecordingStorage(_ =>
            Interlocked.Increment(ref openCount) == 1
                ? new FaultingOutputStream(0, new IOException("SMB dropped"))
                : new NonClosingMemoryStream());

        var processes = new List<FakeFFmpegProcess>();
        var runner = new FakeFFmpegRunner(_ =>
        {
            var p = new FakeFFmpegProcess();
            processes.Add(p);
            return p;
        });

        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        await using var recorder = new RecorderService(api, storage, runner, env, options);

        var history = new ConcurrentQueue<RecorderState>();
        var reachedError = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.StateChanged += snap =>
        {
            history.Enqueue(snap.State);
            if (snap.State == RecorderState.Error)
            {
                reachedError.TrySetResult();
            }
        };

        await recorder.StartAsync();

        // Trigger both write failure and process exit simultaneously, then release any pending API call.
        processes[0].EmitStdout([1, 2, 3]);
        processes[0].CompleteWithExit(1, "broken pipe");

        await reachedError.Task.WaitAsync(TimeSpan.FromSeconds(3));
        secondApiGate.TrySetResult();
        await recorder.StopAsync();

        // Invariant: RecorderState.Error MUST be reached, and Recording or Restarting MUST NEVER follow it.
        bool sawError = false;
        foreach (RecorderState state in history)
        {
            if (sawError)
            {
                Assert.NotEqual(RecorderState.Recording, state);
                Assert.NotEqual(RecorderState.Restarting, state);
            }

            if (state == RecorderState.Error)
            {
                sawError = true;
            }
        }

        Assert.True(sawError, "Expected RecorderState.Error to be entered so the post-error invariant is exercised.");
    }

    [Fact]
    public async Task StopAsyncDuringSlowOpenWrite_NeverSpawnsFFmpegAndEndsInStopped()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var openEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = new AsyncGatedStorage(openEntered, releaseOpen);
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);

        Task startTask = recorder.StartAsync();
        await openEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Task stopTask = recorder.StopAsync();
        releaseOpen.TrySetResult();

        await Task.WhenAll(startTask, stopTask).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(RecorderState.Stopped, recorder.State);
        Assert.Null(recorder.ErrorMessage);
        Assert.Equal(0, runner.StartCount);
    }

    [Fact]
    public async Task StartAsync_UnexpectedFFmpegRunnerException_ShowsSanitizedMessageWithoutRawInternals()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, ValidSmsJson);
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = FakeRecordingStorage.InMemory(out _);
        var runner = new FakeFFmpegRunner(_ => throw new UnauthorizedAccessException("Internal path /secret/details denied"));
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);
        await recorder.StartAsync();

        Assert.Equal(RecorderState.Error, recorder.State);
        Assert.NotNull(recorder.ErrorMessage);
        Assert.DoesNotContain("/secret/details", recorder.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("TA", recorder.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecordingSession_ConcurrentStopAsync_AwaitsSharedTeardown()
    {
        var stalling = new StallingOutputStream();
        var process = new FakeFFmpegProcess(ignoreQuit: true);
        var options = FastTestOptions with
        {
            GracefulStopTimeout = TimeSpan.FromMilliseconds(50),
            KillTimeout = TimeSpan.FromMilliseconds(50),
            CopyDrainTimeout = TimeSpan.FromMilliseconds(80),
            ExitDrainTimeout = TimeSpan.FromSeconds(10),
            FlushDisposeTimeout = TimeSpan.FromMilliseconds(80)
        };

        var session = new RecordingSession(
            id: 1,
            process,
            stalling,
            options,
            TimeProvider.System,
            NullRecorderDiagnostics.Instance,
            static (_, _, _) => { });
        Assert.True(session.TryBegin());
        process.EmitStdout([1, 2, 3]);
        await stalling.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Second StopAsync caller must await the same in-flight teardown (not return false early).
        // Also verifies that after KillTree fallback, CopyDrainTimeout (80ms) is used rather than ExitDrainTimeout (10s).
        Task<bool> first = session.StopAsync();
        Task<bool> second = session.StopAsync();

        bool[] results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal([true, true], results);
        Assert.True(process.Killed);
    }

    [Fact]
    public async Task RecordingSession_UnexpectedStdoutEofBeforeProcessExit_ReportsInterruption()
    {
        var output = new NonClosingMemoryStream();
        var process = new FakeFFmpegProcess(ignoreQuit: true);
        var interrupted = new TaskCompletionSource<SessionInterruption>(TaskCreationOptions.RunContinuationsAsynchronously);

        var session = new RecordingSession(
            id: 1,
            process,
            output,
            FastTestOptions,
            TimeProvider.System,
            NullRecorderDiagnostics.Instance,
            (_, kind, _) => interrupted.TrySetResult(kind));
        Assert.True(session.TryBegin());

        // Close stdout cleanly WITHOUT firing Process.Exited (simulates stdout closing before kernel exit or wedged process).
        process.CompleteStdoutWithoutExit();

        SessionInterruption kind = await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(SessionInterruption.Stalled, kind);

        await session.StopAsync(forceKill: true);
    }

    [Fact]
    public async Task RecorderService_StartsInReadyState_AndStopsCleanlyWithoutCallingApi()
    {
        var handler = SegmentHandler("never");
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = FakeRecordingStorage.InMemory(out _);
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);

        Assert.Equal(RecorderState.Ready, recorder.State);
        Assert.Equal(TimeSpan.Zero, recorder.Elapsed);
        Assert.Equal(0, handler.CallCount);
        Assert.Equal(0, runner.StartCount);

        await recorder.StopAsync();
        Assert.Equal(RecorderState.Stopped, recorder.State);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task PauseAndResume_StopsFFmpegFreezesElapsedAndRequestsNewSmsSegmentOnResume()
    {
        var handler = SegmentHandler("seg");
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var streams = new List<NonClosingMemoryStream>();
        var storage = new FakeRecordingStorage(_ =>
        {
            var ms = new NonClosingMemoryStream();
            streams.Add(ms);
            return ms;
        });
        var processes = new List<FakeFFmpegProcess>();
        var runner = new FakeFFmpegRunner(_ =>
        {
            var p = new FakeFFmpegProcess();
            processes.Add(p);
            return p;
        });
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };
        var time = new ManualTimeProvider();

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions, time);
        var states = new ConcurrentQueue<RecorderState>();
        recorder.StateChanged += snap => states.Enqueue(snap.State);

        Assert.Equal(RecorderState.Ready, recorder.State);
        await recorder.StartAsync();
        Assert.Equal(RecorderState.Recording, recorder.State);

        processes[0].EmitStdout([0x47, 0x01]);
        await streams[0].WaitForLengthAsync(2, TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30), recorder.Elapsed);

        // Pause: gracefully stops ffmpeg, closes segment 1, freezes Elapsed.
        await recorder.PauseAsync();
        Assert.Equal(RecorderState.Paused, recorder.State);
        Assert.True(processes[0].QuitSent);
        Assert.True(processes[0].Disposed);
        Assert.True(streams[0].WasDisposed);
        Assert.Equal(TimeSpan.FromSeconds(30), recorder.Elapsed);

        // Time passing while paused must NOT advance Elapsed.
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(TimeSpan.FromSeconds(30), recorder.Elapsed);

        // Resume: calls SMS API for a brand-new segment and continues cumulative Elapsed.
        await recorder.ResumeAsync();
        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.Equal(2, handler.CallCount);
        Assert.Equal(["/home2/samba/p3/seg-1.ts", "/home2/samba/p3/seg-2.ts"], storage.OpenedPaths);

        processes[1].EmitStdout([0x47, 0x02]);
        await streams[1].WaitForLengthAsync(2, TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(TimeSpan.FromSeconds(45), recorder.Elapsed);

        await recorder.StopAsync();
        Assert.Equal(RecorderState.Stopped, recorder.State);
        Assert.Equal(TimeSpan.FromSeconds(45), recorder.Elapsed);
        Assert.Equal(
            [
                RecorderState.Initializing,
                RecorderState.Recording,
                RecorderState.Pausing,
                RecorderState.Paused,
                RecorderState.Initializing,
                RecorderState.Recording,
                RecorderState.Stopping,
                RecorderState.Stopped
            ],
            states.ToArray());
    }

    [Fact]
    public async Task PauseDuringRestartBackoff_CancelsRecoveryAndTransitionsCleanlyToPaused()
    {
        var options = FastTestOptions with
        {
            MaxRestartAttempts = 3,
            RestartDelay = TimeSpan.FromSeconds(10),
            MaxRestartDelay = TimeSpan.FromSeconds(30)
        };
        using var api = HttpSmsApiClient.Create(options, SegmentHandler("pbr"));
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());
        var processes = new List<FakeFFmpegProcess>();
        var runner = new FakeFFmpegRunner(_ =>
        {
            var p = new FakeFFmpegProcess();
            processes.Add(p);
            return p;
        });
        var time = new ManualTimeProvider();
        await using var recorder = new RecorderService(
            api, storage, runner, new FakeHostEnvironment { Platform = OSPlatform.Linux }, options, time);

        var restarting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.StateChanged += snap =>
        {
            if (snap.State == RecorderState.Restarting)
            {
                restarting.TrySetResult();
            }
        };

        await recorder.StartAsync();
        processes[0].CompleteWithExit(1, "crash");
        await restarting.Task.WaitAsync(TimeSpan.FromSeconds(3));

        await recorder.PauseAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RecorderState.Paused, recorder.State);
        Assert.Null(recorder.ErrorMessage);

        await recorder.ResumeAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.Equal(2, storage.OpenedPaths.Count);
    }

    [Fact]
    public async Task ResumeAsync_SmsApiError_TransitionsToErrorAndPreservesFrozenElapsed()
    {
        int calls = 0;
        var handler = new FakeHttpMessageHandler((_, _) =>
        {
            int n = Interlocked.Increment(ref calls);
            return Task.FromResult(n == 1
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(BuildSmsJson("res-1.ts"), Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());
        var time = new ManualTimeProvider();

        await using var recorder = new RecorderService(
            api, storage, runner, new FakeHostEnvironment { Platform = OSPlatform.Linux }, FastTestOptions, time);

        await recorder.StartAsync();
        time.Advance(TimeSpan.FromSeconds(25));
        await recorder.PauseAsync();
        Assert.Equal(TimeSpan.FromSeconds(25), recorder.Elapsed);

        time.Advance(TimeSpan.FromMinutes(2));
        await recorder.ResumeAsync();

        Assert.Equal(RecorderState.Error, recorder.State);
        Assert.NotNull(recorder.ErrorMessage);
        Assert.Equal(TimeSpan.FromSeconds(25), recorder.Elapsed);

        time.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(TimeSpan.FromSeconds(25), recorder.Elapsed);
    }

    [Fact]
    public async Task PauseAsync_ResetsConsecutiveFailureBudget_AllowsSubsequentRecoveryAfterResume()
    {
        var options = FastTestOptions with
        {
            MaxRestartAttempts = 1,
            RestartStabilityWindow = TimeSpan.FromHours(1) // never auto-resets via uptime
        };
        using var api = HttpSmsApiClient.Create(options, SegmentHandler("reset"));
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());
        var processes = new List<FakeFFmpegProcess>();
        var runner = new FakeFFmpegRunner(_ =>
        {
            var p = new FakeFFmpegProcess();
            processes.Add(p);
            return p;
        });

        await using var recorder = new RecorderService(
            api, storage, runner, new FakeHostEnvironment { Platform = OSPlatform.Linux }, options);

        var firstRecovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRecovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.StateChanged += snap =>
        {
            if (snap.State == RecorderState.Recording && snap.TotalRestartCount == 1)
            {
                firstRecovery.TrySetResult();
            }

            if (snap.State == RecorderState.Recording && snap.TotalRestartCount == 2)
            {
                secondRecovery.TrySetResult();
            }
        };

        await recorder.StartAsync();
        processes[0].CompleteWithExit(1, "crash #1 uses sole attempt");
        await firstRecovery.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Clean pause resets consecutive failures while preserving TotalRestartCount.
        await recorder.PauseAsync();
        await recorder.ResumeAsync();
        Assert.Equal(RecorderState.Recording, recorder.State);

        // Crash #2 after resume must recover instead of exhausting immediately.
        processes[^1].CompleteWithExit(1, "crash #2 after pause/resume");
        await secondRecovery.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.Equal(2, recorder.RestartCount);
    }

    [Fact]
    public async Task PauseAndResume_InvalidStatesAndRapidChainingInsideStateChanged_WorkReliably()
    {
        using var api = HttpSmsApiClient.Create(FastTestOptions, SegmentHandler("chain"));
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());

        await using var recorder = new RecorderService(
            api, storage, runner, new FakeHostEnvironment { Platform = OSPlatform.Linux }, FastTestOptions);

        // Invalid states are safe no-ops.
        await recorder.PauseAsync();
        await recorder.ResumeAsync();
        Assert.Equal(RecorderState.Ready, recorder.State);

        await recorder.StartAsync();
        await recorder.ResumeAsync(); // already Recording -> no-op
        Assert.Equal(RecorderState.Recording, recorder.State);

        // Chain Resume immediately from StateChanged(Paused), then Pause from StateChanged(Recording).
        var secondPauseReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int pausedCount = 0;
        int resumed = 0;
        recorder.StateChanged += snap =>
        {
            if (snap.State == RecorderState.Paused)
            {
                if (Interlocked.Increment(ref pausedCount) == 1)
                {
                    _ = recorder.ResumeAsync();
                }
                else
                {
                    secondPauseReached.TrySetResult();
                }
            }
            else if (snap.State == RecorderState.Recording && Volatile.Read(ref pausedCount) == 1 &&
                     Interlocked.Exchange(ref resumed, 1) == 0)
            {
                _ = recorder.PauseAsync();
            }
        };

        await recorder.PauseAsync();
        await secondPauseReached.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RecorderState.Paused, recorder.State);
        Assert.Equal(2, storage.OpenedPaths.Count);
    }

    [Fact]
    public async Task StopAsync_RacingDuringPause_CompletesCleanlyInStopped()
    {
        using var api = HttpSmsApiClient.Create(FastTestOptions, SegmentHandler("race"));
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess(ignoreQuit: true));

        await using var recorder = new RecorderService(
            api, storage, runner, new FakeHostEnvironment { Platform = OSPlatform.Linux }, FastTestOptions);

        await recorder.StartAsync();
        Task pauseTask = recorder.PauseAsync();
        Task stopTask = recorder.StopAsync();

        await Task.WhenAll(pauseTask, stopTask).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RecorderState.Stopped, recorder.State);
    }

    [Fact]
    public async Task ResumeAsync_CallerCancelledMidApiCall_RollsBackToPausedAndRemainsResumable()
    {
        int calls = 0;
        var secondRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            int n = Interlocked.Increment(ref calls);
            if (n == 2)
            {
                secondRequestStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BuildSmsJson($"rb-{n}.ts"), Encoding.UTF8, "application/json")
            };
        });
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());

        await using var recorder = new RecorderService(
            api, storage, runner, new FakeHostEnvironment { Platform = OSPlatform.Linux }, FastTestOptions);

        await recorder.StartAsync();
        await recorder.PauseAsync();
        Assert.Equal(RecorderState.Paused, recorder.State);

        using var resumeCts = new CancellationTokenSource();
        Task canceledResume = recorder.ResumeAsync(resumeCts.Token);
        await secondRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        resumeCts.Cancel();
        await canceledResume.WaitAsync(TimeSpan.FromSeconds(3));

        // Rolled back cleanly to Paused instead of wedging in Initializing.
        Assert.Equal(RecorderState.Paused, recorder.State);

        await recorder.ResumeAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.Equal(2, storage.OpenedPaths.Count);
    }

    [Fact]
    public async Task StopAsync_RacingDuringResume_CompletesCleanlyInStopped()
    {
        int calls = 0;
        var resumeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            int n = Interlocked.Increment(ref calls);
            if (n == 2)
            {
                resumeStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BuildSmsJson($"sr-{n}.ts"), Encoding.UTF8, "application/json")
            };
        });
        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = new FakeRecordingStorage(_ => new NonClosingMemoryStream());
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());

        await using var recorder = new RecorderService(
            api, storage, runner, new FakeHostEnvironment { Platform = OSPlatform.Linux }, FastTestOptions);

        await recorder.StartAsync();
        await recorder.PauseAsync();

        Task resumeTask = recorder.ResumeAsync();
        await resumeStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Task stopTask = recorder.StopAsync();
        await Task.WhenAll(resumeTask, stopTask).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RecorderState.Stopped, recorder.State);
    }

    [Fact]
    public async Task StartAsync_CallerCancelledMidApiCall_RollsBackToReadyAndRemainsStartable()
    {
        var apiEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int apiCalls = 0;
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            int n = Interlocked.Increment(ref apiCalls);
            if (n == 1)
            {
                apiEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BuildSmsJson($"start-{n}.ts"), Encoding.UTF8, "application/json")
            };
        });

        using var api = HttpSmsApiClient.Create(FastTestOptions, handler);
        var storage = FakeRecordingStorage.InMemory(out _);
        var runner = new FakeFFmpegRunner(_ => new FakeFFmpegProcess());
        var env = new FakeHostEnvironment { Platform = OSPlatform.Linux };

        await using var recorder = new RecorderService(api, storage, runner, env, FastTestOptions);

        using var callerCts = new CancellationTokenSource();
        Task canceledStart = recorder.StartAsync(callerCts.Token);
        await apiEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        callerCts.Cancel();
        await canceledStart.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(RecorderState.Ready, recorder.State);
        Assert.Equal(0, runner.StartCount);

        // Subsequent StartAsync succeeds cleanly instead of throwing or staying stuck in Initializing.
        await recorder.StartAsync();
        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.Equal(1, runner.StartCount);

        await recorder.StopAsync();
        Assert.Equal(RecorderState.Stopped, recorder.State);
    }

    private sealed class AsyncGatedStorage(TaskCompletionSource entered, TaskCompletionSource release) : IRecordingStorage
    {
        public async Task<Stream> OpenWriteAsync(string path, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return new NonClosingMemoryStream();
        }
    }

#if DEBUG
    [Fact]
    public async Task MockRecorderFactory_WorksOnWaylandLinuxAndMacOsCompletelyOffline()
    {
        var waylandEnv = new FakeHostEnvironment { Platform = OSPlatform.Linux, Hostname = "wayland-dev" };
        waylandEnv.EnvironmentVariables["XDG_SESSION_TYPE"] = "wayland";
        waylandEnv.EnvironmentVariables["WAYLAND_DISPLAY"] = "wayland-0";

        var scenario = new MockScenarioOptions(TimeSpan.Zero, SimulateError: false, SimulateRestart: false);
        await using var recorder = MockRecorderFactory.Create(waylandEnv, scenario);

        await recorder.StartAsync();

        Assert.Equal(RecorderState.Recording, recorder.State);
        Assert.EndsWith("(mock)", recorder.Hostname, StringComparison.Ordinal);

        await recorder.StopAsync();
        Assert.Equal(RecorderState.Stopped, recorder.State);

        // macOS offline mock + simulated error scenario.
        var macEnv = new FakeHostEnvironment { Platform = OSPlatform.OSX, Hostname = "mac-dev" };
        await using var errorRecorder = MockRecorderFactory.Create(
            macEnv,
            new MockScenarioOptions(TimeSpan.Zero, SimulateError: true, SimulateRestart: false));
        await errorRecorder.StartAsync();
        Assert.Equal(RecorderState.Error, errorRecorder.State);

        // Simulated restart scenario recovers into Recording after a restart attempt.
        var restartObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveredAfterRestart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var restartRecorder = MockRecorderFactory.Create(
            macEnv,
            new MockScenarioOptions(TimeSpan.Zero, SimulateError: false, SimulateRestart: true));
        bool sawRestart = false;
        restartRecorder.StateChanged += snap =>
        {
            if (snap.State == RecorderState.Restarting)
            {
                sawRestart = true;
                restartObserved.TrySetResult();
            }
            else if (sawRestart && snap.State == RecorderState.Recording)
            {
                recoveredAfterRestart.TrySetResult();
            }
        };
        await restartRecorder.StartAsync();
        await restartObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await recoveredAfterRestart.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await restartRecorder.StopAsync();
        Assert.Equal(RecorderState.Stopped, restartRecorder.State);
    }
#endif
}
