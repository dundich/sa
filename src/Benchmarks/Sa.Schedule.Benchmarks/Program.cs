using Microsoft.Extensions.DependencyInjection;
using Sa.Schedule;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Sa.Schedule.Benchmarks;

internal static class Program
{
    private static async Task Main()
    {
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription}, CPUs={Environment.ProcessorCount}, server GC={System.Runtime.GCSettings.IsServerGC}");
        Console.WriteLine("scope scenario iterations B/iteration ns/iteration");
        foreach (var lifetime in new[] { JobScopeLifetime.PerRun, JobScopeLifetime.PerIteration })
        {
            await MeasureAsync<SyncJob>(lifetime, 300_000);
            await MeasureAsync<ScopedJob>(lifetime, 300_000);
            await MeasureAsync<YieldJob>(lifetime, 50_000);
        }
    }

    private static async Task MeasureAsync<TJob>(JobScopeLifetime lifetime, int count) where TJob : class, IJob
    {
        var meter = new Meter(count);
        var services = new ServiceCollection();
        services.AddSingleton(meter);
        services.AddScoped<Resource>();
        services.AddSaSchedule(b => b.AddJob<TJob>().WithConcurrencyLimit(1).WithScopeLifetime(lifetime));
        await using var provider = services.BuildServiceProvider();
        var scheduler = provider.GetRequiredService<IScheduler>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await scheduler.StartAsync(lifetimeToken: timeout.Token);
        var sample = await meter.Sample.Task.WaitAsync(timeout.Token);
        await scheduler.StopAsync();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{lifetime} {typeof(TJob).Name} {count} {(double)sample.Bytes / count:F2} {sample.Elapsed.TotalNanoseconds / count:F1}"));
    }

    // Sample at equal points in the actual loop. Exclude provider construction, the
    // initial scope, warmup and shutdown. Process-wide counters include async hops.
    private sealed class Meter(int count)
    {
        private const ulong Warmup = 20_000;
        private long _start;
        private long _allocated;
        public TaskCompletionSource<(long Bytes, TimeSpan Elapsed)> Sample { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Tick(ulong iteration, CancellationToken token)
        {
            if (iteration == Warmup)
            {
                _allocated = GC.GetTotalAllocatedBytes(true);
                _start = Stopwatch.GetTimestamp();
            }
            else if (iteration == Warmup + (ulong)count)
            {
                var elapsed = Stopwatch.GetElapsedTime(_start);
                Sample.SetResult((GC.GetTotalAllocatedBytes(true) - _allocated, elapsed));
                return Task.Delay(Timeout.Infinite, token);
            }
            return Task.CompletedTask;
        }
    }

    private sealed class SyncJob(Meter meter) : IJob
    {
        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
            => meter.Tick(context.NumIterations, cancellationToken);
    }

    private sealed class Resource : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class ScopedJob(Meter meter, Resource resource) : IJob
    {
        public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
        {
            GC.KeepAlive(resource);
            return meter.Tick(context.NumIterations, cancellationToken);
        }
    }

    private sealed class YieldJob(Meter meter) : IJob
    {
        public async Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
        {
            await Task.Yield();
            await meter.Tick(context.NumIterations, cancellationToken);
        }
    }
}
