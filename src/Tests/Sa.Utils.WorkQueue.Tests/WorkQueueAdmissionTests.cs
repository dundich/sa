using Microsoft.Extensions.DependencyInjection;

namespace Sa.Utils.WorkQueue.Tests;

public sealed class WorkQueueAdmissionTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static SaWorkQueueOptions<int> Paused() =>
        SaWorkQueueOptions.Create<int>((_, _) => Task.CompletedTask)
            .WithConcurrencyLimit(0).WithQueueCapacity(1);

    [Fact]
    public async Task OverflowAndCancellation_ReleaseTheWriterSlot()
    {
        await using var queue = new SaWorkChannel<int>(Paused().WithMaxPendingWriters(1));
        Assert.True(queue.TryEnqueue(1));
        using var cts = new CancellationTokenSource();
        var waiting = queue.EnqueueAsync(2, cts.Token).AsTask();
        Assert.False(waiting.IsCompleted);
        await Assert.ThrowsAsync<SaWorkQueueFullException>(() => queue.EnqueueAsync(3, TestToken).AsTask());
        await cts.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(cts.Token, error.CancellationToken);
        var next = queue.EnqueueAsync(4, TestToken).AsTask();
        Assert.False(next.IsCompleted);
        queue.ConcurrencyLimit = 1;
        Assert.True(await next.WaitAsync(TestToken));
        await queue.WaitForIdleAsync(cancellationToken: TestToken);
        Assert.True(queue.IsIdle());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ZeroLimit_ReportsPartialBatch(bool memory)
    {
        await using var queue = new SaWorkChannel<int>(Paused().WithMaxPendingWriters(0));
        int[] values = [1, 2, 3];
        var ex = await Assert.ThrowsAsync<SaWorkQueueFullException>(() => memory
            ? queue.EnqueueManyAsync(values.AsMemory(), TestToken).AsTask()
            : queue.EnqueueManyAsync(values.AsEnumerable(), TestToken).AsTask());
        Assert.Equal(1, ex.AcceptedCount);
        Assert.Equal(2, ex.TotalCount);
        Assert.Equal(1, queue.QueueTasks);
        await queue.ShutdownAsync();
        Assert.True(queue.IsIdle());
    }

    [Fact]
    public async Task Span_AcceptsOnlyPrefix_AndDrainAllocatesNoSyntheticErrors()
    {
        List<(int, SaWorkResult)> seen = [];
        await using var queue = new SaWorkChannel<int>(Paused().WithQueueCapacity(2)
            .WithStatusCallback((item, result) => seen.Add((item, result))));
        Assert.Equal(0, queue.TryEnqueueMany([]));
        Assert.Equal(2, queue.TryEnqueueMany([1, 2, 3]));
        Assert.Equal(0, queue.TryEnqueueMany([3]));
        Assert.Equal(2, queue.QueueTasks);
        await queue.ShutdownAsync();
        var dropped = new SaWorkResult(SaWorkStatus.Faulted, SaWorkCancelReason.Shutdown, null);
        Assert.Equal([(1, dropped), (2, dropped)], seen);
        Assert.True(queue.IsIdle());
    }

    [Fact]
    public async Task DefaultDetaches_ExplicitExecutionTokenSurvivesAdmission()
    {
        using var cts = new CancellationTokenSource();
        List<SaWorkResult> seen = [];
        await using var queue = new SaWorkChannel<int>(Paused().WithQueueCapacity(2)
            .WithStatusCallback((_, result) => seen.Add(result)));
        Assert.Equal(1024, queue.MaxPendingWriters);
        await queue.EnqueueAsync(1, cts.Token);
        await queue.EnqueueAsync(2, TestToken, cts.Token);
        await cts.CancelAsync();
        queue.ConcurrencyLimit = 1;
        await queue.WaitForIdleAsync(cancellationToken: TestToken);
        Assert.Equal([SaWorkStatus.Running, SaWorkStatus.Completed, SaWorkStatus.Aborted], seen.Select(r => r.Status));
        Assert.Equal(SaWorkCancelReason.Producer, seen[^1].CancelReason);
        Assert.Null(seen[^1].Error);
    }

    [Fact]
    public void WriterLimit_ValidatedAndAppliedByDi()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Paused().WithMaxPendingWriters(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SaWorkChannel<int>(Paused() with { MaxPendingWriters = -1 }));
        Assert.True(new SaWorkQueueSettingsValidator().Validate(null, new() { MaxPendingWriters = -1 }).Failed);
        var services = new ServiceCollection();
        services.AddSaWorkQueue<int>(b => b.WithProcess((_, _) => Task.CompletedTask)
            .WithMaxPendingWriters(17).WithConcurrencyLimit(0));
        using var provider = services.BuildServiceProvider();
        Assert.Equal(17, provider.GetRequiredService<ISaWorkChannel<int>>().MaxPendingWriters);
    }
}
