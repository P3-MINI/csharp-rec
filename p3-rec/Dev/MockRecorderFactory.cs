#if DEBUG
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace p3_rec;

internal sealed record MockScenarioOptions(
    TimeSpan InitialDelay,
    bool SimulateError,
    bool SimulateRestart);

/// <summary>
/// DEBUG-only offline mocked <see cref="RecorderService"/> for local UI/dev testing
/// via <c>--mock</c> without sending any network requests or launching ffmpeg.
/// Works on Wayland Linux and macOS as well. Excluded completely from Release builds.
/// </summary>
internal static class MockRecorderFactory
{
    public static RecorderService Create(
        IHostEnvironment? environment = null,
        MockScenarioOptions? scenario = null,
        IRecorderDiagnostics? diagnostics = null)
    {
        IHostEnvironment rawEnv = environment ?? new SystemHostEnvironment();
        IHostEnvironment env = new MockHostEnvironment(rawEnv);
        scenario ??= new MockScenarioOptions(TimeSpan.FromMilliseconds(400), SimulateError: false, SimulateRestart: false);

        var options = RecorderOptions.Default with
        {
            AllowedLinuxPrefix = "/mock/samba/",
            AllowedWindowsPrefix = @"\\mock\teachers\",
            AdditionalAllowedWindowsPrefix = null,
            RestartDelay = TimeSpan.FromSeconds(1)
        };

        var mockHandler = new LocalMockSmsHttpHandler(env.Hostname, scenario);
        var apiClient = HttpSmsApiClient.Create(options, mockHandler, disposeHandler: true);
        var storage = new InMemoryRecordingStorage();
        var ffmpegRunner = new SimulatedFFmpegRunner(scenario);

        return new RecorderService(
            apiClient,
            storage,
            ffmpegRunner,
            env,
            options,
            TimeProvider.System,
            diagnostics ?? NullRecorderDiagnostics.Instance,
            ownsApiClient: true);
    }

    private sealed class MockHostEnvironment(IHostEnvironment inner) : IHostEnvironment
    {
        public string Username => inner.Username;
        public string Hostname => inner.Hostname;
        public OSPlatform Platform => inner.Platform == OSPlatform.Windows ? OSPlatform.Windows : OSPlatform.Linux;

        public string? GetEnvironmentVariable(string name)
        {
            // Strip Wayland variables so --mock runs smoothly on modern Wayland Linux desktops.
            if (string.Equals(name, "XDG_SESSION_TYPE", StringComparison.OrdinalIgnoreCase))
            {
                return "x11";
            }

            if (string.Equals(name, "WAYLAND_DISPLAY", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return inner.GetEnvironmentVariable(name);
        }
    }

    private sealed class LocalMockSmsHttpHandler(string hostname, MockScenarioOptions scenario) : HttpMessageHandler
    {
        private int _calls;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            int n = Interlocked.Increment(ref _calls);
            if (n == 1 && scenario.InitialDelay > TimeSpan.Zero)
            {
                await Task.Delay(scenario.InitialDelay, cancellationToken).ConfigureAwait(false);
            }

            if (scenario.SimulateError)
            {
                var errPayload = new SmsCreateRecordingResponse(
                    Ip: "127.0.0.1",
                    Hostname: null,
                    Filename: null,
                    Path: null,
                    Error: "Simulated server error (--mock-error).");
                string errJson = JsonSerializer.Serialize(errPayload, RecordingJsonContext.Default.SmsCreateRecordingResponse);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent(errJson, Encoding.UTF8, "application/json")
                };
            }

            string safeHost = string.IsNullOrWhiteSpace(hostname) ? "mock-host" : hostname;
            string filename = $"mock-session-{n}.ts";
            var payload = new SmsCreateRecordingResponse(
                Ip: "127.0.0.1",
                Hostname: $"{safeHost} (mock)",
                Filename: filename,
                Path: new SmsRecordingPaths(
                    Windows: $@"\\mock\teachers\{filename}",
                    Linux: $"/mock/samba/{filename}"),
                Error: null);

            string json = JsonSerializer.Serialize(payload, RecordingJsonContext.Default.SmsCreateRecordingResponse);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class InMemoryRecordingStorage : IRecordingStorage
    {
        public Task<Stream> OpenWriteAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult(Stream.Null);
    }

    private sealed class SimulatedFFmpegRunner(MockScenarioOptions scenario) : IFFmpegRunner
    {
        private int _starts;

        public IFFmpegProcess Start(IHostEnvironment environment)
        {
            int n = Interlocked.Increment(ref _starts);
            bool crashAfter3s = scenario.SimulateRestart && n == 1;
            return new SimulatedFFmpegProcess(crashAfter3s);
        }
    }

    private sealed class SimulatedFFmpegProcess : IFFmpegProcess
    {
        private readonly Channel<byte[]> _channel = Channel.CreateBounded<byte[]>(8);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _writerTask;
        private readonly TaskCompletionSource _exitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _crashAfter3s;
        private volatile bool _hasExited;
        private volatile int _exitCode;
        private int _disposed;

        public SimulatedFFmpegProcess(bool crashAfter3s)
        {
            _crashAfter3s = crashAfter3s;
            StandardOutput = new ChannelReadStream(_channel.Reader);
            _writerTask = WriteFakeFramesAsync();
        }

        public Stream StandardOutput { get; }
        public bool HasExited => _hasExited;
        public int ExitCode => _exitCode;

        public event EventHandler? Exited;

        public void SendQuit() => CancelSafely();

        public async Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            try
            {
                await _exitedTcs.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return _hasExited;
            }
        }

        public void KillTree() => CancelSafely();

        public Task<string?> GetLastErrorAsync(TimeSpan waitTimeout, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(_exitCode != 0 ? "Simulated ffmpeg crash (--mock-restart)" : null);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            CancelSafely();
            try
            {
                await _writerTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancellation.
            }

            await StandardOutput.DisposeAsync().ConfigureAwait(false);
            _cts.Dispose();
        }

        private void CancelSafely()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if already disposed.
            }
        }

        private async Task WriteFakeFramesAsync()
        {
            byte[] fakePacket = new byte[188];
            fakePacket[0] = 0x47; // MPEG-TS sync byte
            int ticks = 0;

            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    await _channel.Writer.WriteAsync(fakePacket, _cts.Token).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromSeconds(1), _cts.Token).ConfigureAwait(false);
                    ticks++;

                    if (_crashAfter3s && ticks >= 3)
                    {
                        _exitCode = 1;
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal stop.
            }
            finally
            {
                _channel.Writer.TryComplete();
                _hasExited = true;
                _exitedTcs.TrySetResult();
                Exited?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private sealed class ChannelReadStream(ChannelReader<byte[]> reader) : Stream
    {
        private ReadOnlyMemory<byte> _current;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_current.IsEmpty)
            {
                while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (reader.TryRead(out byte[]? next) && next.Length > 0)
                    {
                        _current = next;
                        break;
                    }
                }

                if (_current.IsEmpty)
                {
                    return 0;
                }
            }

            int count = Math.Min(buffer.Length, _current.Length);
            _current[..count].CopyTo(buffer);
            _current = _current[count..];
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
#endif
