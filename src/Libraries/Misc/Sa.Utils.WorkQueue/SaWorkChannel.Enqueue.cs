namespace Sa.Utils.WorkQueue;

/// <summary>
/// The producing half of the queue: turning a caller's item into a channel write
/// and deciding what a refusal means.
/// </summary>
/// <remarks>
/// Every path raises the pending count with <see cref="MarkActive"/> <em>before</em>
/// attempting the write, because a refusal is not known until the write is tried.
/// The count therefore always has exactly one matching
/// <see cref="RejectEnqueue"/> or <see cref="EnqueueCoreAsync"/> on the failure
/// branch — that pairing is what keeps <see cref="SaWorkChannel{TInput}.IsIdle"/>
/// honest.
/// </remarks>
public sealed partial class SaWorkChannel<TInput>
{
    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0027", Justification = "The separate execution token is required on the longer overload.")]
    public ValueTask<bool> EnqueueAsync(TInput input, CancellationToken cancellationToken = default)
        => EnqueueCoreAsync(input, 0, 0, cancellationToken, ItemToken(cancellationToken));

    /// <inheritdoc />
    public ValueTask<bool> EnqueueAsync(TInput input, CancellationToken admissionToken, CancellationToken executionToken)
        => EnqueueCoreAsync(input, 0, 0, admissionToken, executionToken);

    /// <inheritdoc />
    public int TryEnqueueMany(ReadOnlySpan<TInput> inputs)
    {
        ThrowIfNotActive();
        if (inputs.IsEmpty) return 0;
        lock (_pendingSync) _taskCount = checked(_taskCount + inputs.Length);
        int accepted = 0;
        try
        {
            while (accepted < inputs.Length && _queue.Writer.TryWrite(new WorkItem(inputs[accepted], default)))
            {
                accepted++;
            }
            if (accepted == 0) ThrowIfNotActive();
            return accepted;
        }
        finally
        {
            MarkInactive(inputs.Length - accepted);
        }
    }

    /// <inheritdoc />
    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026", Justification = "OverloadResolutionPriority selects memory for arrays.")]
    public ValueTask<int> EnqueueManyAsync(ReadOnlyMemory<TInput> inputs, CancellationToken cancellationToken = default)
    {
        ThrowIfNotActive();
        return EnqueueMemoryAsync(inputs, cancellationToken);
    }

    private async ValueTask<int> EnqueueMemoryAsync(ReadOnlyMemory<TInput> inputs, CancellationToken token)
    {
        int accepted = 0;
        var execution = ItemToken(token);
        for (int i = 0; i < inputs.Length; i++)
        {
            if (await EnqueueCoreAsync(inputs.Span[i], accepted, i + 1, token, execution).ConfigureAwait(false))
            {
                accepted++;
            }
        }
        return accepted;
    }

    /// <inheritdoc />
    public ValueTask<int> EnqueueManyAsync(IEnumerable<TInput> inputs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ThrowIfNotActive();

        return EnqueueManyCoreAsync(inputs, cancellationToken);
    }

    /// <summary>
    /// The batch body, split out of <see cref="EnqueueManyAsync(IEnumerable{TInput}, CancellationToken)"/> so that the two
    /// entry guards run synchronously, before the first await.
    /// </summary>
    private async ValueTask<int> EnqueueManyCoreAsync(IEnumerable<TInput> inputs, CancellationToken cancellationToken)
    {
        var accepted = 0;
        var attempted = 0;

        foreach (var input in inputs)
        {
            if (await EnqueueCoreAsync(input, accepted, ++attempted, cancellationToken, ItemToken(cancellationToken)).ConfigureAwait(false))
            {
                accepted++;
            }
        }

        return accepted;
    }

    /// <inheritdoc />
    public bool TryEnqueue(TInput input)
    {
        ThrowIfNotActive();

        var item = new WorkItem(input, default);

        MarkActive();

        if (_queue.Writer.TryWrite(item))
        {
            return true;
        }

        // A full buffer is false here, whatever the strategy says — that is what the
        // name promises, and a caller reaching for it wants a bool rather than an
        // exception. So this deliberately skips RejectEnqueue's Throw branch. The
        // pending count still has to be given back, and a queue that stopped
        // underneath us is still worth reporting as stopped.
        MarkInactive();

        if (!IsEnabled)
        {
            ThrowHelper.QueueStopped();
        }

        OnStatusChanged(item.Input, SaWorkStatus.Skipped);
        return false;
    }

    /// <summary>
    /// One state machine for the channel write. A zero attempt denotes a single offer.
    /// </summary>
    /// <remarks>
    /// A producer parked here is released by three things, and only three: the
    /// buffer gaining room (a reader taking an item, or the caller raising
    /// <see cref="ConcurrencyLimit"/>), <c>Shutdown</c> completing the writer,
    /// and the caller's own token.
    /// </remarks>
    // The returned ValueTask has one consumer. Recycle the state machine after
    // consumption so sustained backpressure does not allocate a box per write.
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> EnqueueCoreAsync(TInput input, int accepted, int attempted, CancellationToken cancellationToken, CancellationToken executionToken)
    {
        ThrowIfNotActive();
        cancellationToken.ThrowIfCancellationRequested();
        var item = new WorkItem(input, executionToken);
        MarkActive();
        if (_enqueueStrategy != SaEnqueueStrategy.Wait)
        {
            if (_queue.Writer.TryWrite(item)) return true;
            if (attempted == 0) RejectEnqueue(item);
            else RejectEnqueue(item, accepted, attempted);
            return false;
        }

        if (_queue.Writer.TryWrite(item)) return true;
        if (Interlocked.Increment(ref _pendingWriters) > MaxPendingWriters)
        {
            Interlocked.Decrement(ref _pendingWriters);
            MarkInactive();
            ThrowIfNotActive();
            throw new SaWorkQueueFullException(_queueCapacity, _queue.Reader.Count, accepted, attempted, MaxPendingWriters);
        }

        try
        {
            await _queue.Writer.WriteAsync(item, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            // The item never reached the channel, so it must not stay counted.
            MarkInactive();

            // Completing the writer is how a shutdown releases a parked producer.
            // That is a stopped queue, not a broken one, and the caller can act on
            // it — so translate it instead of letting a channel exception escape.
            // The cause travels along, because "ChannelClosedException" on its own
            // says nothing about why the queue stopped.
            //
            // ChannelClosedException derives from InvalidOperationException, so the
            // second arm already covers it; IOException is kept because a channel
            // implementation may surface a transport failure that way. Both are
            // translated rather than rethrown, because the only channel here is the
            // queue's own, and its only IO-shaped failure is a completed writer.
            if (ex is IOException or InvalidOperationException)
            {
                ThrowHelper.QueueStopped(ex);
            }

            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _pendingWriters);
        }
    }

    /// <summary>
    /// Handles an item the channel refused: takes back the pending count that
    /// <see cref="MarkActive"/> raised, then reports the refusal according to the
    /// configured strategy. Does not return — it either throws or reports the item
    /// as <see cref="SaWorkStatus.Skipped"/>.
    /// </summary>
    /// <param name="item">The refused item.</param>
    /// <param name="accepted">
    /// How many items a batch had already taken, for the message
    /// <see cref="EnqueueManyAsync(IEnumerable{TInput}, CancellationToken)"/> raises. <see langword="null"/> for the
    /// single-item entry points, which name the item instead.
    /// </param>
    /// <param name="attempted">
    /// How many items a batch had tried in total. Must be passed together with
    /// <paramref name="accepted"/>.
    /// </param>
    private void RejectEnqueue(WorkItem item, int? accepted = null, int? attempted = null)
    {
        MarkInactive();

        // A full channel is only one of the two reasons the write failed. The other
        // is a shutdown that completed the writer between our state check and the
        // write; reporting "full" there would send the caller off to fix the wrong
        // thing.
        if (!IsEnabled)
        {
            ThrowHelper.QueueStopped();
        }

        if (_enqueueStrategy == SaEnqueueStrategy.Throw)
        {
            throw FullException(item, accepted, attempted);
        }

        OnStatusChanged(item.Input, SaWorkStatus.Skipped);
    }

    /// <summary>
    /// Builds the "buffer is full" exception, in the shape the caller can use: a
    /// batch reports how far it got, a single enqueue names the item that missed.
    /// </summary>
    private SaWorkQueueFullException FullException(WorkItem item, int? accepted, int? attempted)
        => attempted is null
            ? new SaWorkQueueFullException(_queueCapacity, _queue.Reader.Count, DisplayName(item.Input))
            : new SaWorkQueueFullException(_queueCapacity, _queue.Reader.Count, accepted ?? throw new InvalidOperationException("Missing accepted count."), attempted.Value);

    /// <summary>
    /// The token stored with an accepted item. In
    /// <see cref="SaProducerCancellationMode.Detached"/> mode it is deliberately
    /// <see langword="default"/>: the reader then sees a token it cannot link, skips the
    /// per-item <see cref="CancellationTokenSource"/> entirely, and the item runs to a
    /// terminal status. The producer's token still controls the channel write itself.
    /// </summary>
    private CancellationToken ItemToken(CancellationToken producerToken)
        => _producerCancellation == SaProducerCancellationMode.Observe ? producerToken : default;
}
