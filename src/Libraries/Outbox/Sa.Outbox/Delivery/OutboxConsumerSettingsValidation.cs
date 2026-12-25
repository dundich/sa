namespace Sa.Outbox.Delivery;

/// <summary>
/// Single source of the per-field bounds. The builder fails fast with these messages, and
/// <see cref="OutboxConsumerSettings.Validate"/> collects the same text instead of duplicating the
/// rule — the two used to drift (for example <c>IdleMaxInterval</c> was only checked for positivity
/// by the builder but for <c>&gt;= Interval</c> by <see cref="OutboxConsumerSettings.Validate"/>).
/// </summary>
internal static class OutboxConsumerSettingsValidation
{
    // PeriodicTimer, Task.Delay and CancelAfter truncate to whole milliseconds.
    // uint.MaxValue is reserved for an infinite timeout.
    public static string? Timer(string name, TimeSpan value, bool allowZero = true)
    {
        if (allowZero && value == TimeSpan.Zero) return null;
        long milliseconds = value.Ticks / TimeSpan.TicksPerMillisecond;
        return milliseconds is >= 1 and < uint.MaxValue
            ? null
            : $"{name} must be {(allowZero ? "zero or " : "")}between 1 and {uint.MaxValue - 1} whole milliseconds, got {value}.";
    }

    public static string? NonNegative(string name, TimeSpan value)
        => value.Ticks < 0 ? $"{name} must be >= TimeSpan.Zero, got {value}." : null;

    public static string? Positive(string name, TimeSpan value)
        => value <= TimeSpan.Zero ? $"{name} must be > TimeSpan.Zero, got {value}." : null;

    public static string? NonNegative(string name, int value)
        => value < 0 ? $"{name} must be >= 0, got {value}." : null;

    public static string? Positive(string name, int value)
        => value <= 0 ? $"{name} must be > 0, got {value}." : null;

    public static string? AtLeastMinusOne(string name, int value)
        => value < -1 ? $"{name} must be >= -1, got {value}." : null;

    /// <summary>
    /// Valid values are -1 (all processors) or a positive degree; both 0 and values below -1 would
    /// throw from <c>ParallelOptions.MaxDegreeOfParallelism</c> during delivery.
    /// </summary>
    public static string? ParallelDegree(int value)
        => value == 0 || value < -1
            ? $"PerTenantMaxDegreeOfParallelism cannot be {value}. "
              + "Use -1 for all processors, 1 for sequential, or > 1 for parallel."
            : null;
}
