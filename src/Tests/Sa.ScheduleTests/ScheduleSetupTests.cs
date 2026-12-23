using Microsoft.Extensions.DependencyInjection;
using Sa.Fixture;
using Sa.Schedule;

namespace Sa.ScheduleTests;


public sealed class ScheduleSetupTests(ScheduleSetupTests.Fixture fixture)
    : IClassFixture<ScheduleSetupTests.Fixture>
{
    public class Fixture : SaFixture<IScheduler>
    {
        private readonly TaskCompletionSource<TimeSpan> _secondRun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<TimeSpan> SecondRun => _secondRun.Task;

        private sealed class SomeJob(Fixture owner) : IJob
        {
            private long _firstRun;

            public async Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
            {
                if (context.NumIterations == 1) _firstRun = System.Diagnostics.Stopwatch.GetTimestamp();
                if (context.NumIterations == 2)
                {
                    owner._secondRun.TrySetResult(System.Diagnostics.Stopwatch.GetElapsedTime(_firstRun));
                }
                await Task.Delay(10, cancellationToken);
            }
        }

        public Fixture()
        {
            Services.AddSingleton(this);
            Services.AddSaSchedule(b =>
            {
                b
                    .AddJob<SomeJob>()
                    .EveryTime(TimeSpan.FromMilliseconds(100))
                    .StartImmediate()
                    ;
            });
        }
    }

    private IScheduler Sub => fixture.Sub;


    [Fact]
    public async Task Check_ExecuteCounterJob()
    {
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(1, await Sub.StartAsync(token));
        try
        {
            // Observe actual iterations. A busy test host may schedule the first one late.
            var elapsed = await fixture.SecondRun.WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.True(elapsed >= TimeSpan.FromMilliseconds(90), $"Iterations ran only {elapsed} apart.");
        }
        finally
        {
            await Sub.StopAsync(TestContext.Current.CancellationToken);
        }
    }
}
