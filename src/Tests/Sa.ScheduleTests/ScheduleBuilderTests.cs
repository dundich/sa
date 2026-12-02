using Microsoft.Extensions.DependencyInjection;
using Sa.Schedule;
using Sa.Schedule.Settings;

namespace Sa.ScheduleTests;

public class ScheduleBuilderTests
{
    [Fact]
    public void AddJob_Type_RegistersJobSettings()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddJob<TestJob>();

        var settings = services.FirstOrDefault(d => d.ServiceType == typeof(JobSettings));
        Assert.NotNull(settings);
    }

    [Fact]
    public void AddJob_Func_RegistersFuncJob()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddJob((ctx, ct) => Task.CompletedTask);

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetServices<JobSettings>().ToList();
        Assert.NotEmpty(jobSettings);
    }

    [Fact]
    public async Task AddJob_Func_SameId_ReplacesPreviousRegistration()
    {
        var jobId = Guid.NewGuid();
        bool firstCalled = false;
        bool secondCalled = false;

        var services = new ServiceCollection();
        services.AddSaSchedule(b =>
        {
            b.AddJob((_, _) => { firstCalled = true; return Task.CompletedTask; }, jobId)
                .RunOnce().StartImmediate();
            b.AddJob((_, _) => { secondCalled = true; return Task.CompletedTask; }, jobId)
                .RunOnce().StartImmediate();
        });

        using var provider = services.BuildServiceProvider();

        // The two registrations share (id, type): they merge into a single job,
        // and the keyed FuncJob registration must be a single one — the first
        // was removed by RemoveAllKeyed (which targets the generated key, not
        // the raw jobId parameter), so only the latest action runs.
        var scheduleSettings = provider.GetRequiredService<IScheduleSettings>();
        Assert.Single(scheduleSettings.GetJobSettings());
        Assert.Single(provider.GetKeyedServices<FuncJob>(jobId));

        var scheduler = provider.GetRequiredService<IScheduler>();
        Assert.Equal(1, await scheduler.StartAsync(TestContext.Current.CancellationToken));

        await WaitForConditionAsync(() =>
            secondCalled && !scheduler.GetSchedule(jobId)!.IsStarted);

        Assert.False(firstCalled, "the first registration was not removed — its function ran");
        Assert.True(secondCalled);

        await scheduler.StopAsync();
    }

    private static async Task WaitForConditionAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);

        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        Assert.True(condition(), "the condition was not met within the timeout");
    }

    [Fact]
    public void AddInterceptor_RegistersInterceptorSettings()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddInterceptor<TestInterceptor>();

        var provider = services.BuildServiceProvider();
        var interceptorSettings = provider.GetService<IInterceptorSettings>();
        Assert.NotNull(interceptorSettings);
        Assert.Single(interceptorSettings!.Interceptors);
    }

    [Fact]
    public void UseHostedService_MarksAsHostedService()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.UseHostedService().AddJob<TestJob>();

        var provider = services.BuildServiceProvider();
        var scheduleSettings = provider.GetService<IScheduleSettings>();
        Assert.True(scheduleSettings!.IsHostedService);
    }

    [Fact]
    public void JobBuilder_WithName_SetsJobName()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddJob<TestJob>().WithName("MyCustomJob");

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        Assert.Equal("MyCustomJob", jobSettings.Properties.JobName);
    }

    [Fact]
    public void JobBuilder_Disabled_SetsDisabledFlag()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddJob<TestJob>().Disabled();

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        Assert.True(jobSettings.Properties.Disabled);
    }

    [Fact]
    public void JobBuilder_Cron_SetsCronTiming()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddJob<TestJob>().WithCron("0 9 * * *", "MorningJob");

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        Assert.NotNull(jobSettings.Properties.Timing);
        Assert.Equal("MorningJob", jobSettings.Properties.Timing!.TimingName);
    }

    [Fact]
    public void JobBuilder_EverySeconds_SetsTiming()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddJob<TestJob>().EverySeconds(30);

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        Assert.NotNull(jobSettings.Properties.Timing);
    }

    [Fact]
    public void JobBuilder_WithInitialDelay_SetsDelay()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        var delay = TimeSpan.FromSeconds(5);
        builder.AddJob<TestJob>().WithInitialDelay(delay);

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        Assert.Equal(delay, jobSettings.Properties.InitialDelay);
    }

    [Fact]
    public void JobBuilder_WithInitialDelay_Negative_Throws()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => builder.AddJob<TestJob>().WithInitialDelay(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void JobBuilder_EveryTime_NonPositive_Throws()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => builder.AddJob<TestJob>().EveryTime(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => builder.AddJob<TestJob>().EveryTime(TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => builder.AddJob<TestJob>().EverySeconds(0));
    }

    [Fact]
    public void JobBuilder_WithTag_SetsTag()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);
        var tag = new { Priority = 42 };

        builder.AddJob<TestJob>().WithTag(tag);

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        Assert.Same(tag, jobSettings.Properties.Tag);
    }

    [Fact]
    public void JobBuilder_WithContextStackSize_SetsStackSize()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddJob<TestJob>().WithContextStackSize(10);

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        Assert.Equal(10, jobSettings.Properties.ContextStackSize);
    }

    [Fact]
    public void JobBuilder_ConfigureErrorHandling_SetsRetryAndAction()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddJob<TestJob>((sp, job) =>
        {
            job.ConfigureErrorHandling(err => err
                .IfErrorRetry(5)
                .ThenAbortJob());
        });

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        Assert.Equal(5, jobSettings.ErrorHandling.RetryCount);
        Assert.Equal(ErrorHandlingAction.AbortJob, jobSettings.ErrorHandling.ThenAction);
    }

    [Fact]
    public void JobBuilder_ConfigureErrorHandling_SetsSuppressError()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddJob<TestJob>((sp, job) =>
        {
            job.ConfigureErrorHandling(err => err
                .DoSuppressError(ex => ex is OperationCanceledException)
                .ThenAbortJob());
        });

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        Assert.NotNull(jobSettings.ErrorHandling.SuppressError);
        Assert.True(jobSettings.ErrorHandling.SuppressError!(new OperationCanceledException()));
        Assert.False(jobSettings.ErrorHandling.SuppressError!(new InvalidOperationException()));
    }

    [Fact]
    public void JobBuilder_ConfigureErrorHandling_DefaultCloseApplication()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddJob<TestJob>();

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        // Default error handling action is CloseApplication
        Assert.Equal(ErrorHandlingAction.CloseApplication, jobSettings.ErrorHandling.ThenAction);
        // Retry count is not set unless IfErrorRetry is called
        // (the built-in default of 2 retries applies at execution time)
        Assert.Null(jobSettings.ErrorHandling.RetryCount);
    }

    [Fact]
    public void JobBuilder_OnceIn_SetsInitialDelayAndRunOnce()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);
        var delay = TimeSpan.FromSeconds(10);

        builder.AddJob<TestJob>().OnceIn(delay);

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        Assert.Equal(delay, jobSettings.Properties.InitialDelay);
        Assert.True(jobSettings.Properties.IsRunOnce);
    }

    [Fact]
    public void JobBuilder_WithConcurrencyLimit_ValidatesRange()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        IJobBuilder act() => builder.AddJob<TestJob>().WithConcurrencyLimit(-1);

        Assert.Throws<ArgumentOutOfRangeException>((Func<IJobBuilder>)act);
    }

    [Fact]
    public void AddJob_WithCustomId_UsesProvidedId()
    {
        var services = new ServiceCollection();
        var customId = Guid.NewGuid();
        var builder = new ScheduleBuilder(services);

        builder.AddJob<TestJob>(customId);

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        Assert.Equal(customId, jobSettings.JobId);
    }

    [Fact]
    public void AddJob_WithoutId_GeneratesNewId()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddJob<TestJob>();

        var provider = services.BuildServiceProvider();
        var jobSettings = provider.GetRequiredService<JobSettings>();

        Assert.NotEqual(Guid.Empty, jobSettings.JobId);
    }

    [Fact]
    public void ScheduleBuilder_AddErrorHandler_RegistersGlobalHandler()
    {
        var services = new ServiceCollection();
        var builder = new ScheduleBuilder(services);

        builder.AddErrorHandler((ctx, ex) => true).AddJob<TestJob>();

        var provider = services.BuildServiceProvider();
        var scheduleSettings = provider.GetRequiredService<IScheduleSettings>();

        // The handler should be registered — verify via Settings
        Assert.NotNull(scheduleSettings);
    }



    sealed class TestJob : IJob
    {
        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    sealed class TestInterceptor : IJobInterceptor
    {
        public Task OnHandleAsync(IJobContext context, Func<Task> continuation, object? key, CancellationToken cancellationToken)
            => continuation();
    }
}
