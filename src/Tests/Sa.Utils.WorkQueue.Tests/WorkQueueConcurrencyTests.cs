using System.Collections.Concurrent;

namespace Sa.Utils.WorkQueue.Tests;


public sealed class WorkQueueConcurrencyTests : IAsyncLifetime
{
    static CancellationToken TestToken => TestContext.Current.CancellationToken;

    internal sealed class TrackingWork(
    Func<BlockingTaskModel, CancellationToken, Task>? executeFunc = null) : ISaWork<BlockingTaskModel>
    {
        private readonly Func<BlockingTaskModel, CancellationToken, Task>? _executeFunc = executeFunc;

        // Thread-safe
        private int _maxParallelObserved;
        private int _currentParallel;
        private long _completedCount;
        private long _failedCount;
        private long _cancelledCount;

        public int MaxParallelObserved => Volatile.Read(ref _maxParallelObserved);
        public long CompletedCount => Interlocked.Read(ref _completedCount);
        public long FailedCount => Interlocked.Read(ref _failedCount);
        public long CancelledCount => Interlocked.Read(ref _cancelledCount);
        public long TotalProcessed => CompletedCount + FailedCount + CancelledCount;

        public async Task ExecuteAsync(BlockingTaskModel model, CancellationToken cancellationToken)
        {
            int current = Interlocked.Increment(ref _currentParallel);
            try
            {
                int max = Volatile.Read(ref _maxParallelObserved);
                if (current > max)
                {
                    Interlocked.CompareExchange(ref _maxParallelObserved, current, max);
                }

                await model.AllowCompletion.Task;


                if (_executeFunc != null)
                    await _executeFunc(model, cancellationToken);
                else
                    await Task.Delay(50, cancellationToken); // Default delay
            }
            finally
            {
                Interlocked.Decrement(ref _currentParallel);
            }
        }

        public void HandleChanges(
            BlockingTaskModel _,
            SaWorkResult result)
        {
            var status = result.Status;

            switch (status)
            {
                case SaWorkStatus.Completed:
                    Interlocked.Increment(ref _completedCount);
                    break;
                case SaWorkStatus.Faulted:
                    Interlocked.Increment(ref _failedCount);
                    break;
                case SaWorkStatus.Cancelled:
                    Interlocked.Increment(ref _cancelledCount);
                    break;
            }
        }

        public void Reset()
        {
            Volatile.Write(ref _maxParallelObserved, 0);
            Volatile.Write(ref _currentParallel, 0);
            Interlocked.Exchange(ref _completedCount, 0);
            Interlocked.Exchange(ref _failedCount, 0);
            Interlocked.Exchange(ref _cancelledCount, 0);
        }
    }

    internal sealed record BlockingTaskModel(
        TimeSpan? Delay = null,
        bool ShouldFail = false,
        string? Id = null
    )
    {
        public TaskCompletionSource AllowCompletion { get; }
            = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlockingTaskModel Unlock()
        {
            AllowCompletion.SetResult();
            return this;
        }
    };


    private readonly List<IDisposable> _disposables = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var d in _disposables)
        {
            if (d is IAsyncDisposable ad)
                await ad.DisposeAsync();
            else
                d.Dispose();
        }
        _disposables.Clear();
    }

    private SaWorkChannel<BlockingTaskModel> CreateQueue(
        TrackingWork work,
        int concurrencyLimit,
        int? queueCapacity = null,
        int? maxConcurrency = null)
    {
        var options = new SaWorkQueueOptions<BlockingTaskModel>
        {
            Processor = work,
            ConcurrencyLimit = concurrencyLimit,
            MaxConcurrency = maxConcurrency ?? concurrencyLimit * 2,
            QueueCapacity = queueCapacity ?? 100,
            StatusChanged = work.HandleChanges
        };

        var queue = new SaWorkChannel<BlockingTaskModel>(options);
        _disposables.Add(queue);
        return queue;
    }



    [Fact]
    public async Task ConcurrencyLimit_Respected_AtStartup()
    {
        // Arrange
        var work = new TrackingWork();
        var queue = CreateQueue(work, concurrencyLimit: 3);

        var blockers = new List<TaskCompletionSource>();

        // Act: enqueue 10 tasks that block until we allow them
        for (int i = 0; i < 10; i++)
        {
            var model = new BlockingTaskModel();
            blockers.Add(model.AllowCompletion);
            await queue.EnqueueAsync(model, TestToken);
        }

        await Task.Delay(200, TestToken);


        Assert.True(work.MaxParallelObserved <= 3,
            $"Expected max parallel <= 3, but observed {work.MaxParallelObserved}");

        Assert.True(work.MaxParallelObserved >= 1, "At least one task should have started");


        foreach (var tcs in blockers)
            tcs.SetResult();

        await queue.WaitForIdleAsync(cancellationToken: TestToken);

        Assert.Equal(10, work.TotalProcessed);
    }

    [Fact]
    public async Task ConcurrencyLimit_Zero_StopsProcessing()
    {
        // Arrange
        var work = new TrackingWork();
        var queue = CreateQueue(work, concurrencyLimit: 0);

        // Enqueue tasks
        for (int i = 0; i < 5; i++)
        {
            var model = new BlockingTaskModel(Delay: TimeSpan.FromMilliseconds(10));
            await queue.EnqueueAsync(model, TestToken);
            model.Unlock(); // Сразу разрешаем завершение
        }

        Assert.Equal(5, queue.QueueTasks + work.TotalProcessed);

        await Task.Delay(300, TestToken);

        Assert.Equal(5, queue.QueueTasks + work.TotalProcessed);
        Assert.Equal(0, work.TotalProcessed);

        // Восстанавливаем лимит и ждём завершения
        queue.ConcurrencyLimit = 2;
        await queue.WaitForIdleAsync(cancellationToken: TestToken);
        Assert.Equal(5, work.TotalProcessed);
    }

    [Fact]
    public async Task ConcurrencyLimit_DynamicIncrease_Works()
    {
        // Arrange
        var work = new TrackingWork();
        var queue = CreateQueue(work, concurrencyLimit: 2);

        var phase1Blockers = new List<TaskCompletionSource>();
        var phase2Blockers = new List<TaskCompletionSource>();

        // Act Phase 1: enqueue 4 tasks with limit=2
        for (int i = 0; i < 4; i++)
        {
            var model = new BlockingTaskModel(Id: $"P1-{i}");
            phase1Blockers.Add(model.AllowCompletion);
            await queue.EnqueueAsync(model, TestToken);
        }
        await Task.Delay(150, TestToken);

        int maxAtPhase1 = work.MaxParallelObserved;
        Assert.True(maxAtPhase1 <= 2, $"Phase 1: expected <=2, got {maxAtPhase1}");

        // Act Phase 2: increase limit to 4 and enqueue more
        queue.ConcurrencyLimit = 4;

        for (int i = 0; i < 4; i++)
        {
            var model2 = new BlockingTaskModel(Id: $"P2-{i}");
            phase2Blockers.Add(model2.AllowCompletion);
            await queue.EnqueueAsync(model2, TestToken);
        }
        await Task.Delay(150, TestToken);

        // Assert: после увеличения лимита должно быть возможно до 4 параллельных
        Assert.True(work.MaxParallelObserved <= 4,
            $"Expected max parallel <= 4, but observed {work.MaxParallelObserved}");
        Assert.True(work.MaxParallelObserved > maxAtPhase1,
            "Max parallel should have increased after raising limit");

        // Завершаем все задачи
        foreach (var tcs in phase1Blockers.Concat(phase2Blockers))
            tcs.SetResult();

        await queue.WaitForIdleAsync(cancellationToken: TestToken);
        Assert.Equal(8, work.TotalProcessed);
    }

    [Fact]
    public async Task ConcurrencyLimit_DynamicDecrease_ThrottlesReaders()
    {
        // Arrange
        var work = new TrackingWork();
        var queue = CreateQueue(work, concurrencyLimit: 4);

        var blockers = new List<TaskCompletionSource>();
        var startedEvents = new List<TaskCompletionSource>();

        // Act: enqueue 8 tasks
        for (int i = 0; i < 8; i++)
        {
            var model = new BlockingTaskModel(Id: $"T-{i}");
            var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            blockers.Add(model.AllowCompletion);
            startedEvents.Add(startedTcs);

            await queue.EnqueueAsync(model, TestToken);
        }


        for (int i = 0; i < 4; i++)
            blockers[i].SetResult();

        await Task.Delay(200, TestToken);
        int beforeDecrease = work.MaxParallelObserved;
        Assert.True(beforeDecrease <= 4, $"Before decrease: expected <=4, got {beforeDecrease}");

        Assert.Equal(4, queue.QueueTasks);

        // Act: decrease limit to 2
        queue.ConcurrencyLimit = 2;
        await Task.Delay(200, TestToken);

        Assert.True(work.MaxParallelObserved <= 4,
            $"After decrease: observed spike to {work.MaxParallelObserved}");

        // Завершаем остальные
        for (int i = 4; i < 8; i++)
            blockers[i].SetResult();


        await queue.WaitForIdleAsync(cancellationToken: TestToken);

        Assert.Equal(8, work.TotalProcessed);
        Assert.Equal(0, queue.QueueTasks);
    }



    [Theory]
    [InlineData(1, 10)]
    [InlineData(5, 25)]
    [InlineData(10, 50)]
    public async Task ConcurrencyLimit_NeverExceeded_UnderLoad(int limit, int taskCount)
    {
        // Arrange
        var work = new TrackingWork();
        var queue = CreateQueue(work, concurrencyLimit: limit, maxConcurrency: limit * 2);

        var blockers = new List<TaskCompletionSource>();

        // Act: rapid enqueue
        var enqueueTasks = Enumerable.Range(0, taskCount).Select(async i =>
        {
            var model = new BlockingTaskModel(Delay: TimeSpan.FromMilliseconds(20));
            blockers.Add(model.AllowCompletion);
            await queue.EnqueueAsync(model);
        });

        await Task.WhenAll(enqueueTasks);

        await Task.Delay(300, TestToken);

        Assert.True(work.MaxParallelObserved <= limit);

        foreach (var tcs in blockers)
            tcs.SetResult();

        await queue.WaitForIdleAsync(cancellationToken: TestToken);
        Assert.Equal(taskCount, work.TotalProcessed);
    }

    [Fact]
    public async Task ConcurrencyLimitRapidChangesDoesNotBreak()
    {
        int totals = 30;
        // Arrange
        var work = new TrackingWork();
        var queue = CreateQueue(work, concurrencyLimit: 3, maxConcurrency: 6, queueCapacity: totals);

        using var cts = new CancellationTokenSource();
        var blockers = new ConcurrentQueue<TaskCompletionSource>();

        // Background enqueuer
        var enqueueTask = Task.Run(async () =>
        {
            int i = 0;
            while (!cts.Token.IsCancellationRequested && i < totals)
            {
                var model = new BlockingTaskModel(Id: $"T-{i++}");
                blockers.Enqueue(model.AllowCompletion);
                await queue.EnqueueAsync(model, cts.Token);
                await Task.Delay(20, cts.Token);
            }
        }, cts.Token);

        // Limiter changer
        var changeTask = Task.Run(async () =>
        {
            int[] limits = [2, 5, 1, 4, 3, 6, 2];
            foreach (var limit in limits)
            {
                if (cts.Token.IsCancellationRequested) break;
                queue.ConcurrencyLimit = limit;
                await Task.Delay(100, cts.Token);
            }
            // cts.Cancel(); // Stop enqueuer
        }, cts.Token);
        Task processTask = CreateProcess(totals, cts, blockers);

        await Task.WhenAll(enqueueTask, changeTask, processTask);
        await queue.WaitForIdleAsync(cancellationToken: TestToken);

        // Assert: no exceptions, all tasks processed, limit respected at peaks
        Assert.True(work.MaxParallelObserved <= 6,
            $"Max observed {work.MaxParallelObserved} exceeded max configured limit 6");

        Assert.Equal(totals, work.TotalProcessed); // All accounted for
    }

    private static Task CreateProcess(
        int totals, CancellationTokenSource cts, ConcurrentQueue<TaskCompletionSource> blockers)
    {

        // Processor: complete tasks with small delay
        return Task.Run(async () =>
        {

            int i = 0;

            try
            {
                while (!cts.Token.IsCancellationRequested || !blockers.IsEmpty)
                {
                    if (blockers.TryDequeue(out var tcs))
                    {
                        i++;
                        await Task.Delay(10);

                        tcs.TrySetResult();
                    }
                    else
                    {
                        await Task.Delay(100, cts.Token);
                        if (i >= totals)
                        {
                            return;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The helper loop was cancelled by the test token: stop quietly.
                // Any other exception propagates to WhenAll and fails the test.
            }
        }, cts.Token);
    }

    [Fact]
    public async Task ConcurrencyLimit_AboveMax_Clamps_AndNegative_Throws()
    {
        // Arrange
        var work = new TrackingWork();
        var queue = CreateQueue(work, concurrencyLimit: 2, maxConcurrency: 5);

        // Act & Assert
        queue.ConcurrencyLimit = 10; // Above max
        Assert.Equal(5, queue.ConcurrencyLimit); // Should be clamped

        // Below the minimum is an error rather than a silent clamp to 0: a queue
        // paused forever while still reporting IsEnabled == true gives the caller
        // nothing to react to.
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.ConcurrencyLimit = -1);
        Assert.Equal(5, queue.ConcurrencyLimit); // Rejected value changed nothing

        queue.ConcurrencyLimit = 3; // Valid
        Assert.Equal(3, queue.ConcurrencyLimit);
    }

    /// <summary>
    /// A stopped queue has no pool to resize, so the assignment does nothing — and
    /// says nothing, because the common caller is a shared configuration path that
    /// does not branch on the queue's state.
    /// </summary>
    /// <remarks>
    /// What it must not do is write the value and let the getter read it back. Assign
    /// 4 after shutdown, read 4, and conclude four readers are on their way. The
    /// queue keeps reporting the limit it was stopped at, which is a thing that was
    /// true.
    /// </remarks>
    [Fact]
    public async Task ConcurrencyLimit_AfterShutdown_ChangesNothing()
    {
        var work = new TrackingWork(static (_, _) => Task.CompletedTask);
        var queue = CreateQueue(work, concurrencyLimit: 2, maxConcurrency: 8);

        await queue.ShutdownAsync();

        var stoppedAt = queue.ConcurrencyLimit;

        queue.ConcurrencyLimit = 6;

        Assert.Equal(stoppedAt, queue.ConcurrencyLimit);
        Assert.False(queue.IsEnabled, "the assignment must not revive a stopped queue");
        Assert.True(queue.IsIdle());

        // Assigning zero must not fake a pause either: the queue is stopped, not
        // paused, and WaitForIdleAsync has to be able to tell the difference.
        queue.ConcurrencyLimit = 0;

        Assert.Equal(stoppedAt, queue.ConcurrencyLimit);
        await queue.WaitForIdleAsync(failIfNoProgress: true, cancellationToken: TestToken);
    }

    /// <summary>
    /// The same rule for a disposed queue, which is the other half of "not enabled"
    /// and a separate caller mistake: resizing something that no longer exists.
    /// </summary>
    [Fact]
    public async Task ConcurrencyLimit_AfterDispose_ChangesNothing()
    {
        var work = new TrackingWork(static (_, _) => Task.CompletedTask);
        var queue = CreateQueue(work, concurrencyLimit: 2, maxConcurrency: 8);

        await queue.DisposeAsync();

        // Read after the dispose, not before: dispose takes the limit to zero on its
        // own way, and the claim under test is about the assignment, not about what
        // stopping did.
        var stoppedAt = queue.ConcurrencyLimit;

        queue.ConcurrencyLimit = 6;

        Assert.Equal(stoppedAt, queue.ConcurrencyLimit);
    }

    /// <summary>
    /// A guard on the fix above, and the failure it would take to write: the early
    /// return must be conditioned on the queue's state, not unconditional. A queue
    /// that ignored every assignment would satisfy "changes nothing after shutdown"
    /// perfectly while being broken in the only case that matters.
    /// </summary>
    [Fact]
    public async Task ConcurrencyLimit_OnALiveQueue_StillApplies()
    {
        var work = new TrackingWork(static (_, _) => Task.CompletedTask);
        var queue = CreateQueue(work, concurrencyLimit: 2, maxConcurrency: 8);

        Assert.True(queue.IsEnabled);

        queue.ConcurrencyLimit = 6;
        Assert.Equal(6, queue.ConcurrencyLimit);

        // And the pool followed: work runs, which it could not do with a zero limit.
        // TrackingWork gates every item on its own completion signal, so the signal
        // has to come before the await — Enqueue only completes at the terminal status.
        var model = new BlockingTaskModel();
        var processed = queue.EnqueueAsync(model, TestToken);
        model.AllowCompletion.SetResult();

        await processed;
        await queue.WaitForIdleAsync(cancellationToken: TestToken);

        Assert.True(queue.IsIdle());
        Assert.Equal(1, work.CompletedCount);
    }


    [Fact]
    public async Task ConcurrencyLimit_UpChanges_DontLoseTasks()
    {
        // Arrange
        var completedIds = new ConcurrentBag<string>();
        var work = new TrackingWork(
            executeFunc: async (model, ct) =>
            {
                await Task.Delay(10, ct);
                if (!string.IsNullOrEmpty(model.Id))
                    completedIds.Add(model.Id);
            });

        var queue = CreateQueue(work, concurrencyLimit: 2);


        List<BlockingTaskModel> models = [];

        // Act: enqueue with interleaved limit changes
        var tasks = new List<Task>();
        for (int i = 0; i < 20; i++)
        {
            if (i == 5) queue.ConcurrencyLimit = 3;
            if (i == 10) queue.ConcurrencyLimit = 4;
            if (i == 15) queue.ConcurrencyLimit = 5;

            var model = new BlockingTaskModel(Id: $"T-{i:D3}");
            models.Add(model);
            var t = queue.EnqueueAsync(model, TestToken).AsTask();

            tasks.Add(t);
        }

        await Task.WhenAll(tasks);

        foreach (var model in models) model.Unlock();


        await queue.WaitForIdleAsync(cancellationToken: TestToken);

        // Assert: all tasks completed, no duplicates, no losses
        Assert.Equal(20, completedIds.Count);
        Assert.Equal(20, completedIds.Distinct().Count());
        Assert.All(Enumerable.Range(0, 20), i =>
            Assert.Contains($"T-{i:D3}", completedIds));
    }

    [Fact]
    public async Task ConcurrencyLimit_WithCancellation_HandlesGracefully()
    {
        // Arrange
        var work = new TrackingWork();
        var queue = CreateQueue(work, concurrencyLimit: 3);

        using var cts = new CancellationTokenSource();

        // Act: enqueue cancellable tasks
        var enqueueTasks = Enumerable.Range(0, 10).Select(i =>
        {
            var model = new BlockingTaskModel(Delay: TimeSpan.FromSeconds(20));
            model.Unlock();
            return queue.EnqueueAsync(model, cts.Token).AsTask();
        });

        await Task.WhenAll(enqueueTasks);

        await Task.Delay(100, TestToken);

        await cts.CancelAsync();

        // Change limit during cancellation
        queue.ConcurrencyLimit = 1;
        queue.ConcurrencyLimit = 5;

        // Shutdown should complete without hanging
        await queue.ShutdownAsync();

        await queue.WaitForIdleAsync(cancellationToken: TestToken);

        Assert.True(work.TotalProcessed > 0);
    }

    /// <summary>
    /// Two callers raising the limit at the same moment must not both create the same slot.
    /// </summary>
    /// <remarks>
    /// The limit change used to decide the delta under <c>_readersSync</c> and register the
    /// new readers after releasing it, so both callers read the same "readers I have" count
    /// and both spawned replacements. The overshoot is bad on its own — it exceeds
    /// <see cref="ISaWorkChannel{TInput}.MaxConcurrency"/>, which is documented as a ceiling —
    /// but with <c>MaxConcurrency = 1</c> it also puts a second reader on a channel created
    /// with <c>SingleReader = true</c>, which is a promise to <c>System.Threading.Channels</c>
    /// rather than a hint.
    /// <para>
    /// The race window is between the unlock and the registration, so the test repeats it
    /// and observes the consequence rather than the internals: both items are queued and
    /// both are gated, so a second reader shows up as two concurrent executions.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ConcurrentLimitRaises_CannotExceedMaxConcurrency()
    {
        for (var iteration = 0; iteration < 50; iteration++)
        {
            var work = new TrackingWork((_, _) => Task.CompletedTask);

            await using var queue = new SaWorkChannel<BlockingTaskModel>(
                new SaWorkQueueOptions<BlockingTaskModel>
                {
                    Processor = work,
                    ConcurrencyLimit = 0,
                    MaxConcurrency = 1,
                    QueueCapacity = 4,
                    StatusChanged = work.HandleChanges
                });

            // Both fit in the buffer, so no producer parks: the pool is paused, not full.
            var first = new BlockingTaskModel(Id: "first");
            var second = new BlockingTaskModel(Id: "second");
            await queue.EnqueueAsync(first, TestToken);
            await queue.EnqueueAsync(second, TestToken);

            // Both continuations are registered before release. Neither occupies a worker
            // while waiting for the other to reach the starting line.
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task RaiseAsync()
            {
                await start.Task.ConfigureAwait(false);
                queue.ConcurrencyLimit = 1;
            }

            try
            {
                var raised = Task.WhenAll(RaiseAsync(), RaiseAsync());
                start.SetResult();
                await raised.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
                await WaitUntilAsync(() => work.MaxParallelObserved > 0);

                // Allow a second reader, if one was spawned, to pick up the second item.
                await Task.Delay(20, TestToken);
                Assert.Equal(1, work.MaxParallelObserved);
                Assert.Equal(1, queue.ConcurrencyLimit);
            }
            finally
            {
                first.Unlock();
                second.Unlock();
            }
        }
    }

    [Fact]
    public async Task LimitDecrease_CancellationCallback_RunsOutsideThePoolLock()
    {
        var probe = new CancellationLockProbe();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;

        using var queue = new SaWorkChannel<int>(
            SaWorkQueueOptions.Create<int>(async (_, ct) =>
            {
                var wait = gate.Task.WaitAsync(ct);
                using (ct.Register(probe.OnCancel))
                {
                    Interlocked.Increment(ref entered);
                    await wait;
                }
            })
                .WithConcurrencyLimit(2)
                .WithMaxConcurrency(4)
                .WithShutdownTimeout(TimeSpan.FromSeconds(5)));

        await queue.EnqueueAsync(1, CancellationToken.None);
        await queue.EnqueueAsync(2, CancellationToken.None);
        await WaitUntilAsync(() => Volatile.Read(ref entered) == 2);

        probe.Arm(queue);
        queue.ConcurrencyLimit = 1;

        Assert.True(probe.Ran, "The reader cancellation callback did not run.");
        Assert.True(probe.OtherThreadGotIn,
            "The reader cancellation callback ran under _readersSync: another thread could not access the pool.");

        gate.TrySetResult();
        await queue.WaitForIdleAsync(cancellationToken: TestToken)
            .WaitAsync(TimeSpan.FromSeconds(30), TestToken);
    }

    [Fact]
    public async Task LimitDecrease_CancellationCallbackFault_StillCancelsEverySelectedReader()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var cancelled = 0;

        using var queue = new SaWorkChannel<int>(
            SaWorkQueueOptions.Create<int>(async (_, ct) =>
            {
                var wait = gate.Task.WaitAsync(ct);
                using (ct.Register(() => throw new InvalidOperationException("callback fault")))
                {
                    Interlocked.Increment(ref entered);
                    await wait;
                }
            })
                .WithConcurrencyLimit(2)
                .WithMaxConcurrency(4)
                .WithShutdownTimeout(TimeSpan.FromSeconds(5))
                .WithStatusCallback((_, result) =>
                {
                    var status = result.Status;
                    if (status == SaWorkStatus.Cancelled) Interlocked.Increment(ref cancelled);
                }));

        await queue.EnqueueAsync(1, CancellationToken.None);
        await queue.EnqueueAsync(2, CancellationToken.None);
        await WaitUntilAsync(() => Volatile.Read(ref entered) == 2);

        var exception = Record.Exception(() => queue.ConcurrencyLimit = 0);

        Assert.Null(exception);
        await WaitUntilAsync(() => Volatile.Read(ref cancelled) == 2 && queue.IsIdle());
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        while (!condition())
        {
            await Task.Delay(5, cts.Token);
        }
    }

    private sealed class CancellationLockProbe
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
        private SaWorkChannel<int>? _queue;
        private int _armed;
        private volatile bool _ran;
        private volatile bool _otherThreadGotIn;

        public bool Ran => _ran;
        public bool OtherThreadGotIn => _otherThreadGotIn;

        public void Arm(SaWorkChannel<int> queue)
        {
            _queue = queue;
            Volatile.Write(ref _armed, 1);
        }

        public void OnCancel()
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return;

            _ran = true;
            var queue = TestValue.Required(_queue);
            var worker = Task.Run(() => _ = queue.PoolState);
            _otherThreadGotIn = worker.Wait(Deadline);
        }
    }

}
