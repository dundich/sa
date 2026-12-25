namespace Sa.Utils.WorkQueue.Tests;

public sealed class WorkQueueResultTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static SaWorkQueueSettings Paused => new() { QueueCapacity = 1, ConcurrencyLimit = 0, MaxConcurrency = 1 };
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task ResultsMatchInputsEvenWhenTheyCompleteInReverse()
    {
        var started = Signal();
        var release = Signal();
        await using ISaWorkChannel<int, string> queue = new SaWorkChannel<int, string>(async (n, ct) =>
        {
            if (n == 1)
            {
                started.SetResult();
                await release.Task.WaitAsync(ct);
            }
            return $"item{n}";
        }, new() { ConcurrencyLimit = 2, MaxConcurrency = 2 });
        var first = queue.ExecuteAsync(1, cancellationToken: TestToken);
        await started.Task.WaitAsync(Limit, TestToken);
        Assert.Equal("item2", await queue.ExecuteAsync(2, cancellationToken: TestToken).WaitAsync(Limit, TestToken));
        Assert.False(first.IsCompleted);
        release.SetResult();
        Assert.Equal("item1", await first);
    }

    [Fact]
    public async Task FailureIsLocalAndRetainsIdentity()
    {
        var failure = new IOException("test");
        await using var queue = new SaWorkChannel<int, int>((n, _) =>
            n == 1 ? throw failure : Task.FromResult(n), new() { MaxConcurrency = 1 });
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => queue.ExecuteAsync(1, cancellationToken: TestToken)));
        Assert.Equal(2, await queue.ExecuteAsync(2, Timeout.InfiniteTimeSpan, TestToken));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AbandonBeforeStart_CoversBufferAndPendingWriter(bool writer, bool timeout)
    {
        var clock = new ManualTimeProvider();
        List<int> seen = [];
        await using var queue = new SaWorkChannel<int, int>((n, _) =>
        {
            seen.Add(n);
            return Task.FromResult(n);
        }, Paused, clock);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var first = writer ? queue.ExecuteAsync(1, cancellationToken: TestToken) : null;
        var waiting = queue.ExecuteAsync(2, Limit, caller.Token);
        Assert.False(waiting.IsCompleted);
        if (timeout)
        {
            clock.Advance(Limit);
            await Assert.ThrowsAsync<TimeoutException>(() => waiting);
        }
        else
        {
            await caller.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.Equal(caller.Token, error.CancellationToken);
        }
        queue.ConcurrencyLimit = 1;
        if (first != null) Assert.Equal(1, await first);
        Assert.Equal(3, await queue.ExecuteAsync(3, cancellationToken: TestToken));
        await queue.WaitForIdleAsync(cancellationToken: TestToken);
        Assert.DoesNotContain(2, seen);
        Assert.Equal(0, queue.QueueTasks);
        Assert.Equal(1, queue.AvailableCapacity);
    }

    [Fact]
    public async Task DeadlineIsNotResetWhenWriterEntersBuffer()
    {
        var clock = new ManualTimeProvider();
        var started = Signal();
        var release = Signal();
        await using var queue = new SaWorkChannel<int, int>(async (n, ct) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(ct);
            return n;
        }, Paused, clock);
        var first = queue.ExecuteAsync(1, cancellationToken: TestToken);
        var next = queue.ExecuteAsync(2, Limit, TestToken);
        clock.Advance(TimeSpan.FromSeconds(3));
        queue.ConcurrencyLimit = 1;
        await started.Task.WaitAsync(Limit, TestToken);
        clock.Advance(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<TimeoutException>(() => next);
        release.SetResult();
        Assert.Equal(1, await first);
    }

    [Fact]
    public async Task StartTimeoutCannotCancelActiveWork_CallerWaitsForCleanup()
    {
        var clock = new ManualTimeProvider();
        var started = Signal();
        var cleanup = Signal();
        var release = Signal();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        await using var queue = new SaWorkChannel<int, int>(async (_, ct) =>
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
            return 0;
        }, new() { MaxConcurrency = 1 }, clock);
        var result = queue.ExecuteAsync(1, Limit, caller.Token);
        await started.Task.WaitAsync(Limit, TestToken);
        Assert.Equal(0, clock.ArmedCount);
        clock.Advance(Limit);
        Assert.False(result.IsCompleted);
        Assert.False(cleanup.Task.IsCompleted);
        await caller.CancelAsync();
        await cleanup.Task.WaitAsync(Limit, TestToken);
        Assert.False(result.IsCompleted);
        release.SetResult();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
        Assert.Equal(caller.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(SaEnqueueStrategy.Skip)]
    [InlineData(SaEnqueueStrategy.Throw)]
    [InlineData(SaEnqueueStrategy.Wait)]
    public async Task RejectedWritesHaveAnExplicitFailure(SaEnqueueStrategy strategy)
    {
        var settings = Paused;
        settings.EnqueueStrategy = strategy;
        settings.MaxPendingWriters = 0;
        await using var queue = new SaWorkChannel<int, int>((n, _) => Task.FromResult(n), settings);
        var first = queue.ExecuteAsync(1, cancellationToken: TestToken);
        await Assert.ThrowsAsync<SaWorkQueueFullException>(() => queue.ExecuteAsync(2, cancellationToken: TestToken));
        queue.ConcurrencyLimit = 1;
        Assert.Equal(1, await first);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopCompletesActiveBufferedAndBlockedRequests(bool dispose)
    {
        var started = Signal();
        var queue = new SaWorkChannel<int, int>(async (n, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return n;
        }, new() { MaxConcurrency = 1, QueueCapacity = 1 });
        await using var owner = queue;
        var first = queue.ExecuteAsync(1, cancellationToken: TestToken);
        await started.Task.WaitAsync(Limit, TestToken);
        var buffered = queue.ExecuteAsync(2, cancellationToken: TestToken);
        var blocked = queue.ExecuteAsync(3, cancellationToken: TestToken);
        Assert.Equal(3, queue.QueueTasks);
        Task stop = dispose ? queue.DisposeAsync().AsTask() : queue.ShutdownAsync();
        await Task.WhenAll(stop, queue.ShutdownAsync()).WaitAsync(Limit, TestToken);
        Assert.False(queue.IsEnabled);
        Assert.True(first.IsCanceled);
        Assert.True(buffered.IsCanceled);
        Assert.True(blocked.IsCanceled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.ExecuteAsync(4, cancellationToken: TestToken));
    }

    [Fact]
    public async Task HungProcessorCannotStrandResultsOnShutdown()
    {
        var clock = new ManualTimeProvider();
        var started = Signal();
        var release = Signal();
        var finished = Signal();
        await using var queue = new SaWorkChannel<int, int>(async (n, _) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(Limit, TestToken);
            finished.SetResult();
            return n;
        }, new() { MaxConcurrency = 1, ShutdownTimeout = Limit }, clock);
        var first = queue.ExecuteAsync(1, cancellationToken: TestToken);
        await started.Task.WaitAsync(Limit, TestToken);
        var next = queue.ExecuteAsync(2, cancellationToken: TestToken);
        var stop = queue.ShutdownAsync();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
            clock.Advance(Limit);
            await stop.WaitAsync(Limit, TestToken);
            await Assert.ThrowsAsync<TimeoutException>(() => first);
        }
        finally
        {
            release.TrySetResult();
            await finished.Task.WaitAsync(Limit, TestToken);
        }
        Assert.True(first.IsFaulted);
    }

    [Fact]
    public async Task InvalidDeadlineAndAlreadyCancelledCallNeverEnterQueue()
    {
        await using var queue = new SaWorkChannel<int, int>((n, _) => Task.FromResult(n), Paused);
        foreach (var delay in new[] { TimeSpan.Zero, TimeSpan.FromTicks(-1), TimeSpan.MaxValue })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => queue.ExecuteAsync(1, delay, TestToken));

        var token = new CancellationToken(true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queue.ExecuteAsync(2, Limit, token));
        Assert.Equal(token, error.CancellationToken);
        Assert.Equal(0, queue.QueueTasks);
    }

    [Fact]
    public async Task PausedQueue_ShutdownSettlesAllWritersWithoutReaders()
    {
        await using var queue = new SaWorkChannel<int, int>((_, _) => throw new InvalidOperationException(), Paused);
        var tasks = Enumerable.Range(1, 100).Select(n => queue.ExecuteAsync(n, cancellationToken: TestToken)).ToArray();
        Assert.Equal(SaWorkPoolState.Paused, queue.PoolState);
        await queue.ShutdownAsync().WaitAsync(Limit, TestToken);
        Assert.All(tasks, task => Assert.True(task.IsCanceled));
        Assert.Equal(0, queue.QueueTasks);
    }

    [Fact]
    public async Task ConcurrentCancellationAndStart_ExecuteAtMostOnceAndSettleEveryCall()
    {
        var calls = new int[128];
        await using var queue = new SaWorkChannel<int, int>(async (n, ct) =>
        {
            Interlocked.Increment(ref calls[n]);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            return n;
        }, new() { ConcurrencyLimit = 0, MaxConcurrency = 4, QueueCapacity = 32 });
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var tasks = Enumerable.Range(0, calls.Length).Select(n => queue.ExecuteAsync(n, Limit, caller.Token)).ToArray();
        queue.ConcurrencyLimit = 4;
        await caller.CancelAsync();
        for (int i = 0; i < tasks.Length; i++)
        {
            try
            {
                Assert.Equal(i, await tasks[i].WaitAsync(Limit, TestToken));
            }
            catch (OperationCanceledException error)
            {
                Assert.Equal(caller.Token, error.CancellationToken);
            }
        }
        await queue.WaitForIdleAsync(cancellationToken: TestToken);
        Assert.All(calls, count => Assert.InRange(count, 0, 1));
    }
}
