using System.Collections.Concurrent;

namespace Sa.Utils.WorkQueue.Tests;

public class WorkQueueTests
{
    private sealed class TestModel
    {
        public string Data { get; set; } = string.Empty;
        public bool WasProcessed { get; set; }
    }

    private sealed class TestWork : ISaWork<TestModel>
    {
        public Task ExecuteAsync(TestModel model, CancellationToken cancellationToken)
        {
            model.WasProcessed = true;
            return Task.CompletedTask;
        }
    }

    private sealed class TestWorkWithDelay(TimeSpan delay) : ISaWork<TestModel>
    {
        private readonly TimeSpan _delay = delay;

        public async Task ExecuteAsync(TestModel model, CancellationToken cancellationToken)
        {
            await Task.Delay(_delay, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            model.WasProcessed = true;
        }
    }

    private sealed class TestWorkThatThrows : ISaWork<TestModel>
    {
        public Task ExecuteAsync(TestModel model, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("Test exception");
        }
    }

    static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Enqueue_SingleTask_ExecutesAndCompletes()
    {
        // Arrange
        var model = new TestModel();
        var processor = new TestWorkWithDelay(TimeSpan.FromMilliseconds(50));
        using var queue = new SaWorkChannel<TestModel>(SaWorkQueueOptions.Create<TestModel>(processor));

        // Act
        await queue.EnqueueAsync(model, cancellationToken: TestToken);
        await queue.WaitForIdleAsync(cancellationToken: TestToken);

        // Assert
        Assert.True(model.WasProcessed);
        Assert.Equal(0, queue.QueueTasks);

    }


    [Fact]
    public async Task Enqueue_WaitForIdle_Completed()
    {
        // Arrange
        var model = new TestModel();
        var processor = new TestWorkWithDelay(TimeSpan.FromMilliseconds(10));
        using var queue = new SaWorkChannel<TestModel>(SaWorkQueueOptions.Create<TestModel>(processor));

        await queue.WaitForIdleAsync(cancellationToken: TestToken);
        // Act
        await queue.EnqueueAsync(model, cancellationToken: TestToken);
        await queue.WaitForIdleAsync(cancellationToken: TestToken);

        await queue.WaitForIdleAsync(cancellationToken: TestToken);

        // Assert
        Assert.True(model.WasProcessed);
        Assert.Equal(0, queue.QueueTasks);
    }

    [Fact]
    public async Task Enqueue_MultipleTasks_AllExecuted()
    {
        // Arrange
        var processor = new TestWorkWithDelay(TimeSpan.FromMilliseconds(30));
        using var queue = new SaWorkChannel<TestModel>(SaWorkQueueOptions.Create<TestModel>(processor));
        var models = new List<TestModel>
        {
            new(), new(), new()
        };

        // Act
        foreach (var model in models)
            await queue.EnqueueAsync(model, cancellationToken: TestToken);

        await queue.WaitForIdleAsync(cancellationToken: TestToken);

        // Assert
        Assert.All(models, m => Assert.True(m.WasProcessed));
        Assert.Equal(0, queue.QueueTasks);
    }

    [Fact]
    public async Task ConcurrencyLimit_Respected()
    {
        // Arrange
        var delay = TimeSpan.FromMilliseconds(120);
        var processor = new TestWorkWithDelay(delay);

        var concurrencyLimit = 3;
        using var queue = new SaWorkChannel<TestModel>(SaWorkQueueOptions.Create<TestModel>(processor)
            .WithConcurrencyLimit(concurrencyLimit));

        var models = new List<TestModel> { new(), new(), new(), new(), new(), new(), new() };

        // Act
        foreach (var model in models)
            await queue.EnqueueAsync(model, cancellationToken: TestToken);

        await Task.Delay(50, TestToken);

        // Assert
        Assert.True(queue.ConcurrencyLimit <= concurrencyLimit, "Concurrency limit violated");

        Assert.False(queue.IsIdle());

        await queue.WaitForIdleAsync(cancellationToken: TestToken);


        Assert.Equal(0, queue.QueueTasks);
    }

    [Fact]
    public async Task FaultedTask_StatusIsFaulted()
    {
        List<(SaWorkStatus Status, Exception? LastError)> changes = [];

        // Arrange
        var processor = new TestWorkThatThrows();

        using var queue = new SaWorkChannel<TestModel>(SaWorkQueueOptions.Create<TestModel>(processor)
            .WithStatusCallback((_, result) => changes.Add((result.Status, result.Error))));

        var model = new TestModel();

        // Act
        await queue.EnqueueAsync(model, cancellationToken: TestToken);
        await Task.Delay(100, TestToken);

        // Assert

        Assert.Contains(changes, x => x.Status == SaWorkStatus.Faulted);

        Assert.Contains(changes, x => x.LastError is InvalidOperationException);
        Assert.Contains(changes, x => x.LastError?.Message == "Test exception");
    }

    [Fact]
    public async Task CancelledTask_StatusIsAborted()
    {
        List<SaWorkStatus> statuses = [];


        // Arrange
        using var cts = new CancellationTokenSource();
        var processor = new TestWorkWithDelay(TimeSpan.FromSeconds(5));

        using var queue = new SaWorkChannel<TestModel>(SaWorkQueueOptions.Create<TestModel>(processor)
            .WithStatusCallback((_, result) => statuses.Add(result.Status)));

        var model = new TestModel();

        // Act
        await queue.EnqueueAsync(model, TestToken, cts.Token);
        await cts.CancelAsync();

        await queue.WaitForIdleAsync(cancellationToken: TestToken);

        // Assert

        Assert.Contains(SaWorkStatus.Aborted, statuses);
    }

    [Fact]
    public async Task ShutdownAsync_StopsProcessing()
    {
        ConcurrentBag<SaWorkStatus> errors = [];

        // Arrange
        // All five items have to be *in flight* when the shutdown starts. An item still sitting
        // in the buffer is drained as Faulted ("dropped"), not Cancelled ("interrupted"), so with
        // the default pool — ProcessorCount readers and a buffer of the same size — the expected
        // count silently depended on the core count: a 4-core CI runner started 4 readers, left
        // the fifth item buffered, and the assertion went 5 != 4. Hence the explicit pool size
        // and the "started" signal below instead of a sleep.
        using var started = new SemaphoreSlim(0);
        using var gate = new SemaphoreSlim(0);

        using var queue = new SaWorkChannel<TestModel>(SaWorkQueueOptions.Create<TestModel>(async (_, ct) =>
            {
                started.Release();
                await gate.WaitAsync(ct);
            })
            .WithMaxConcurrency(5)
            .WithConcurrencyLimit(5)
            .WithQueueCapacity(5)
            .WithStatusCallback((m, result) =>
            {
                var s = result.Status;
                if (s == SaWorkStatus.Cancelled)
                    errors.Add(s);
            }));

        // Note for stability agents: CancellationToken.None is used intentionally here.
        // This test asserts that exactly 5 enqueued tasks end up as Cancelled during
        // ShutdownAsync. TestContext.Current.CancellationToken would self-cancel when the
        // test times out, causing one task to complete before shutdown and breaking
        // Assert.Equal(5, errors.Count).
        for (int i = 0; i < 5; i++)
            await queue.EnqueueAsync(new TestModel(), cancellationToken: CancellationToken.None);

        for (int i = 0; i < 5; i++)
        {
            Assert.True(
                await started.WaitAsync(TimeSpan.FromSeconds(5), TestToken),
                "An enqueued item never started, so the shutdown would interrupt fewer than five.");
        }

        // Act
        await queue.ShutdownAsync();

        // Assert
        Assert.False(queue.IsEnabled);
        Assert.True(queue.QueueTasks <= 5);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await queue.EnqueueAsync(new TestModel(), cancellationToken: CancellationToken.None);
        });

        await queue.WaitForIdleAsync(cancellationToken: TestToken);
        Assert.Equal(0, queue.QueueTasks);

        Assert.Equal(5, errors.Count);
    }



    [Fact]
    public async Task ShutdownAsync_ConcurrentCallers_AllWaitForTheDrain()
    {
        // Второй вызывающий раньше возвращался сразу, пока первый ещё отменял ридеров и
        // сливал буфер: «shutdown завершён» означал разное в зависимости от того, кто
        // спросил. Теперь проигравший ждёт победителя.
        using var entered = new SemaphoreSlim(0);
        using var gate = new SemaphoreSlim(0);

        // Ридер сидит в элементе, который не прерывается отменой: shutdown паркуется на нём,
        // и без релиза гейта завершиться не может.
        using var queue = new SaWorkChannel<int>(
            SaWorkQueueOptions.Create<int>(async (_, _) =>
                {
                    entered.Release();
                    await gate.WaitAsync(CancellationToken.None);
                })
                .WithConcurrencyLimit(1)
                .WithQueueCapacity(4));

        await queue.EnqueueAsync(1, TestToken);
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(5), TestToken));

        var first = queue.ShutdownAsync();
        var second = queue.ShutdownAsync();

        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        gate.Release();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), TestToken);

        Assert.False(queue.IsEnabled);
        Assert.True(queue.IsIdle());
    }

    [Fact]
    public async Task Observer_InvokedOnStateChange()
    {

        List<SaWorkStatus> statuses = [];


        // Arrange
        var processor = new TestWork();
        using var queue = new SaWorkChannel<TestModel>(
            SaWorkQueueOptions.Create<TestModel>(processor)
                .WithStatusCallback((_, result) => statuses.Add(result.Status)));

        var model = new TestModel();

        // Act
        await queue.EnqueueAsync(model, cancellationToken: TestToken);
        await queue.WaitForIdleAsync(cancellationToken: TestToken);

        // Assert
        Assert.True(statuses.Count >= 2); // Running → Completed
        Assert.Contains(statuses, x => x == SaWorkStatus.Running);
        Assert.Contains(statuses, x => x == SaWorkStatus.Completed);
    }

    [Fact]
    public async Task DisposeAsync_CleansUpResources()
    {
        // Arrange
        var processor = new TestWork();
        var queue = new SaWorkChannel<TestModel>(
            SaWorkQueueOptions.Create<TestModel>(processor));

        await queue.EnqueueAsync(new TestModel(), cancellationToken: TestToken);
        await queue.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(()
            => queue.EnqueueAsync(new TestModel(), cancellationToken: TestToken).AsTask());
    }

    [Fact]
    public void ConcurrencyLimit_NegativeValue_Throws()
    {
        using var queue = new SaWorkChannel<TestModel>(
            SaWorkQueueOptions.Create<TestModel>(new TestWork()));

        var before = queue.ConcurrencyLimit;

        // A sign mistake must not become a queue that stays paused forever while
        // still reporting IsEnabled == true: there is nothing for the caller to
        // react to. The constructor and WithConcurrencyLimit already reject it.
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => queue.ConcurrencyLimit = -1);
        Assert.Equal("value", ex.ParamName);

        // A rejected value must leave the queue exactly as it was.
        Assert.Equal(before, queue.ConcurrencyLimit);
    }

    [Fact]
    public void MaxConcurrency_NegativeValue_Throws()
    {
        // "Unbounded" is null, or 0 through WithMaxConcurrency. A negative value
        // has no reading — it used to be folded to the processor count here, so a
        // sign mistake looked like a deliberate default.
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => _ = new SaWorkChannel<int>(
            SaWorkQueueOptions.Create<int>((_, _) => Task.CompletedTask) with { MaxConcurrency = -4 }));

        Assert.Equal("MaxConcurrency", ex.ParamName);
    }

    [Fact]
    public async Task Enqueue_Disposed_Throws()
    {
        var queue = new SaWorkChannel<TestModel>(
            SaWorkQueueOptions.Create<TestModel>(new TestWork()));
        queue.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(()
            => queue.EnqueueAsync(new TestModel(), cancellationToken: TestToken).AsTask());
    }

    [Fact]
    public async Task ShutdownAsync_CleansUpResources()
    {
        // Arrange
        var processor = new TestWork();
        var queue = new SaWorkChannel<TestModel>(
            SaWorkQueueOptions.Create<TestModel>(processor));

        await queue.EnqueueAsync(new TestModel(), cancellationToken: TestToken);
        await queue.ShutdownAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(()
            => queue.EnqueueAsync(new TestModel(), cancellationToken: TestToken).AsTask());
    }

    /// <summary>
    /// A shutdown started from another queue's shutdown flow waits for its own shutdown to
    /// finish: the re-entrancy guard belongs to one queue, not to the flow that happens to
    /// be running.
    /// </summary>
    /// <remarks>
    /// The guard exists so a status callback invoked by the drain does not wait on the
    /// shutdown that invoked it. While it was a <em>static</em> async-local it keyed on the
    /// execution context instead, so any queue shut down from inside that flow skipped the
    /// wait — and "shutdown completed" stopped meaning the same thing to every caller, which
    /// is the entire point of <c>_shutdownCompleted</c>.
    /// </remarks>
    [Fact]
    public async Task ShutdownAsync_OfAnotherQueue_FromInsideAShutdownFlow_StillWaits()
    {
        var wedged = new WedgedProcessor();

        await using var other = new SaWorkChannel<int>(
            SaWorkQueueOptions.Create<int>(wedged)
                .WithConcurrencyLimit(1)
                .WithMaxConcurrency(1)
                .WithQueueCapacity(1));

        await other.EnqueueAsync(1, TestToken);
        await wedged.Entered.WaitAsync(TestToken);

        // This shutdown is owned by the test thread and cannot finish until the wedged item
        // returns; the nested call must wait for it rather than report success early.
        var otherShutdown = other.ShutdownAsync();

        Task? nested = null;

        await using var first = new SaWorkChannel<int>(
            SaWorkQueueOptions.Create<int>((_, _) => Task.CompletedTask)
                .WithConcurrencyLimit(0)
                .WithStatusCallback((_, _) => nested = other.ShutdownAsync()));

        // A buffered item makes the shutdown report through the status callback, i.e. run
        // the nested call from inside a shutdown body — the situation the guard keys on.
        first.TryEnqueue(1);
        await first.ShutdownAsync();

        try
        {
            Assert.NotNull(nested);
            Assert.False(
                nested!.IsCompleted,
                "the nested ShutdownAsync returned before the other queue's shutdown finished");
        }
        finally
        {
            wedged.Release();
        }

        await otherShutdown;
        await nested!;
    }
}
