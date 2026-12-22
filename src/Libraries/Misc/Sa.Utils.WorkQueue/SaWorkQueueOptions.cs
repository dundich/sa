namespace Sa.Utils.WorkQueue;

/// <summary>
/// Immutable options for <see cref="SaWorkChannel{TInput}"/>.
/// </summary>
/// <remarks>
/// The <c>With*</c> methods validate eagerly and are the preferred way to build options.
/// The properties can also be set directly through an object initializer, which bypasses
/// those guards: the queue constructor re-validates everything (<c>ConcurrencyLimit</c> must
/// not be negative, <c>QueueCapacity</c> must be at least 1, <c>ShutdownTimeout</c> must be
/// positive, and the four strategy enums must be defined values) and throws
/// <see cref="ArgumentOutOfRangeException"/> before creating the channel. Either way, an invalid
/// value fails the same way.
/// </remarks>
public sealed record SaWorkQueueOptions<TInput>
{
    /// <summary>The processor that runs each accepted item.</summary>
    public required ISaWork<TInput> Processor { get; init; }

    /// <summary>Buffer capacity; <see langword="null"/> for the channel default.</summary>
    public int? QueueCapacity { get; init; }

    /// <summary>Maximum writes waiting for space per queue. Defaults to 1024. Zero forbids waiting.</summary>
    public int MaxPendingWriters { get; init; } = SaWorkQueueOptions.DefaultMaxPendingWriters;

    /// <summary>Parallel processors; <c>0</c> pauses processing; <see langword="null"/> for automatic.</summary>
    public int? ConcurrencyLimit { get; init; }

    /// <summary>Absolute maximum number of reader tasks; <c>0</c> defaults to the CPU count.</summary>
    public int? MaxConcurrency { get; init; }

    /// <summary>Whether the source is optimised for a single writer.</summary>
    public bool? SingleWriter { get; init; } = false;

    /// <summary>What an enqueue does when the buffer is full.</summary>
    public SaEnqueueStrategy EnqueueStrategy { get; init; } = SaEnqueueStrategy.Wait;

    /// <summary>How a removed reader treats its in-flight item.</summary>
    public SaReaderCancelMode ReaderCancelMode { get; init; } = SaReaderCancelMode.Hard;

    /// <summary>Which readers are cancelled first when the limit decreases.</summary>
    public SaReaderCancellationOrder ReaderCancellationOrder { get; init; } = SaReaderCancellationOrder.Lifo;

    /// <summary>Maps a processor failure to an execution strategy; unset shuts the queue down.</summary>
    public Func<TInput, Exception, SaExecutionErrorStrategy>? HandleItemFaulted { get; init; }

    /// <summary>Receives every status transition of a work item.</summary>
    public Action<TInput, SaWorkResult>? StatusChanged { get; init; }

    /// <summary>Renders an item for diagnostics.</summary>
    public Func<TInput, string>? GetItemDisplayName { get; init; }

    /// <summary>Maximum wait for readers during shutdown or disposal; defaults to 30 seconds.</summary>
    public TimeSpan? ShutdownTimeout { get; init; }

    /// <summary>Clock behind every bounded wait inside the queue.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>How producer cancellation is treated after an item is accepted.</summary>
    public SaProducerCancellationMode ProducerCancellation { get; init; } = SaProducerCancellationMode.Detached;

    /// <summary>Creates a new options instance with the specified queue capacity.</summary>
    /// <param name="capacity">Must be at least 1.</param>
    public SaWorkQueueOptions<TInput> WithQueueCapacity(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        return this with { QueueCapacity = capacity };
    }

    /// <summary>Limits waiting writes per queue. Zero forbids waiting.</summary>
    public SaWorkQueueOptions<TInput> WithMaxPendingWriters(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        return this with { MaxPendingWriters = limit };
    }

    /// <summary>Sets the concurrency limit (number of parallel processors).</summary>
    /// <param name="limit">
    /// <c>0</c> pauses all processing (no readers); otherwise must be positive.
    /// Values above <see cref="MaxConcurrency"/> are clamped to it.
    /// Use <c>null</c> (the default) for the automatic limit (processor count).
    /// </param>
    public SaWorkQueueOptions<TInput> WithConcurrencyLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 0);
        return this with { ConcurrencyLimit = limit };
    }

    /// <summary>Sets the absolute maximum number of reader tasks.</summary>
    /// <param name="limit">
    /// <c>0</c> defaults to the CPU count; otherwise must be positive. A negative value is
    /// rejected, exactly as the queue constructor rejects one: folding a sign mistake into a
    /// plausible default is how it stops being visible.
    /// </param>
    public SaWorkQueueOptions<TInput> WithMaxConcurrency(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        return this with { MaxConcurrency = limit < 1 ? Environment.ProcessorCount : limit };
    }

    /// <summary>Optimises for a single writer source.</summary>
    public SaWorkQueueOptions<TInput> WithSingleWriter(bool sw)
        => this with { SingleWriter = sw };

    /// <summary>Registers a callback for status changes of work items.</summary>
    public SaWorkQueueOptions<TInput> WithStatusCallback(Action<TInput, SaWorkResult> cb)
        => this with { StatusChanged = cb };

    /// <summary>
    /// Sets a callback that decides the error handling strategy when an item fails.
    /// When not set, every failure shuts the queue down
    /// (<see cref="SaExecutionErrorStrategy.ShutdownQueue"/>).
    /// </summary>
    public SaWorkQueueOptions<TInput> WithHandleItemFaulted(Func<TInput, Exception, SaExecutionErrorStrategy> cb)
        => this with { HandleItemFaulted = cb };

    /// <summary>Sets the order in which readers are cancelled when the concurrency limit decreases.</summary>
    public SaWorkQueueOptions<TInput> WithReaderCancellationOrder(SaReaderCancellationOrder order)
        => this with { ReaderCancellationOrder = order };

    /// <summary>
    /// Sets how readers are cancelled when the concurrency limit decreases or the queue is paused.
    /// </summary>
    /// <param name="mode">
    /// <see cref="SaReaderCancelMode.Hard"/> (default) interrupts the in-flight item immediately;
    /// <see cref="SaReaderCancelMode.Soft"/> lets the in-flight item finish before the reader exits.
    /// </param>
    /// <remarks>
    /// Force cancel and shutdown always interrupt in-flight work regardless of the mode.
    /// </remarks>
    public SaWorkQueueOptions<TInput> WithReaderCancelMode(SaReaderCancelMode mode)
        => this with { ReaderCancelMode = mode };

    /// <summary>
    /// Sets the strategy applied when the queue buffer is full.
    /// </summary>
    /// <param name="strategy">
    /// <see cref="SaEnqueueStrategy.Wait"/> (default) blocks <c>EnqueueAsync</c> until space is available;
    /// <see cref="SaEnqueueStrategy.Skip"/> drops the item and <c>EnqueueAsync</c> returns <see langword="false"/>;
    /// <see cref="SaEnqueueStrategy.Throw"/> throws <see cref="SaWorkQueueFullException"/>.
    /// A stopped or disposed queue always throws regardless of the strategy.
    /// </param>
    public SaWorkQueueOptions<TInput> WithEnqueueStrategy(SaEnqueueStrategy strategy)
        => this with { EnqueueStrategy = strategy };

    /// <summary>
    /// Sets whether an accepted item keeps observing the cancellation token its producer
    /// passed to <c>EnqueueAsync</c>.
    /// </summary>
    /// <param name="mode">
    /// <see cref="SaProducerCancellationMode.Observe"/> stores the token, so an
    /// item can be aborted after acceptance; <see cref="SaProducerCancellationMode.Detached"/>
    /// uses it only for the wait on buffer space and lets the item run to a terminal status.
    /// </param>
    public SaWorkQueueOptions<TInput> WithProducerCancellation(SaProducerCancellationMode mode)
        => this with { ProducerCancellation = mode };

    /// <summary>Sets a function to obtain a display name for each work item (e.g., for logging).</summary>
    public SaWorkQueueOptions<TInput> WithItemDisplayName(Func<TInput, string> toString)
        => this with { GetItemDisplayName = toString };

    /// <summary>Sets the maximum time to wait for readers during shutdown or disposal.</summary>
    /// <param name="timeout">Must be positive. If not set, defaults to 30 seconds.</param>
    public SaWorkQueueOptions<TInput> WithShutdownTimeout(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, QueueTimeout.Maximum);
        return this with { ShutdownTimeout = timeout };
    }

    /// <summary>Sets the clock behind every bounded wait inside the queue.</summary>
    /// <param name="timeProvider">
    /// Defaults to <see cref="System.TimeProvider.System"/>. Only tests have a reason to
    /// change it: <see cref="ShutdownTimeout"/> defaults to 30 seconds, and every timeout
    /// path — a reader that ignores cancellation, a force-cancel that never unwinds — is
    /// otherwise only reachable by sleeping through it. Point this at a controllable
    /// clock and those paths complete as soon as the test advances time.
    /// </param>
    /// <remarks>
    /// A production caller should leave this alone. It governs waits only, never the
    /// processors themselves, so a clock that jumps cannot corrupt a queue's state.
    /// </remarks>
    public SaWorkQueueOptions<TInput> WithTimeProvider(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return this with { TimeProvider = timeProvider };
    }

}

/// <summary>Factory helpers for <see cref="SaWorkQueueOptions{TInput}"/>.</summary>
public static class SaWorkQueueOptions
{
    internal const int DefaultMaxPendingWriters = 1024;

    /// <summary>Creates options from a delegate that processes a single item.</summary>
    /// <typeparam name="TInput">The item type.</typeparam>
    /// <param name="process">Async delegate that receives the item and a cancellation token.</param>
    public static SaWorkQueueOptions<TInput> Create<TInput>(Func<TInput, CancellationToken, Task> process)
    {
        ArgumentNullException.ThrowIfNull(process);
        return new() { Processor = new DelegatingWork<TInput>(process) };
    }

    /// <summary>Creates options from an <see cref="ISaWork{TInput}"/> processor.</summary>
    /// <typeparam name="TInput">The item type.</typeparam>
    /// <param name="processor">The processor.</param>
    public static SaWorkQueueOptions<TInput> Create<TInput>(ISaWork<TInput> processor)
    {
        ArgumentNullException.ThrowIfNull(processor);
        return new() { Processor = processor };
    }
}
