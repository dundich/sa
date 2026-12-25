using Microsoft.Extensions.DependencyInjection;
using Sa.Schedule;

namespace Sa.ScheduleTests;

public sealed class JobHandlerTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed class Resource;

    [Fact]
    public async Task NamedSchedule_UsesLastHandlerAndItsServices()
    {
        var services = new ServiceCollection();
        var id = Guid.NewGuid();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.AddSaSchedule("worker", b =>
        {
            b.AddJob(id).Run<Resource>((_, _) => throw new InvalidOperationException());
            b.AddJob(id).Run<IServiceProvider, TimeProvider, IServiceScopeFactory, IServiceProviderIsService>(
                (sp, clock, factory, registry, ct) =>
                {
                    if (clock == TimeProvider.System && factory == sp.GetRequiredService<IServiceScopeFactory>()
                        && registry.IsService(typeof(TimeProvider)))
                    {
                        started.TrySetResult(ct);
                    }

                    return Task.Delay(Timeout.Infinite, ct);
                }).StartImmediate();
        });
        services.AddSingleton(TimeProvider.System);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var scheduler = provider.GetRequiredKeyedService<IScheduler>("worker");
        Assert.Single(scheduler.Jobs);
        await scheduler.StartAsync(TestToken);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        await scheduler.StopAsync(TestToken);
        Assert.True(token.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingService_FailsWhenBuildingSettings(bool named)
    {
        var services = new ServiceCollection();
        static void Configure(IScheduleBuilder b) =>
            b.AddJob().RunWithContext<Resource>((_, _, _) => Task.CompletedTask);

        if (named) services.AddSaSchedule("worker", Configure);
        else services.AddSaSchedule(Configure);

        using var provider = services.BuildServiceProvider();
        var error = Assert.Throws<InvalidOperationException>(() => named
            ? provider.GetRequiredKeyedService<IScheduleSettings>("worker")
            : provider.GetRequiredService<IScheduleSettings>());
        Assert.Contains(nameof(Resource), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Handler_MustBeCompletedExactlyOnce()
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddSaSchedule(b => b.AddJob()));
        new ServiceCollection().AddSaSchedule(b =>
        {
            var job = b.AddJob();
            Assert.Throws<ArgumentNullException>(() => job.RunWithContext(TestValue.Null<Func<IJobContext, CancellationToken, Task>>()));
            job.Run(_ => Task.CompletedTask);
            Assert.Throws<InvalidOperationException>(() => job.RunWithContext((_, _) => Task.CompletedTask));
        });
    }
}
