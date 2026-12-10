namespace p3_rec;

/// <summary>
/// Decides whether and when a failed recording session may be restarted:
/// consecutive/total attempt limits, the stability window that forgives old failures,
/// and capped exponential backoff. Pure logic with no I/O; not thread-safe (the caller serializes access).
/// </summary>
internal sealed class RestartPolicy
{
    private readonly RecorderOptions _options;

    public RestartPolicy(RecorderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public int ConsecutiveFailures { get; private set; }

    public int TotalRestarts { get; private set; }

    public int MaxConsecutiveAttempts => _options.MaxRestartAttempts;

    public bool IsExhausted =>
        ConsecutiveFailures >= _options.MaxRestartAttempts ||
        (_options.MaxTotalRestarts is int maxTotal && TotalRestarts >= maxTotal);

    /// <summary>
    /// Call whenever a session ends for any reason (failure or planned restart): a session that ran for at least
    /// the stability window proves recovery worked and resets the consecutive-failure count.
    /// </summary>
    public void OnSessionEnded(TimeSpan sessionUptime)
    {
        if (_options.RestartStabilityWindow > TimeSpan.Zero && sessionUptime >= _options.RestartStabilityWindow)
        {
            ConsecutiveFailures = 0;
        }
    }

    /// <summary>Resets consecutive failure count after a clean user-initiated pause while keeping total count.</summary>
    public void ResetConsecutiveFailures() => ConsecutiveFailures = 0;

    /// <summary>Consumes one restart attempt, or returns false when the limits are reached.</summary>
    public bool TryBeginAttempt(out int consecutiveAttempt)
    {
        if (IsExhausted)
        {
            consecutiveAttempt = 0;
            return false;
        }

        ConsecutiveFailures++;
        TotalRestarts++;
        consecutiveAttempt = ConsecutiveFailures;
        return true;
    }

    public TimeSpan GetBackoffDelay(int consecutiveAttempt)
    {
        if (_options.RestartDelay <= TimeSpan.Zero || consecutiveAttempt <= 0)
        {
            return TimeSpan.Zero;
        }

        int exponent = Math.Clamp(consecutiveAttempt - 1, 0, 10);
        double scaledMs = _options.RestartDelay.TotalMilliseconds * Math.Pow(2, exponent);
        double cappedMs = Math.Min(scaledMs, _options.MaxRestartDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(cappedMs);
    }
}
