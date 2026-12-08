namespace p3_rec;

/// <summary>Why an <see cref="ISmsApiClient"/> call failed, independent of the transport used.</summary>
public enum SmsApiFailureKind
{
    /// <summary>The server did not answer in time.</summary>
    Timeout,

    /// <summary>The server could not be reached (DNS, TLS, connection reset, ...).</summary>
    Network,

    /// <summary>The server answered with an error (error field or non-success status).</summary>
    ServerError,

    /// <summary>The server answered with a malformed, oversized or incomplete payload.</summary>
    InvalidResponse
}

/// <summary>
/// Transport-neutral failure of the SMS recording API. <see cref="Exception.Message"/> is safe to show to students.
/// </summary>
public sealed class SmsApiException : Exception
{
    public SmsApiException(SmsApiFailureKind kind, string userMessage, Exception? innerException = null)
        : base(userMessage, innerException)
    {
        Kind = kind;
    }

    public SmsApiFailureKind Kind { get; }
}

/// <summary>
/// ffmpeg could not be launched. <see cref="Exception.Message"/> is a complete, user-facing sentence.
/// </summary>
public sealed class FFmpegStartException : Exception
{
    public FFmpegStartException(string userMessage, Exception? innerException = null)
        : base(userMessage, innerException)
    {
    }
}

/// <summary>
/// Recording storage could not be opened. <see cref="Exception.Message"/> never contains the secret recording path.
/// </summary>
public sealed class RecordingStorageException : Exception
{
    public RecordingStorageException(string userMessage, Exception? innerException = null)
        : base(userMessage, innerException)
    {
    }
}

/// <summary>The SMS server returned a recording path/filename that failed validation. Message is safe to show.</summary>
public sealed class RecordingPathRejectedException(string userMessage) : Exception(userMessage);
