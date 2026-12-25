using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Diagnostics;

namespace Sa.Utils.WorkQueue.Tests;

public sealed class WorkQueueRegressionTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    private static SaWorkQueueOptions<int> Options(Func<int, CancellationToken, Task> process)
        => SaWorkQueueOptions.Create<int>(process).WithQueueCapacity(16).WithMaxConcurrency(1);

    [Fact]
    public async Task ResumingBufferedQueue_IsolatesCallerAndFlowsProcessorContext()
    {
        AsyncLocal<string?> local = new();
        var seen = new TaskCompletionSource<(string? Before, string? After, bool SameActivity)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var queue = new SaWorkChannel<int>(Options(async (_, _) =>
        {
            string? before = local.Value;
            local.Value = "processor";
            using var activity = new Activity("processor").Start();
            await Task.Yield();
            seen.SetResult((before, local.Value, ReferenceEquals(activity, Activity.Current)));
        }).WithConcurrencyLimit(0));

        Assert.True(queue.TryEnqueue(1));
        local.Value = "caller";
        queue.ConcurrencyLimit = 1;
        var result = await seen.Task.WaitAsync(Budget, TestToken);
        Assert.Null(result.Before);
        Assert.Equal("processor", result.After);
        Assert.True(result.SameActivity);
        Assert.Equal("caller", local.Value);
    }

    [Fact]
    public async Task RepeatedPendingWrites_ShareConvertedTaskAndRecoverFromCancellation()
    {
        await using var q = new SaWorkChannel<int>(Options((_, _) => Task.CompletedTask)
            .WithConcurrencyLimit(0).WithQueueCapacity(1));
        Assert.True(q.TryEnqueue(0));
        for (int i = 0; i < 32; i++)
        {
            using var caller = new CancellationTokenSource();
            var write = q.EnqueueAsync(i, caller.Token).AsTask();
            await caller.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
            Assert.Equal(caller.Token, error.CancellationToken);
        }

        var shared = q.EnqueueAsync(42, TestToken).AsTask();
        q.ConcurrencyLimit = 1;
        Assert.True(await shared.WaitAsync(Budget, TestToken));
        Assert.True(await shared);
        await q.WaitForIdleAsync(cancellationToken: TestToken).WaitAsync(Budget, TestToken);
        Assert.Equal(0, q.QueueTasks);
    }

    [Theory]
    [InlineData(SaReaderCancelMode.Hard)]
    [InlineData(SaReaderCancelMode.Soft)]
    public async Task Rearm_WaitsForPhysicalSlot(SaReaderCancelMode mode)
    {
        WedgedProcessor processor = new();
        await using var q = new SaWorkChannel<int>(Options(processor.ExecuteAsync).WithReaderCancelMode(mode));
        try
        {
            await q.EnqueueAsync(0, TestToken);
            await processor.Entered.WaitAsync(Budget, TestToken);
            for (int i = 0; i < 10; i++)
            {
                q.ConcurrencyLimit = 0;
                Assert.True(q.TryEnqueue(i));
                q.ConcurrencyLimit = 1;
            }
            Assert.Equal(1, processor.Executions);
            Assert.Equal(SaWorkPoolState.Active, q.PoolState);
        }
        finally
        {
            processor.Release();
        }
        await q.WaitForIdleAsync(cancellationToken: TestToken).WaitAsync(Budget, TestToken);
        Assert.Equal(11, processor.Executions);
    }

    [Fact]
    public async Task ForceWithoutTimeout_CallerCancelsWaitAndPreservesBuffer()
    {
        WedgedProcessor processor = new();
        await using var q = new SaWorkChannel<int>(Options(processor.ExecuteAsync));
        using var cts = new CancellationTokenSource();
        try
        {
            Assert.True(q.TryEnqueue(1));
            await processor.Entered.WaitAsync(Budget, TestToken);
            Assert.True(q.TryEnqueue(2));
            var wait = q.ForceCancelReadersAsync(ct: cts.Token);
            await cts.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(Budget, TestToken));
            Assert.Equal(cts.Token, error.CancellationToken);
            Assert.Equal(2, q.QueueTasks);
        }
        finally
        {
            processor.Release();
        }
    }

    [Fact]
    public async Task ForceAfterSoftPause_CancelsInFlightWorkOnly()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var q = new SaWorkChannel<int>(Options((_, token) =>
        {
            started.TrySetResult();
            return Task.Delay(Timeout.Infinite, token);
        }).WithReaderCancelMode(SaReaderCancelMode.Soft));
        Assert.True(q.TryEnqueue(1));
        await started.Task.WaitAsync(Budget, TestToken);
        q.ConcurrencyLimit = 0;
        Assert.True(q.TryEnqueue(2));
        await q.ForceCancelReadersAsync(Budget, TestToken);
        Assert.Equal(1, q.QueueTasks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shutdown_ReentrantTokenCallbackDoesNotWaitForItself(bool asyncStop)
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SaWorkChannel<int>? q = null;
        q = new(Options(async (_, token) =>
        {
            using var registration = token.Register(() => TestValue.Required(q).Dispose());
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        }));
        Assert.True(q.TryEnqueue(1));
        await started.Task.WaitAsync(Budget, TestToken);
        var stop = asyncStop ? q.ShutdownAsync() : Task.Run(q.Dispose, TestToken);
        await stop.WaitAsync(Budget, TestToken);
        await q.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Stop_BoundsBlockedTokenCallback(bool? asyncStop)
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var q = new SaWorkChannel<int>(Options(async (_, token) =>
        {
            using var registration = token.Register(() =>
            {
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            });
            started.TrySetResult();
            await release.Task;
        }).WithShutdownTimeout(TimeSpan.FromMilliseconds(200)));
        Assert.True(q.TryEnqueue(1));
        await started.Task.WaitAsync(Budget, TestToken);
        try
        {
            if (asyncStop is { } asyncShutdown)
            {
                var stop = asyncShutdown ? q.ShutdownAsync() : Task.Run(q.Dispose, TestToken);
                await entered.Task.WaitAsync(Budget, TestToken);
                await stop.WaitAsync(Budget, TestToken);
            }
            else
            {
                var force = q.ForceCancelReadersAsync(TimeSpan.FromMilliseconds(200), TestToken);
                await entered.Task.WaitAsync(Budget, TestToken);
                await Assert.ThrowsAsync<TimeoutException>(() => force);
            }
        }
        finally
        {
            release.TrySetResult();
        }
        if (asyncStop == false)
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => q.WaitForIdleAsync(cancellationToken: TestToken));
            return;
        }
        await q.WaitForIdleAsync(cancellationToken: TestToken).WaitAsync(Budget, TestToken);
    }

    [Fact]
    public async Task ForceDrain_DoesNotChaseCallbackRetries()
    {
        int dropped = 0;
        SaWorkChannel<int>? queue = null;
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var q = queue = new SaWorkChannel<int>(Options((_, ct) =>
        {
            started.TrySetResult();
            return Task.Delay(Timeout.Infinite, ct);
        }).WithStatusCallback((item, result) =>
        {
            var status = result.Status;
            if (status == SaWorkStatus.Faulted && ++dropped < 100) TestValue.Required(queue).TryEnqueue(item);
        }));
        Assert.True(q.TryEnqueue(1));
        await started.Task.WaitAsync(Budget, TestToken);
        Assert.True(q.TryEnqueue(2));
        await q.ForceCancelReadersAsync(Budget, TestToken);
        Assert.Equal(1, dropped);
        Assert.Equal(1, q.QueueTasks);
    }

    [Fact]
    public async Task InvalidTimeout_DoesNotStopReaders()
    {
        var options = Options((_, _) => Task.CompletedTask);
        var large = TimeSpan.FromDays(60);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.WithShutdownTimeout(large));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SaWorkChannel<int>(options with { ShutdownTimeout = large }));
        await using var queue = new SaWorkChannel<int>(options);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => queue.ForceCancelReadersAsync(large, TestToken));
        Assert.Equal(1, queue.ConcurrencyLimit);
    }

    [Fact]
    public async Task DI_RespectsOtherSettingsAndDoesNotCaptureFirstRequest()
    {
        AsyncLocal<string?> context = new();
        var seen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ServiceCollection services = new();
        services.ConfigureAll<SaWorkQueueSettings>(s => s.QueueCapacity = 341);
        services.AddSaWorkQueue<int>(b => b.WithMaxConcurrency(1).WithProcess((_, _) =>
        {
            seen.TrySetResult(context.Value);
            return Task.CompletedTask;
        }));
        await using var provider = services.BuildServiceProvider();
        context.Value = "first";
        var queue = provider.GetRequiredService<ISaWorkChannel<int>>();
        context.Value = "second";
        Assert.Equal(341, queue.QueueCapacity);
        Assert.True(queue.TryEnqueue(1));
        Assert.Null(await seen.Task.WaitAsync(Budget, TestToken));
    }

    [Fact]
    public void DI_RejectsKnownScopedProcessor()
    {
        ServiceCollection services = new();
        services.AddScoped<WedgedProcessor>();
        Assert.Throws<InvalidOperationException>(() => services.AddSaWorkQueue<int>(b => b.UseProcessor<WedgedProcessor>()));
    }

    [Fact]
    public async Task BrokenDisplayName_DoesNotStopReader()
    {
        var log = new RecordingLogger<SaWorkChannel<int>>();
        await using var q = new SaWorkChannel<int>(Options((_, _) => Task.CompletedTask)
            .WithEnqueueStrategy(SaEnqueueStrategy.Skip)
            .WithItemDisplayName(_ => throw new InvalidOperationException()), log);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        Assert.True(await q.EnqueueAsync(1, TestToken, cts.Token));
        await q.WaitForIdleAsync(cancellationToken: TestToken).WaitAsync(Budget, TestToken);
        Assert.True(q.IsEnabled);
    }
}
