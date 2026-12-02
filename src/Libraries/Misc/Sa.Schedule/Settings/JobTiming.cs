namespace Sa.Schedule.Settings;

internal sealed class JobTiming(
    Func<DateTimeOffset, DateTimeOffset?> nextTime, string name) : IJobTiming
{
    public string TimingName => name;
    public DateTimeOffset? GetNextOccurrence(DateTimeOffset dateTime) => nextTime(dateTime);

    public static IJobTiming EveryTime(TimeSpan timeSpan, string? name = null)
    {
        // A zero or negative interval makes GetNextOccurrence return "now" (or the past), so the
        // controller would run the job back-to-back and burn CPU. The configuration path already
        // rejects it (ScheduleOptionsValidator); the code path must enforce the same rule.
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeSpan, TimeSpan.Zero);

        return new JobTiming(dateTime => dateTime.Add(timeSpan), name ?? $"every {timeSpan}");
    }
}
