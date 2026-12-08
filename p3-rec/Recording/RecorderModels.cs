using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace p3_rec;

public sealed record RecorderOptions
{
    public Uri ApiBaseUrl { get; init; } = new("https://sms.mini.pw.edu.pl/");
    public string AllowedLinuxPrefix { get; init; } = "/home2/samba/";
    public string AllowedWindowsPrefix { get; init; } = @"\\nonus\teachers\";
    public string? AdditionalAllowedWindowsPrefix { get; init; } = @"\\nonus.mini.pw.edu.pl\teachers\";
    public string? FFmpegExecutablePath { get; init; }
    public bool UseSystemProxy { get; init; }
    public TimeSpan HttpTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan GracefulStopTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan KillTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan CopyDrainTimeout { get; init; } = TimeSpan.FromSeconds(2);
    // When ffmpeg ends normally (graceful 'q' or its own exit) its pipe still holds the segment's last seconds;
    // allow longer than the kill-path drain to land them on a slow share. Must fit the 10 s app-exit budget.
    public TimeSpan ExitDrainTimeout { get; init; } = TimeSpan.FromSeconds(5);
    // Open the share file write-through so "written" means "reached the server", not "sat in the local SMB cache".
    // Without it a dead server can keep accepting writes into memory while the UI shows Recording.
    public bool WriteThrough { get; init; } = true;
    public TimeSpan FlushDisposeTimeout { get; init; } = TimeSpan.FromSeconds(1.5);
    public TimeSpan StderrDrainTimeout { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromSeconds(1);
    public int MaxResponseBodyBytes { get; init; } = 64 * 1024;
    public int CopyBufferSize { get; init; } = 16 * 1024;
    public int MaxBufferedErrorLines { get; init; } = 20;
    // 8 consecutive attempts with 2-4-8-16-30-30-30-30 s backoff tolerate a ~2.5 min outage before Error.
    public int MaxRestartAttempts { get; init; } = 8;
    // Optional lifetime cap across the whole session; null = unlimited (stability window resets the consecutive count).
    public int? MaxTotalRestarts { get; init; }
    public TimeSpan RestartDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan MaxRestartDelay { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan RestartStabilityWindow { get; init; } = TimeSpan.FromSeconds(60);
    // Restart the session when no bytes reached storage for this long while Recording; Zero disables the watchdog.
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(20);
    // Upper bound for opening the recording file on the network share (hung SMB/NFS opens block a thread).
    public TimeSpan StorageOpenTimeout { get; init; } = TimeSpan.FromSeconds(20);
    // Restart capture into a new segment when the monitor layout changes, so the grabber picks up the new geometry.
    public bool RestartOnDisplayChange { get; init; } = true;
    public TimeSpan DisplayChangeDebounce { get; init; } = TimeSpan.FromSeconds(2);

    public static RecorderOptions Default { get; } = new();

    /// <summary>The share prefixes a recording path may live under on <paramref name="platform"/> (single source of truth).</summary>
    public IReadOnlyList<string> GetAllowedPrefixes(OSPlatform platform)
    {
        if (platform == OSPlatform.Windows)
        {
            return string.IsNullOrWhiteSpace(AdditionalAllowedWindowsPrefix)
                ? [AllowedWindowsPrefix]
                : [AllowedWindowsPrefix, AdditionalAllowedWindowsPrefix];
        }

        if (platform == OSPlatform.Linux)
        {
            return [AllowedLinuxPrefix];
        }

        return [];
    }

    /// <summary>The SMS API must be reached over HTTPS, with no query or fragment to append to.</summary>
    public static bool IsValidApiBaseUrl(Uri? url) =>
        url is not null &&
        url.IsAbsoluteUri &&
        string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(url.Query) &&
        string.IsNullOrEmpty(url.Fragment);

    public void Validate()
    {
        if (!IsValidApiBaseUrl(ApiBaseUrl))
        {
            throw new ArgumentException("ApiBaseUrl must be an absolute HTTPS URI without query or fragment.", nameof(ApiBaseUrl));
        }

        if (string.IsNullOrWhiteSpace(AllowedLinuxPrefix) ||
            !AllowedLinuxPrefix.StartsWith('/') ||
            !AllowedLinuxPrefix.EndsWith('/'))
        {
            throw new ArgumentException("AllowedLinuxPrefix must start and end with '/'.", nameof(AllowedLinuxPrefix));
        }

        if (string.IsNullOrWhiteSpace(AllowedWindowsPrefix) ||
            !AllowedWindowsPrefix.StartsWith(@"\\", StringComparison.Ordinal) ||
            !AllowedWindowsPrefix.EndsWith('\\'))
        {
            throw new ArgumentException(@"AllowedWindowsPrefix must be a UNC path ending with '\'.", nameof(AllowedWindowsPrefix));
        }

        if (AdditionalAllowedWindowsPrefix is not null &&
            (!AdditionalAllowedWindowsPrefix.StartsWith(@"\\", StringComparison.Ordinal) ||
             !AdditionalAllowedWindowsPrefix.EndsWith('\\')))
        {
            throw new ArgumentException(@"AdditionalAllowedWindowsPrefix must be a UNC path ending with '\'.", nameof(AdditionalAllowedWindowsPrefix));
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(HttpTimeout, TimeSpan.Zero, nameof(HttpTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(GracefulStopTimeout, TimeSpan.Zero, nameof(GracefulStopTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(KillTimeout, TimeSpan.Zero, nameof(KillTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(CopyDrainTimeout, TimeSpan.Zero, nameof(CopyDrainTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThan(ExitDrainTimeout, CopyDrainTimeout, nameof(ExitDrainTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(FlushDisposeTimeout, TimeSpan.Zero, nameof(FlushDisposeTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThan(StderrDrainTimeout, TimeSpan.Zero, nameof(StderrDrainTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThan(FlushInterval, TimeSpan.Zero, nameof(FlushInterval));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxResponseBodyBytes, nameof(MaxResponseBodyBytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(CopyBufferSize, nameof(CopyBufferSize));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxBufferedErrorLines, nameof(MaxBufferedErrorLines));
        ArgumentOutOfRangeException.ThrowIfNegative(MaxRestartAttempts, nameof(MaxRestartAttempts));
        ArgumentOutOfRangeException.ThrowIfLessThan(RestartDelay, TimeSpan.Zero, nameof(RestartDelay));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRestartDelay, TimeSpan.Zero, nameof(MaxRestartDelay));
        ArgumentOutOfRangeException.ThrowIfLessThan(RestartStabilityWindow, TimeSpan.Zero, nameof(RestartStabilityWindow));
        ArgumentOutOfRangeException.ThrowIfLessThan(StallTimeout, TimeSpan.Zero, nameof(StallTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(StorageOpenTimeout, TimeSpan.Zero, nameof(StorageOpenTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThan(DisplayChangeDebounce, TimeSpan.Zero, nameof(DisplayChangeDebounce));

        if (MaxRestartDelay < RestartDelay)
        {
            throw new ArgumentException("MaxRestartDelay cannot be less than RestartDelay.", nameof(MaxRestartDelay));
        }

        if (MaxTotalRestarts is int maxTotal)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maxTotal, nameof(MaxTotalRestarts));
            if (MaxRestartAttempts > maxTotal)
            {
                throw new ArgumentException("MaxRestartAttempts cannot exceed MaxTotalRestarts.", nameof(MaxRestartAttempts));
            }
        }
    }
}

public sealed record SmsRecordingPaths(
    [property: JsonPropertyName("windows")] string? Windows,
    [property: JsonPropertyName("linux")] string? Linux);

public sealed record SmsCreateRecordingResponse(
    [property: JsonPropertyName("ip")] string? Ip,
    [property: JsonPropertyName("hostname")] string? Hostname,
    [property: JsonPropertyName("filename")] string? Filename,
    [property: JsonPropertyName("path")] SmsRecordingPaths? Path,
    [property: JsonPropertyName("error")] string? Error);

[JsonSerializable(typeof(SmsCreateRecordingResponse))]
internal sealed partial class RecordingJsonContext : JsonSerializerContext;
