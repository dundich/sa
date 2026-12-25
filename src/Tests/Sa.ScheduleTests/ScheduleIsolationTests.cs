using Microsoft.Extensions.DependencyInjection;
using Sa.Schedule;

namespace Sa.ScheduleTests;

public sealed class ScheduleIsolationTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public void NamedOptionsDoNotBlockDefaultOptions()
    {
        var services = new ServiceCollection();
        services.AddSaSchedule("first", b => b.Options(_ => { }));
        services.AddSaSchedule(b => b.Options(_ => { }));
        Assert.Throws<InvalidOperationException>(() => services.AddSaSchedule(b => b.Options(_ => { })));
    }

    [Fact]
    public async Task DelegateIdIsLocalToSchedule()
    {
        var services = new ServiceCollection();
        var id = Guid.NewGuid();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.AddSaSchedule(b => b.AddJob((_, _) =>
        {
            first.TrySetResult();
            return Task.CompletedTask;
        }, id).RunOnce().StartImmediate());
        services.AddSaSchedule("other", b => b.AddJob((_, _) =>
        {
            second.TrySetResult();
            return Task.CompletedTask;
        }, id).RunOnce().StartImmediate());

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await provider.GetRequiredService<IScheduler>().StartAsync(TestToken);
        await Task.WhenAny(first.Task, second.Task).WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        Assert.True(first.Task.IsCompletedSuccessfully);
        Assert.False(second.Task.IsCompleted);
        await provider.GetRequiredKeyedService<IScheduler>("other").StartAsync(TestToken);
        await second.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
    }

    [Fact]
    public void RejectedConfigurationRestoresReplacedDelegatesAndMarkers()
    {
        var services = new ServiceCollection();
        var id = Guid.NewGuid();
        services.AddSaSchedule(b =>
        {
            b.Options(_ => { });
            b.AddJob((_, _) => Task.CompletedTask, id);
        });
        var before = services.ToArray();
        Assert.Throws<InvalidOperationException>(() => services.AddSaSchedule(b =>
        {
            b.AddJob((_, _) => Task.CompletedTask, id);
            b.Options(_ => { });
        }));
        Assert.Equal(before, services.ToArray());
    }

    [Fact]
    public void NamedDuplicateWithDifferentTypeFailsDuringRegistration()
    {
        var services = new ServiceCollection();
        var id = Guid.NewGuid();
        services.AddSaSchedule("one", b => b.AddJob((_, _) => Task.CompletedTask, id));
        var before = services.ToArray();
        Assert.Throws<ArgumentException>(() => services.AddSaSchedule("one", b => b.AddJob<OtherJob>(id)));
        Assert.Equal(before, services.ToArray());
    }

    [Fact]
    public void InvalidCallbacksAndTimeoutFailDuringRegistration()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentNullException>(() => services.AddSaSchedule(b => b.AddJob(TestValue.Null<Func<IJobContext, CancellationToken, Task>>())));
        Assert.Throws<ArgumentNullException>(() => services.AddSaSchedule(b => b.AddJob<OtherJob>(TestValue.Null<Action<IServiceProvider, IJobBuilder>>())));
        Assert.Throws<ArgumentOutOfRangeException>(() => services.AddSaSchedule(b =>
            b.AddJob<OtherJob>().WithShutdownTimeout(TimeSpan.FromDays(50))));
        Assert.Empty(services);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AsyncOnlyDependenciesAreReleasedEvenWhenConstructionFails(bool fail)
    {
        var services = new ServiceCollection();
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.AddScoped(_ => new Resource(disposed, fail));
        services.AddSaSchedule(b => b.AddJob<ScopedJob>().RunOnce().StartImmediate());
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await provider.GetRequiredService<IScheduler>().StartAsync(TestToken);
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
    }

    [Fact]
    public async Task CancelledRestartDoesNotStopRunningJobs()
    {
        var services = new ServiceCollection();
        services.AddSaSchedule(b => b.AddJob<OtherJob>().WithConcurrencyLimit(0));
        await using var provider = services.BuildServiceProvider();
        var scheduler = provider.GetRequiredService<IScheduler>();
        Assert.Equal(1, await scheduler.StartAsync(TestToken));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scheduler.RestartAsync(cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.True(Assert.Single(scheduler.Jobs).IsStarted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_CancellationInterruptsDrainAndPreservesCallerToken(bool cancelLifetime)
    {
        var services = new ServiceCollection();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.AddSaSchedule(b => b.AddJob((_, _) =>
        {
            entered.TrySetResult();
            return release.Task;
        }));
        await using var provider = services.BuildServiceProvider();
        var scheduler = provider.GetRequiredService<IScheduler>();
        await scheduler.StartAsync(TestToken);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
            var restart = scheduler.RestartAsync(startup.Token, lifetime.Token);
            var caller = cancelLifetime ? lifetime : startup;
            await caller.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => restart.WaitAsync(TimeSpan.FromSeconds(5), TestToken));
            Assert.Equal(caller.Token, error.CancellationToken);
            Assert.False(Assert.Single(scheduler.Jobs).IsStarted);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposalTimeoutLeavesScopeOwnedByRunningJob(bool asyncDispose)
    {
        var services = new ServiceCollection();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.AddScoped(_ => new Resource(disposed, false));
        services.AddSaSchedule(b => b.AddJob(async (context, _) =>
        {
            context.ServiceProvider.GetRequiredService<Resource>();
            entered.SetResult();
            await release.Task;
        }).RunOnce().StartImmediate().WithShutdownTimeout(TimeSpan.FromMilliseconds(100)));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var scheduler = provider.GetRequiredService<IScheduler>();
        var job = Assert.Single(scheduler.Jobs);
        await job.StartAsync(TestToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        try
        {
            if (asyncDispose) await job.DisposeAsync();
            else job.Dispose();
            Assert.False(disposed.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
    }

    [Fact]
    public async Task PausingDuringTimingPreventsThePendingIteration()
    {
        var services = new ServiceCollection();
        IJobScheduler? job = null;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.AddSaSchedule(b => b.AddJob((_, _) =>
        {
            executed.TrySetResult();
            return Task.CompletedTask;
        }).RunOnce().WithTiming(new PauseTiming(() =>
        {
            TestValue.Required(job).ConcurrencyLimit = 0;
            paused.TrySetResult();
        })));
        await using var provider = services.BuildServiceProvider();
        job = Assert.Single(provider.GetRequiredService<IScheduler>().Jobs);
        await job.StartAsync(TestToken);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        await Task.Delay(50, TestToken);
        Assert.False(executed.Task.IsCompleted);
        job.ConcurrencyLimit = 1;
        await executed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
    }

    private sealed class PauseTiming(Action pause) : IJobTiming
    {
        public string TimingName => "pause";

        public DateTimeOffset? GetNextOccurrence(DateTimeOffset dateTime)
        {
            pause();
            return dateTime;
        }
    }

    private sealed class Resource(TaskCompletionSource disposed, bool fail) : IAsyncDisposable
    {
        public bool Fail => fail;

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            disposed.SetResult();
        }
    }

    private sealed class ScopedJob : IJob
    {
        public ScopedJob(Resource resource)
        {
            if (resource.Fail) throw new InvalidOperationException("Construction failed.");
        }

        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class OtherJob : IJob
    {
        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
