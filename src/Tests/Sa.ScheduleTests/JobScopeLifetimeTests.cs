using Microsoft.Extensions.DependencyInjection;
using Sa.Schedule;

namespace Sa.ScheduleTests;

public sealed class JobScopeLifetimeTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed class Probe
    {
        public List<string> Events { get; } = [];
        public TaskCompletionSource Third { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Instances { get; set; }
    }

    private sealed class Resource(Probe probe) : IAsyncDisposable
    {
        public int Id { get; } = ++probe.Instances;

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            probe.Events.Add($"dispose{Id}");
        }
    }

    private sealed class ScopedInterceptor(Probe probe, Resource resource) : IJobInterceptor
    {
        public Task OnHandleAsync(IJobContext context, Func<Task> continuation, object? key, CancellationToken cancellationToken)
        {
            probe.Events.Add($"intercept{resource.Id}");
            return continuation();
        }
    }

    private sealed class ScopedJob(Probe probe, Resource resource) : IJob
    {
        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
        {
            probe.Events.Add($"run{resource.Id}");
            if (context.NumIterations == 1) throw new InvalidOperationException();
            if (context.NumIterations == 2) return Task.CompletedTask;
            probe.Third.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Lifetime_CoversFailureSuccessAndCancellation(bool perIteration, bool lambda)
    {
        var probe = new Probe();
        var services = new ServiceCollection();
        services.AddSingleton(probe).AddScoped<Resource>();
        services.AddSaSchedule(b =>
        {
            b.AddInterceptor<ScopedInterceptor>();
            var job = lambda
                ? b.AddJob().RunWithContext<Probe, Resource>(static (ctx, state, resource, ct) =>
                    new ScopedJob(state, resource).ExecuteAsync(ctx, ct))
                : b.AddJob<ScopedJob>();
            job.ConfigureErrorHandling(e => e.DoSuppressError(_ =>
            {
                probe.Events.Add("handled");
                return true;
            }));
            if (perIteration) job.WithScopeLifetime(JobScopeLifetime.PerIteration);
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var scheduler = provider.GetRequiredService<IScheduler>();
        await scheduler.StartAsync(TestToken);
        await probe.Third.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        await scheduler.StopAsync(TestToken);
        string[] expected = perIteration
            ? ["intercept1", "run1", "handled", "dispose1", "intercept2", "run2", "dispose2", "intercept3", "run3", "dispose3"]
            : ["intercept1", "run1", "handled", "intercept1", "run1", "intercept1", "run1", "dispose1"];
        Assert.Equal(expected, probe.Events);
    }

    [Fact]
    public async Task OnlyLifetimeCancellationStopsStartedJob()
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var services = new ServiceCollection();
        services.AddSaSchedule(b => b.AddJob((_, ct) => Task.Delay(Timeout.Infinite, ct)));
        await using var provider = services.BuildServiceProvider();
        var scheduler = provider.GetRequiredService<IScheduler>();
        var job = Assert.Single(scheduler.Jobs);
        await scheduler.StartAsync(startup.Token, lifetime.Token);
        var stopped = job.GetStoppedToken();
        await startup.CancelAsync();
        Assert.True(job.IsStarted);
        Assert.False(stopped.HasChanged);
        await lifetime.CancelAsync();
        Assert.True(stopped.HasChanged);
        Assert.False(job.IsStarted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledStopWaiter_DoesNotAbandonDrain(bool cancelLifetimeFirst)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddSaSchedule(b => b.AddJob((_, _) =>
        {
            entered.TrySetResult();
            return release.Task;
        }));
        await using var provider = services.BuildServiceProvider();
        var scheduler = provider.GetRequiredService<IScheduler>();
        await scheduler.StartAsync(TestToken, lifetime.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        try
        {
            if (cancelLifetimeFirst) await lifetime.CancelAsync();
            using var waiter = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
            await waiter.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scheduler.StopAsync(waiter.Token));
            Assert.Equal(waiter.Token, error.CancellationToken);
            var drain = scheduler.StopAsync(TestToken);
            Assert.False(drain.IsCompleted);
            release.TrySetResult();
            await drain.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        }
        finally
        {
            release.TrySetResult();
        }
    }
}
