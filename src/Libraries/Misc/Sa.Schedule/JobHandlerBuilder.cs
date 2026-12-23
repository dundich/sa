using Microsoft.Extensions.DependencyInjection;
using Sa.Schedule.Settings;

namespace Sa.Schedule;

/// <summary>Registers lambda jobs with dependencies from the current job scope.</summary>
public static class JobHandlerExtensions
{
    /// <summary>Start a lambda job. Call Run or RunWithContext once, then configure its schedule.</summary>
    public static JobHandlerBuilder AddJob(this IScheduleBuilder builder, Guid? jobId = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder is ScheduleBuilder schedule) schedule.PendingHandlers++;
        return new JobHandlerBuilder(builder, jobId);
    }
}

/// <summary>Registers a Task handler. Concurrent slots may execute the same delegate simultaneously.</summary>
public sealed class JobHandlerBuilder
{
    private readonly IScheduleBuilder _builder;
    private readonly Guid? _jobId;
    private bool _completed;

    internal JobHandlerBuilder(IScheduleBuilder builder, Guid? jobId)
    {
        _builder = builder;
        _jobId = jobId;
    }

    private IJobBuilder Complete(Func<IJobContext, CancellationToken, Task> action, params Type[] services)
    {
        if (_completed) throw new InvalidOperationException("This job already has a handler.");

        IJobBuilder job;
        if (_builder is ScheduleBuilder schedule)
        {
            job = schedule.AddHandler(action, _jobId, services);
            schedule.PendingHandlers--;
        }
        else
        {
            job = _builder.AddJob(action, _jobId);
        }

        _completed = true;
        return job;
    }

    /// <summary>Run with the cancellation token.</summary>
    public IJobBuilder Run(Func<CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete((_, ct) => handler(ct));
    }

    /// <summary>Run with services from the job scope and the cancellation token.</summary>
    public IJobBuilder Run<T1>(Func<T1, CancellationToken, Task> handler)
        where T1 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete((context, ct) => handler(
            context.ServiceProvider.GetRequiredService<T1>(),
            ct), typeof(T1));
    }

    /// <summary>Run with services from the job scope and the cancellation token.</summary>
    public IJobBuilder Run<T1, T2>(Func<T1, T2, CancellationToken, Task> handler)
        where T1 : notnull
        where T2 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete((context, ct) => handler(
            context.ServiceProvider.GetRequiredService<T1>(),
            context.ServiceProvider.GetRequiredService<T2>(),
            ct), typeof(T1), typeof(T2));
    }

    /// <summary>Run with services from the job scope and the cancellation token.</summary>
    public IJobBuilder Run<T1, T2, T3>(Func<T1, T2, T3, CancellationToken, Task> handler)
        where T1 : notnull
        where T2 : notnull
        where T3 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete((context, ct) => handler(
            context.ServiceProvider.GetRequiredService<T1>(),
            context.ServiceProvider.GetRequiredService<T2>(),
            context.ServiceProvider.GetRequiredService<T3>(),
            ct), typeof(T1), typeof(T2), typeof(T3));
    }

    /// <summary>Run with services from the job scope and the cancellation token.</summary>
    public IJobBuilder Run<T1, T2, T3, T4>(Func<T1, T2, T3, T4, CancellationToken, Task> handler)
        where T1 : notnull
        where T2 : notnull
        where T3 : notnull
        where T4 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete((context, ct) => handler(
            context.ServiceProvider.GetRequiredService<T1>(),
            context.ServiceProvider.GetRequiredService<T2>(),
            context.ServiceProvider.GetRequiredService<T3>(),
            context.ServiceProvider.GetRequiredService<T4>(),
            ct), typeof(T1), typeof(T2), typeof(T3), typeof(T4));
    }

    /// <summary>Run with the job context, the cancellation token.</summary>
    public IJobBuilder RunWithContext(Func<IJobContext, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete(handler);
    }

    /// <summary>Run with the job context, services from the job scope and the cancellation token.</summary>
    public IJobBuilder RunWithContext<T1>(Func<IJobContext, T1, CancellationToken, Task> handler)
        where T1 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete((context, ct) => handler(context,
            context.ServiceProvider.GetRequiredService<T1>(),
            ct), typeof(T1));
    }

    /// <summary>Run with the job context, services from the job scope and the cancellation token.</summary>
    public IJobBuilder RunWithContext<T1, T2>(Func<IJobContext, T1, T2, CancellationToken, Task> handler)
        where T1 : notnull
        where T2 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete((context, ct) => handler(context,
            context.ServiceProvider.GetRequiredService<T1>(),
            context.ServiceProvider.GetRequiredService<T2>(),
            ct), typeof(T1), typeof(T2));
    }

    /// <summary>Run with the job context, services from the job scope and the cancellation token.</summary>
    public IJobBuilder RunWithContext<T1, T2, T3>(Func<IJobContext, T1, T2, T3, CancellationToken, Task> handler)
        where T1 : notnull
        where T2 : notnull
        where T3 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete((context, ct) => handler(context,
            context.ServiceProvider.GetRequiredService<T1>(),
            context.ServiceProvider.GetRequiredService<T2>(),
            context.ServiceProvider.GetRequiredService<T3>(),
            ct), typeof(T1), typeof(T2), typeof(T3));
    }

    /// <summary>Run with the job context, services from the job scope and the cancellation token.</summary>
    public IJobBuilder RunWithContext<T1, T2, T3, T4>(Func<IJobContext, T1, T2, T3, T4, CancellationToken, Task> handler)
        where T1 : notnull
        where T2 : notnull
        where T3 : notnull
        where T4 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete((context, ct) => handler(context,
            context.ServiceProvider.GetRequiredService<T1>(),
            context.ServiceProvider.GetRequiredService<T2>(),
            context.ServiceProvider.GetRequiredService<T3>(),
            context.ServiceProvider.GetRequiredService<T4>(),
            ct), typeof(T1), typeof(T2), typeof(T3), typeof(T4));
    }
}
