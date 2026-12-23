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
        Assert.Throws<ArgumentNullException>(() => services.AddSaSchedule(b => b.AddJob(null!)));
        Assert.Throws<ArgumentNullException>(() => services.AddSaSchedule(b => b.AddJob<OtherJob>((Action<IServiceProvider, IJobBuilder>)null!)));
        Assert.Throws<ArgumentOutOfRangeException>(() => services.AddSaSchedule(b =>
            b.AddJob<OtherJob>().WithShutdownTimeout(TimeSpan.FromDays(50))));
        Assert.Empty(services);
    }

    private sealed class OtherJob : IJob
    {
        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
