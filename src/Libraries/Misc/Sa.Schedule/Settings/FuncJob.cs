namespace Sa.Schedule.Settings;

internal sealed class FuncJob(Func<IJobContext, CancellationToken, Task> action) : IJob
{
    // Keep the historical Guid key for the default schedule.
    internal static object Key(string? schedule, Guid id) => schedule is null ? id : (schedule, id);

    public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
        => action(context, cancellationToken);
}
