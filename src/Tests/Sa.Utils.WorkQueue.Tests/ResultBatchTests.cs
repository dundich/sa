namespace Sa.Utils.WorkQueue.Tests;

public sealed class ResultBatchTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static SaWorkQueueSettings Paused => new()
    {
        QueueCapacity = 1,
        ConcurrencyLimit = 0,
        MaxConcurrency = 2,
        MaxPendingWriters = 1
    };

    [Fact]
    public async Task BatchWaitsForOneWriteAndPreservesPositionsIncludingDuplicates()
    {
        var release = Signal();
        var last = Signal();
        await using ISaWorkChannel<int, int> queue = new SaWorkChannel<int, int>(async (n, ct) =>
        {
            if (n == 1) await release.Task.WaitAsync(Limit, ct);
            if (n == 4) last.SetResult();
            return n * 10;
        }, Paused);
        var batch = queue.ExecuteManyAsync(new[] { 1, 2, 3, 2, 4 }, cancellationToken: TestToken);
        Assert.Equal(2, queue.QueueTasks);
        queue.ConcurrencyLimit = 2;
        await last.Task.WaitAsync(Limit, TestToken);
        Assert.False(batch.IsCompleted);
        release.SetResult();
        var actual = await batch.WaitAsync(Limit, TestToken);
        Assert.Equal([10, 20, 30, 20, 40], actual);
    }

    [Fact]
    public async Task ProcessorFailureDoesNotPreventLaterItemsFromRunning()
    {
        var failure = new IOException();
        List<int> seen = [];
        await using var queue = new SaWorkChannel<int, int>((n, _) =>
        {
            seen.Add(n);
            return n == 1 ? throw failure : Task.FromResult(n);
        }, new() { MaxConcurrency = 1, QueueCapacity = 1, MaxPendingWriters = 1 });
        var batch = queue.ExecuteManyAsync(new[] { 1, 2, 3, 4 }, cancellationToken: TestToken);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => batch.WaitAsync(Limit, TestToken)));
        Assert.Equal([1, 2, 3, 4], seen);
        Assert.Equal(1, queue.ConcurrencyLimit);
        Assert.Equal(SaWorkPoolState.Active, queue.PoolState);
    }

    [Theory]
    [InlineData(SaEnqueueStrategy.Skip)]
    [InlineData(SaEnqueueStrategy.Throw)]
    [InlineData(SaEnqueueStrategy.Wait)]
    public async Task PartialRejectionAbandonsBufferedInputWithoutWaitingForResume(SaEnqueueStrategy strategy)
    {
        var settings = Paused;
        settings.EnqueueStrategy = strategy;
        settings.MaxPendingWriters = 0;
        int calls = 0;
        await using var queue = new SaWorkChannel<int, int>((_, _) => Task.FromResult(Interlocked.Increment(ref calls)), settings);
        var batch = queue.ExecuteManyAsync(new[] { 1, 2, 3 }, cancellationToken: TestToken);
        await Assert.ThrowsAsync<SaWorkQueueFullException>(() => batch.WaitAsync(Limit, TestToken));
        queue.ResumeProcessing();
        await queue.WaitForIdleAsync(cancellationToken: TestToken).WaitAsync(Limit, TestToken);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BlockedWritePreservesCancellationOrDeadline(bool timeout)
    {
        var clock = new ManualTimeProvider();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        await using var queue = new SaWorkChannel<int, int>((n, _) => Task.FromResult(n), Paused, clock);
        var batch = queue.ExecuteManyAsync(new[] { 1, 2, 3 }, Limit, caller.Token);
        Assert.False(batch.IsCompleted);
        if (timeout)
        {
            clock.Advance(Limit);
            await Assert.ThrowsAsync<TimeoutException>(() => batch.WaitAsync(TimeSpan.FromSeconds(10), TestToken));
            Assert.True(batch.IsFaulted);
        }
        else
        {
            await caller.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.WaitAsync(Limit, TestToken));
            Assert.Equal(caller.Token, error.CancellationToken);
        }
    }

    [Fact]
    public async Task CancellationWaitsForActiveCleanup()
    {
        var started = Signal();
        var cleanup = Signal();
        var release = Signal();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        await using var queue = new SaWorkChannel<int, int>(async (n, ct) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                cleanup.SetResult();
                await release.Task.WaitAsync(Limit, TestToken);
            }
            return n;
        }, new() { MaxConcurrency = 1, QueueCapacity = 1 });
        var batch = queue.ExecuteManyAsync(new[] { 1, 2, 3, 4 }, cancellationToken: caller.Token);
        await started.Task.WaitAsync(Limit, TestToken);
        await caller.CancelAsync();
        await cleanup.Task.WaitAsync(Limit, TestToken);
        Assert.False(batch.IsCompleted);
        release.SetResult();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.WaitAsync(Limit, TestToken));
        Assert.Equal(caller.Token, error.CancellationToken);
    }

    [Fact]
    public async Task EmptyInvalidAndStoppedBatches()
    {
        await using var queue = new SaWorkChannel<int, int>((n, _) => Task.FromResult(n), Paused);
        Assert.Empty(await queue.ExecuteManyAsync(ReadOnlyMemory<int>.Empty, cancellationToken: TestToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => queue.ExecuteManyAsync(new[] { 1 }, TimeSpan.Zero, TestToken));
        var batch = queue.ExecuteManyAsync(new[] { 1, 2, 3 }, cancellationToken: TestToken);
        await queue.ShutdownAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.WaitAsync(Limit, TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.ExecuteManyAsync(new[] { 4 }, cancellationToken: TestToken));
    }
}
