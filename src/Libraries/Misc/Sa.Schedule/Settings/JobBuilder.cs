namespace Sa.Schedule.Settings;

internal sealed class JobBuilder(JobSettings settings) : IJobBuilder
{
    public IJobBuilder ConfigureErrorHandling(Action<IJobErrorHandlingBuilder> configure)
    {
        configure.Invoke(settings.ErrorHandling);
        return this;
    }

    public IJobBuilder EveryTime(TimeSpan timeSpan, string? name = null)
    {
        settings.Properties.EveryTime(timeSpan, name);
        return this;
    }

    public IJobBuilder Merge(IJobProperties props)
    {
        settings.Properties.Merge(props);
        return this;
    }

    public IJobBuilder RunOnce()
    {
        settings.Properties.RunOnce();
        return this;
    }

    public IJobBuilder StartImmediate()
    {
        settings.Properties.StartImmediate();
        return this;
    }

    public IJobBuilder WithInitialDelay(TimeSpan delay)
    {
        settings.Properties.WithInitialDelay(delay);
        return this;
    }

    public IJobBuilder WithName(string name)
    {
        settings.Properties.WithName(name);
        return this;
    }

    public IJobBuilder WithTag(object tag)
    {
        settings.Properties.WithTag(tag);
        return this;
    }

    public IJobBuilder WithTiming(IJobTiming timing)
    {
        settings.Properties.WithTiming(timing);
        return this;
    }

    public IJobBuilder WithScopeLifetime(JobScopeLifetime lifetime)
    {
        settings.Properties.WithScopeLifetime(lifetime);
        return this;
    }

    public IJobBuilder WithHistoryCapacity(int size)
    {
        settings.Properties.WithHistoryCapacity(size);
        return this;
    }

    public IJobBuilder WithConcurrencyLimit(int limit)
    {
        settings.Properties.WithConcurrencyLimit(limit);
        return this;
    }

    public IJobBuilder WithMaxConcurrency(int limit)
    {
        settings.Properties.WithMaxConcurrency(limit);
        return this;
    }

    public IJobBuilder WithShutdownTimeout(TimeSpan timeout)
    {
        settings.Properties.WithShutdownTimeout(timeout);
        return this;
    }

    public IJobBuilder Disable()
    {
        settings.Properties.Disable();
        return this;
    }

    public IJobBuilder WithCron(string cronExpression, string? name = null)
    {
        settings.Properties.WithTiming(new CronTimingAdapter(new Cron.CronTiming(cronExpression, name)));
        return this;
    }

    public IJobBuilder WithTimeZone(TimeZoneInfo timeZone)
    {
        settings.Properties.WithTimeZone(timeZone);
        return this;
    }
}
