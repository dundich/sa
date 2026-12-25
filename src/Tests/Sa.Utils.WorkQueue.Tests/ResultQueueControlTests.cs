namespace Sa.Utils.WorkQueue.Tests;

public sealed class ResultQueueControlTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task ResumeRestoresLastClampedLimitAndNeverReopensStoppedQueue()
    {
        await using ISaWorkChannel<int, int> queue = new SaWorkChannel<int, int>(
            (n, _) => Task.FromResult(n), new() { ConcurrencyLimit = 0, MaxConcurrency = 3 });
        queue.ResumeProcessing();
        Assert.Equal(1, queue.ConcurrencyLimit);
        queue.ConcurrencyLimit = 8;
        queue.PauseProcessing();
        queue.PauseProcessing();
        Assert.Equal(SaWorkPoolState.Paused, queue.PoolState);
        Assert.True(queue.IsEnabled);
        var pending = queue.ExecuteAsync(7, cancellationToken: TestToken);
        Assert.False(pending.IsCompleted);
        queue.ResumeProcessing();
        Assert.Equal(3, queue.MaxConcurrency);
        Assert.Equal(3, queue.ConcurrencyLimit);
        Assert.Equal(7, await pending.WaitAsync(Limit, TestToken));
        queue.ConcurrencyLimit = 2;
        queue.ConcurrencyLimit = 0;
        queue.ResumeProcessing();
        Assert.Equal(2, queue.ConcurrencyLimit);
        queue.PauseProcessing();
        await queue.ShutdownAsync();
        queue.ResumeProcessing();
        Assert.Equal(0, queue.ConcurrencyLimit);
        Assert.Equal(SaWorkPoolState.Stopped, queue.PoolState);
    }

    [Theory]
    [InlineData(SaReaderCancelMode.Hard)]
    [InlineData(SaReaderCancelMode.Soft)]
    public async Task PauseRespectsActiveWorkPolicyAndRetainsBufferedRequest(SaReaderCancelMode mode)
    {
        var started = Signal();
        var release = Signal();
        await using var queue = new SaWorkChannel<int, int>(async (n, ct) =>
        {
            if (n == 1)
            {
                started.SetResult();
                await release.Task.WaitAsync(Limit, ct);
            }
            return n;
        }, new() { MaxConcurrency = 1, ReaderCancelMode = mode });
        var active = queue.ExecuteAsync(1, cancellationToken: TestToken);
        await started.Task.WaitAsync(Limit, TestToken);
        var next = queue.ExecuteAsync(2, cancellationToken: TestToken);
        queue.PauseProcessing();
        if (mode == SaReaderCancelMode.Hard)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(Limit, TestToken));
        }
        else
        {
            release.SetResult();
            Assert.Equal(1, await active.WaitAsync(Limit, TestToken));
        }
        Assert.False(next.IsCompleted);
        queue.ResumeProcessing();
        Assert.Equal(2, await next.WaitAsync(Limit, TestToken));
    }

    [Fact]
    public async Task ScalingUpSeparatesTwoCallsWithIdenticalInput()
    {
        var firstStarted = Signal();
        var release = Signal();
        int calls = 0;
        await using var queue = new SaWorkChannel<string, int>(async (_, ct) =>
        {
            int id = Interlocked.Increment(ref calls);
            if (id == 1)
            {
                firstStarted.SetResult();
                await release.Task.WaitAsync(Limit, ct);
            }
            return id;
        }, new() { MaxConcurrency = 2, ConcurrencyLimit = 1 });
        var first = queue.ExecuteAsync("same", cancellationToken: TestToken);
        await firstStarted.Task.WaitAsync(Limit, TestToken);
        var second = queue.ExecuteAsync("same", cancellationToken: TestToken);
        Assert.False(second.IsCompleted);
        queue.ConcurrencyLimit = 2;
        Assert.Equal(2, await second.WaitAsync(Limit, TestToken));
        Assert.False(first.IsCompleted);
        release.SetResult();
        Assert.Equal(1, await first);
    }

    [Fact]
    public async Task GroupRestoresEachLimitAndStartsAllShutdownsBeforeWaiting()
    {
        var started = Signal();
        var release = Signal();
        await using var first = new SaWorkChannel<int, int>(async (n, ct) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(Limit, TestToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return n;
        }, new() { MaxConcurrency = 2, ConcurrencyLimit = 2 });
        await using var second = new SaWorkChannel<string, string>((s, _) => Task.FromResult(s),
            new() { MaxConcurrency = 1 });
        var group = new SaWorkQueueGroup([first, second, first]);
        group.PauseProcessing();
        Assert.Equal(0, first.ConcurrencyLimit);
        Assert.Equal(0, second.ConcurrencyLimit);
        group.ResumeProcessing();
        Assert.Equal(2, first.ConcurrencyLimit);
        Assert.Equal(1, second.ConcurrencyLimit);
        var running = first.ExecuteAsync(1, cancellationToken: TestToken);
        await started.Task.WaitAsync(Limit, TestToken);
        second.PauseProcessing();
        var pending = second.ExecuteAsync("queued", cancellationToken: TestToken);
        var stop = group.ShutdownAsync();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Limit, TestToken));
            Assert.False(stop.IsCompleted);
            Assert.Same(first.ShutdownAsync(), first.ShutdownAsync());
        }
        finally
        {
            release.SetResult();
        }
        await Task.WhenAll(stop, group.ShutdownAsync()).WaitAsync(Limit, TestToken);
        Assert.True(running.IsCanceled);
        group.ResumeProcessing();
        Assert.False(first.IsEnabled);
        Assert.False(second.IsEnabled);
    }
}
