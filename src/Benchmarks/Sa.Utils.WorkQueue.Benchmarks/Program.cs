using Sa.Utils.WorkQueue;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Sa.Utils.WorkQueue.Benchmarks;

/// <summary>
/// A small, dependency-free harness for the queue's hot paths.
/// </summary>
/// <remarks>
/// Allocations are read with <see cref="GC.GetTotalAllocatedBytes(bool)"/> because
/// reader loops run on thread-pool threads: per-thread accounting would miss nearly
/// all of the queue's own work. Every scenario is warmed up once and then measured
/// over several batches; the reported B/op is process-wide allocation per item,
/// which is the number that moves Gen0 traffic.
/// </remarks>
internal static class Program
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    private static async Task Main(string[] args)
    {
        if (args.Contains("--stress", StringComparer.Ordinal))
        {
            await RunStressAsync().WaitAsync(TimeSpan.FromMinutes(2));
            return;
        }

        Console.WriteLine($"Runtime : {RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"GC      : server={GCSettings.IsServerGC}, latency={GCSettings.LatencyMode}");
        Console.WriteLine($"Cores   : {Environment.ProcessorCount}");
        Console.WriteLine();

        Console.WriteLine($"{"scenario",-34} {"ops",12} {"ms",10} {"ops/s",14} {"B/op",12}");
        Console.WriteLine(new string('-', 86));

        var reference = new RefPayload(1);
        var value = new StructPayload(1);

        await CompareResults(reference, callerToken: false, timeout: null);
        await CompareResults(reference, callerToken: true, timeout: null);
        await CompareResults(reference, callerToken: true, timeout: TimeSpan.FromSeconds(30));
        if (args.Contains("--results", StringComparer.Ordinal)) return;

        await RunEnqueue("enqueue/sync/ref c1", reference, new SyncProcessor<RefPayload>(),
            opsPerBatch: 100_000, batches: 5, concurrency: 1);
        await RunEnqueue("enqueue/sync/ref c4", reference, new SyncProcessor<RefPayload>(),
            opsPerBatch: 100_000, batches: 5, concurrency: 4);
        await RunEnqueue("enqueue/await/ref c1", reference, new YieldingProcessor<RefPayload>(),
            opsPerBatch: 20_000, batches: 5, concurrency: 1);
        await RunEnqueue("enqueue/sync/struct c1", value, new SyncProcessor<StructPayload>(),
            opsPerBatch: 100_000, batches: 5, concurrency: 1);
        await RunEnqueue("enqueue/sync/ref+token c1", reference, new SyncProcessor<RefPayload>(),
            opsPerBatch: 50_000, batches: 5, concurrency: 1, callerToken: true);
        await RunEnqueue("enqueue/sync/ref+token detached c1", reference, new SyncProcessor<RefPayload>(),
            opsPerBatch: 50_000, batches: 5, concurrency: 1, callerToken: true, detached: true);
        await RunEnqueue("enqueue/sync/ref+status c1", reference, new SyncProcessor<RefPayload>(),
            opsPerBatch: 100_000, batches: 5, concurrency: 1, observe: true);
        await RunEnqueueConcurrent("enqueue/sync/ref p4c1", reference, new SyncProcessor<RefPayload>(),
            producers: 4, opsPerProducer: 50_000, batches: 5, concurrency: 1);
        await RunEnqueueConcurrent("enqueue/sync/ref p4c4", reference, new SyncProcessor<RefPayload>(),
            producers: 4, opsPerProducer: 50_000, batches: 5, concurrency: 4);

        await RunDrain("drain/no-observer", observe: false, items: 20_000, batches: 5);
        await RunDrain("drain/observer", observe: true, items: 20_000, batches: 5);

        await MeasureProducerAllocations(512, report: false);
        await MeasureProducerAllocations(20_000, report: true);
    }

    private static async Task RunStressAsync()
    {
        ThreadPool.GetMinThreads(out _, out int minIo);
        ThreadPool.GetMaxThreads(out _, out int maxIo);
        if (!ThreadPool.SetMinThreads(1, minIo) || !ThreadPool.SetMaxThreads(2, maxIo))
            throw new InvalidOperationException("Cannot limit worker threads.");
        const int rounds = 200;
        const int items = 128;
        int processed = 0;
        var options = SaWorkQueueOptions.Create<int>(async (_, _) =>
        {
            await Task.Yield();
            Interlocked.Increment(ref processed);
        }).WithMaxConcurrency(8).WithConcurrencyLimit(0).WithQueueCapacity(items)
            .WithReaderCancelMode(SaReaderCancelMode.Soft);
        await using var queue = new SaWorkChannel<int>(options);
        long before = GC.GetTotalAllocatedBytes(true);
        var timer = Stopwatch.StartNew();
        for (int round = 0; round < rounds; round++)
        {
            for (int i = 0; i < items; i++)
                if (!queue.TryEnqueue(i)) throw new InvalidOperationException("Unexpected full buffer.");
            queue.ConcurrencyLimit = 8;
            queue.ConcurrencyLimit = 0;
            queue.ConcurrencyLimit = 8;
            await queue.WaitForIdleAsync(failIfNoProgress: true).WaitAsync(TimeSpan.FromSeconds(5));
            queue.ConcurrencyLimit = 0;
            if (processed != (round + 1) * items) throw new InvalidOperationException("Lost work.");
        }
        long bytes = GC.GetTotalAllocatedBytes(true) - before;
        Console.WriteLine($"Resume: {processed} items, {rounds} rounds, {timer.ElapsedMilliseconds} ms, {bytes / rounds} B/round");
        for (int i = 0; i < rounds; i++)
        {
            await using var q = new SaWorkChannel<int>(options);
            q.ConcurrencyLimit = 8;
            var write = Task.Run(() =>
            {
                try { q.TryEnqueue(1); }
                catch (InvalidOperationException) when (!q.IsEnabled) { }
            });
            await Task.WhenAll(write, Task.Run(q.ShutdownAsync), Task.Run(async () => await q.DisposeAsync()))
                .WaitAsync(TimeSpan.FromSeconds(5));
            if (q.IsEnabled) throw new InvalidOperationException("Queue still enabled.");
        }
        Console.WriteLine($"Concurrent write/shutdown/dispose: {rounds} rounds passed");
    }

    // Only the producer thread is measured here. No await inside either sampling interval.
    private static async Task MeasureProducerAllocations(int count, bool report)
    {
        var item = new RefPayload(1);
        var options = SaWorkQueueOptions.Create<RefPayload>(new SyncProcessor<RefPayload>())
            .WithMaxConcurrency(1).WithQueueCapacity(1);
        await using var queue = new SaWorkChannel<RefPayload>(options);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < count; i++)
        {
            if (!queue.TryEnqueue(item)) throw new InvalidOperationException();
            while (!queue.IsIdle()) Thread.SpinWait(15);
        }

        long isolated = GC.GetAllocatedBytesForCurrentThread() - before;

        await using var paused = new SaWorkChannel<RefPayload>(options.WithConcurrencyLimit(0).WithMaxPendingWriters(count));
        var pending = new ValueTask<bool>[count];
        if (!paused.TryEnqueue(item)) throw new InvalidOperationException();
        before = GC.GetAllocatedBytesForCurrentThread();
#pragma warning disable CA2012 // Keep all writes pending during measurement, then await each exactly once below.
        for (int i = 0; i < count; i++) pending[i] = paused.EnqueueAsync(item);
#pragma warning restore CA2012
        long blocked = GC.GetAllocatedBytesForCurrentThread() - before;

        paused.ConcurrencyLimit = 1;
        foreach (var write in pending) await write;
        await paused.WaitForIdleAsync();
        if (report)
        {
            Console.WriteLine(FormattableString.Invariant($"Producer only, isolated TryEnqueue: {(double)isolated / count:F1} B/op"));
            Console.WriteLine(FormattableString.Invariant($"Producer only, blocked EnqueueAsync: {(double)blocked / count:F1} B/op"));
        }
    }

    private static async Task CompareResults(RefPayload input, bool callerToken, TimeSpan? timeout)
    {
        const int count = 1024;
        const int batches = 50;
        using var caller = callerToken ? new CancellationTokenSource() : null;
        var token = caller?.Token ?? default;
        var suffix = timeout.HasValue ? "+token+timeout" : callerToken ? "+token" : "";
        if (!timeout.HasValue)
        {
            await RunEnqueue("enqueue" + suffix, input, new SyncProcessor<RefPayload>(), count, batches, 1,
                callerToken: callerToken);
        }

        // Reuse storage and a cached result so neither Task.WhenAll nor the handler
        // adds an allocation per request. Keep the same batch size as the baseline.
        var tasks = new Task<int>[count];
        await using var queue = new SaWorkChannel<RefPayload, int>(static (_, _) => Task.FromResult(1),
            new() { QueueCapacity = count, MaxConcurrency = 1 });

        async Task BatchAsync()
        {
            for (int i = 0; i < count; i++)
            {
                tasks[i] = queue.ExecuteAsync(input, timeout, token);
            }
            foreach (var task in tasks) await task;
            await queue.WaitForIdleAsync(cancellationToken: token);
        }

        await MeasureAsync("result" + suffix, BatchAsync);
        var inputs = Enumerable.Repeat(input, count).ToArray();
        await MeasureAsync("batch" + suffix, async () =>
        {
            await queue.ExecuteManyAsync(inputs, timeout, token);
            await queue.WaitForIdleAsync(cancellationToken: token);
        });

        static async Task MeasureAsync(string name, Func<Task> run)
        {
            await run();
            Collect();
            long before = GC.GetTotalAllocatedBytes(precise: true);
            var stopwatch = Stopwatch.StartNew();
            for (int i = 0; i < batches; i++) await run();
            stopwatch.Stop();
            Report(name, count * batches, stopwatch.Elapsed, GC.GetTotalAllocatedBytes(precise: true) - before);
        }
    }

    private static async Task RunEnqueue<T>(
        string name,
        T payload,
        ISaWork<T> processor,
        int opsPerBatch,
        int batches,
        int concurrency,
        bool observe = false,
        bool callerToken = false,
        bool detached = false)
    {
        using var callerCts = callerToken ? new CancellationTokenSource() : null;
        var token = callerCts?.Token ?? CancellationToken.None;

        var options = SaWorkQueueOptions.Create<T>(processor)
            .WithQueueCapacity(1024)
            .WithMaxConcurrency(concurrency)
            .WithConcurrencyLimit(concurrency)
            .WithShutdownTimeout(TimeSpan.FromSeconds(30));

        if (observe)
        {
            options = options.WithStatusCallback(static (_, _) => { });
        }

        if (!detached)
        {
            options = options.WithProducerCancellation(SaProducerCancellationMode.Observe);
        }

        using var queue = new SaWorkChannel<T>(options);

        // Warm up JIT, reader loops and the channel's slow paths. The result is not
        // measured; only steady state is.
        await RunBatch(queue, payload, opsPerBatch, token);

        Collect();

        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var stopwatch = Stopwatch.StartNew();

        for (var i = 0; i < batches; i++)
        {
            await RunBatch(queue, payload, opsPerBatch, token);
        }

        stopwatch.Stop();
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

        Report(name, (long)opsPerBatch * batches, stopwatch.Elapsed, allocated);
    }

    private static async Task RunBatch<T>(SaWorkChannel<T> queue, T payload, int count, CancellationToken token)
    {
        for (var i = 0; i < count; i++)
        {
            await queue.EnqueueAsync(payload, token);
        }

        await queue.WaitForIdleAsync(cancellationToken: token);
    }

    /// <summary>
    /// Several producers pushing at once. This is the shape where a global lock on
    /// the pending count would serialize, so it is the only scenario that can tell
    /// a lock-free counter from a locked one.
    /// </summary>
    private static async Task RunEnqueueConcurrent<T>(
        string name,
        T payload,
        ISaWork<T> processor,
        int producers,
        int opsPerProducer,
        int batches,
        int concurrency)
    {
        var options = SaWorkQueueOptions.Create<T>(processor)
            .WithQueueCapacity(1024)
            .WithMaxConcurrency(concurrency)
            .WithConcurrencyLimit(concurrency)
            .WithShutdownTimeout(TimeSpan.FromSeconds(30));

        using var queue = new SaWorkChannel<T>(options);

        var producersArray = Enumerable.Range(0, producers)
            .Select(_ => Produce(queue, payload, opsPerProducer))
            .ToArray();

        await Task.WhenAll(producersArray);
        await queue.WaitForIdleAsync();

        Collect();

        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var stopwatch = Stopwatch.StartNew();

        for (var i = 0; i < batches; i++)
        {
            producersArray = Enumerable.Range(0, producers)
                .Select(_ => Produce(queue, payload, opsPerProducer))
                .ToArray();

            await Task.WhenAll(producersArray);
            await queue.WaitForIdleAsync();
        }

        stopwatch.Stop();
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

        Report(name, (long)opsPerProducer * producers * batches, stopwatch.Elapsed, allocated);
    }

    private static async Task Produce<T>(SaWorkChannel<T> queue, T payload, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await queue.EnqueueAsync(payload, CancellationToken.None);
        }
    }

    private static async Task RunDrain(string name, bool observe, int items, int batches)
    {
        // Warm up the shutdown/drain path once.
        await CreateAndDrain(observe, items);
        Collect();

        var allocated = 0L;
        var elapsed = TimeSpan.Zero;

        for (var i = 0; i < batches; i++)
        {
            using var queue = await CreatePausedQueue(observe, items);

            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var stopwatch = Stopwatch.StartNew();

            await queue.ShutdownAsync();

            stopwatch.Stop();
            allocated += GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
            elapsed += stopwatch.Elapsed;
        }

        Report(name, (long)items * batches, elapsed, allocated);
    }

    private static async Task CreateAndDrain(bool observe, int items)
    {
        using var queue = await CreatePausedQueue(observe, items);
        await queue.ShutdownAsync();
    }

    /// <summary>
    /// A paused queue with a full buffer: no reader exists, so shutdown can only
    /// drop what is inside it. That isolates <c>DrainAndResetIdle</c> from any
    /// processing work.
    /// </summary>
    private static async Task<SaWorkChannel<int>> CreatePausedQueue(bool observe, int items)
    {
        var options = SaWorkQueueOptions.Create<int>(static (_, _) => Task.CompletedTask)
            .WithConcurrencyLimit(0)
            .WithQueueCapacity(items)
            .WithEnqueueStrategy(SaEnqueueStrategy.Skip);

        if (observe)
        {
            options = options.WithStatusCallback(static (_, _) => { });
        }

        var queue = new SaWorkChannel<int>(options);

        for (var i = 0; i < items; i++)
        {
            await queue.EnqueueAsync(i, CancellationToken.None);
        }

        return queue;
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static void Report(string name, long operations, TimeSpan elapsed, long allocated)
    {
        var ms = elapsed.TotalMilliseconds;
        var opsPerSecond = operations / elapsed.TotalSeconds;
        var bytesPerOp = (double)allocated / operations;

        Console.WriteLine(
            $"{name,-34} {operations.ToString("N0", Culture),12} {ms.ToString("N1", Culture),10} " +
            $"{opsPerSecond.ToString("N0", Culture),14} {bytesPerOp.ToString("N1", Culture),12}");
    }

    private sealed record RefPayload(int Id);

    private readonly record struct StructPayload(int Id);

    private sealed class SyncProcessor<T> : ISaWork<T>
    {
        public Task ExecuteAsync(T input, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// Forces the reader to suspend, so the per-item async state machines are
    /// actually allocated. A synchronous processor hides that cost.
    /// </summary>
    private sealed class YieldingProcessor<T> : ISaWork<T>
    {
        public async Task ExecuteAsync(T input, CancellationToken cancellationToken)
            => await Task.Yield();
    }
}
