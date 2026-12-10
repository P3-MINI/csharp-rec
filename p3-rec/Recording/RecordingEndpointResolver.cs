namespace p3_rec;

internal sealed record EndpointResolutionResult(string? Path, string? Hostname, string? Error, bool Canceled);

/// <summary>
/// Acquires and validates recording file paths from the SMS API, translating API and validation
/// failures into sanitized user-facing messages that never expose secret filenames.
/// </summary>
internal sealed class RecordingEndpointResolver
{
    private readonly ISmsApiClient _apiClient;
    private readonly IHostEnvironment _environment;
    private readonly RecorderOptions _options;
    private readonly IRecorderDiagnostics _diagnostics;

    public RecordingEndpointResolver(
        ISmsApiClient apiClient,
        IHostEnvironment environment,
        RecorderOptions options,
        IRecorderDiagnostics diagnostics)
    {
        _apiClient = apiClient;
        _environment = environment;
        _options = options;
        _diagnostics = diagnostics;
    }

    public async Task<EndpointResolutionResult> ResolveAsync(
        string username,
        bool isRestart,
        Func<bool> isStopRequested,
        CancellationToken cancellationToken)
    {
        SmsCreateRecordingResponse recording;
        try
        {
            _diagnostics.Info(isRestart ? "Requesting new recording segment from SMS API." : "Initializing recording via SMS API.");
            recording = await _apiClient
                .CreateRecordingAsync(username, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || isStopRequested())
        {
            return new(null, null, null, Canceled: true);
        }
        catch (SmsApiException ex) when (ex.Kind == SmsApiFailureKind.Timeout)
        {
            _diagnostics.Warn($"SMS API request timed out ({(isRestart ? "restart" : "init")}).");
            string prefix = isRestart ? "Failed to reconnect to recording server" : "Failed to connect to recording server";
            return new(null, null, $"{prefix}: {ex.Message}", Canceled: false);
        }
        catch (SmsApiException ex) when (ex.Kind == SmsApiFailureKind.Network)
        {
            _diagnostics.Error("SMS API network failure.", ex);
            string prefix = isRestart ? "Failed to reconnect to recording server" : "Failed to connect to recording server";
            return new(null, null, $"{prefix}. Check network connection ({ex.Message}).", Canceled: false);
        }
        catch (SmsApiException ex)
        {
            _diagnostics.Error($"SMS API call failed ({ex.Kind}).", ex);
            string prefix = isRestart ? "Failed to re-initialize recording" : "Failed to initialize recording";
            return new(null, null, $"{prefix}: {ex.Message}", Canceled: false);
        }
        catch (Exception ex)
        {
            // Unknown failures may carry internal details (paths, parameter names); never show their text.
            _diagnostics.Error("SMS API call failed unexpectedly.", ex);
            string prefix = isRestart ? "Failed to re-initialize recording" : "Failed to initialize recording";
            return new(null, null, $"{prefix}. Please tell your TA (details are in the log).", Canceled: false);
        }

        string? hostname = string.IsNullOrWhiteSpace(recording.Hostname) ? null : recording.Hostname;

        try
        {
            string validatedPath = RecorderPathValidator.Validate(
                recording.Path,
                _environment.Platform,
                _options,
                recording.Filename);
            return new(validatedPath, hostname, null, Canceled: false);
        }
        catch (RecordingPathRejectedException ex)
        {
            _diagnostics.Warn("Recording path validation rejected server response.");
            return new(null, hostname, ex.Message, Canceled: false);
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Recording path validation failed unexpectedly.", ex);
            return new(null, hostname, "The recording server returned an unusable recording location. Please tell your TA.", Canceled: false);
        }
    }
}
