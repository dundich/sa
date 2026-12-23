using Microsoft.Extensions.DependencyInjection;
using Sa.Schedule.Settings;

namespace Sa.Schedule.Engine;

internal sealed class JobExecutor : IJob, IDisposable, IAsyncDisposable
{
    #region proxy
    class JobProxy(IJob job, IJobInterceptor interceptor, object? key) : IJob
    {
        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
            => interceptor.OnHandleAsync(
                context
                , () => job.ExecuteAsync(context, cancellationToken)
                , key
                , cancellationToken);
    }
    #endregion

    private readonly IServiceScope _scope;
    private readonly IJob _job;

    private JobExecutor(IServiceScope scope, IJob job)
    {
        _scope = scope;
        _job = job;
    }

    internal static async ValueTask<JobExecutor> CreateAsync(
        IJobSettings settings, IInterceptorSettings interceptors, IServiceScopeFactory factory)
    {
        var scope = factory.CreateScope();
        try
        {
            return new JobExecutor(scope, Resolve(settings, interceptors, scope));
        }
        catch
        {
            await new AsyncServiceScope(scope).DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static IJob Resolve(IJobSettings settings, IInterceptorSettings interceptorSettings, IServiceScope scope)
    {
        object key = settings.JobType == typeof(FuncJob)
            ? FuncJob.Key((settings as JobSettings)?.ScheduleKey, settings.JobId)
            : settings.JobId;
        IJob originalJob = (IJob)scope.ServiceProvider.GetRequiredKeyedService(settings.JobType, key);

        return interceptorSettings.Interceptors.Count > 0
            ? interceptorSettings
                .Interceptors
                .Reverse()
                .Aggregate(originalJob, (job, s)
                    => new JobProxy(
                        job,
                        (IJobInterceptor)scope.ServiceProvider.GetRequiredKeyedService(s.HandlerType, s.Key),
                        s.Key))
            : originalJob;
    }

    public IServiceProvider ServiceProvider => _scope.ServiceProvider;

    public void Dispose() => _scope.Dispose();

    public ValueTask DisposeAsync() => new AsyncServiceScope(_scope).DisposeAsync();

    public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
        => _job.ExecuteAsync(context, cancellationToken);
}
