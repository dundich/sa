using Sa.Outbox.Exceptions;
using Sa.Outbox.IdGen;
using Sa.Outbox.Metadata;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Telemetry;
using System.Buffers;
using System.Diagnostics;

namespace Sa.Outbox.Publication;

internal sealed partial class OutboxMessagePublisher(
    TimeProvider timeProvider,
    IOutboxIdGenerator idGenerator,
    IOutboxBulkWriter bulkWriter,
    OutboxPublishSettings publishSettings,
    IOutboxMessageMetadataProvider metadataProvider,
    OutboxPublisherEnvironment? environment = null) : IOutboxMessagePublisher
{
    /// <summary>The provider name reported on the storage span; the scope key when no registry exists.</summary>
    private string ProviderName => environment?.ProviderRegistry?.Descriptor.Name ?? ScopeKey;

    /// <summary>Scope key reported when the instance has no provider registry.</summary>
    private string ScopeKey => environment?.ScopeKey ?? OutboxScope.DefaultKey;

    /// <summary>Telemetry sink of this instance; <see langword="null"/> keeps spans off.</summary>
    private OutboxTelemetry? Telemetry => environment?.Telemetry;

    /// <summary>Metric sink of this instance; <see langword="null"/> keeps the publish counter off.</summary>
    private OutboxMetrics? Metrics => environment?.Metrics;

    public async ValueTask<ulong> PublishBatchAsync<TMessage>(
        IReadOnlyCollection<TMessage> messages,
        int tenantId,
        OutboxPublishOptions options = default,
        CancellationToken cancellationToken = default)
    {
        using var timer = Metrics?.For(ScopeKey).Publish(tenantId);
        try
        {
            return await PublishBatchAsyncCore(messages, tenantId, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Metrics?.For(ScopeKey).Failure(ex, false);
            throw;
        }
    }

    private async ValueTask<ulong> PublishBatchAsyncCore<TMessage>(
        IReadOnlyCollection<TMessage> messages,
        int tenantId,
        OutboxPublishOptions options,
        CancellationToken cancellationToken)
    {
        if (messages.Count == 0) return 0;

        // Checked before anything is stored: a provider whose commands cannot observe the token
        // (StackExchange.Redis has no CancellationToken on its async API) would otherwise append
        // the whole chunk anyway and report success for a publish the caller had already cancelled.
        cancellationToken.ThrowIfCancellationRequested();

        EnsureContextSupported(options.Context);

        return await SendAsync(messages, tenantId, options, cancellationToken);
    }

    public async ValueTask<ulong> PublishAsync<TMessage>(
        TMessage message,
        int tenantId,
        OutboxPublishOptions options = default,
        CancellationToken cancellationToken = default)
    {
        using var timer = Metrics?.For(ScopeKey).Publish(tenantId);
        try
        {
            return await PublishAsyncCore(message, tenantId, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Metrics?.For(ScopeKey).Failure(ex, false);
            throw;
        }
    }

    private async ValueTask<ulong> PublishAsyncCore<TMessage>(
        TMessage message,
        int tenantId,
        OutboxPublishOptions options,
        CancellationToken cancellationToken)
    {
        // Same reason as PublishBatchAsync: Send's per-chunk check does not exist on this path.
        cancellationToken.ThrowIfCancellationRequested();

        EnsureContextSupported(options.Context);

        OutboxMessageMetadata<TMessage> typeInfo = metadataProvider.GetMetadata<TMessage>();
        var partInfo = new OutboxWriteTarget(tenantId, typeInfo.PartName);

        // Started before the items are created so the message trace id can continue this span's
        // trace: the publish span inherits the ambient (HTTP / worker) trace, and a message published
        // inside it is stored with that same trace id.
        using PublicationActivity publish = new(Telemetry?.StartPublish(typeInfo.PartName, tenantId, batchSize: 1));
        var parent = PublishParent.Capture(publish.Span ?? Activity.Current);

        // One pooled slot instead of the [message] collection the default interface method
        // allocated and re-enumerated through Send: a single publish is a common call, and the
        // array was pure overhead in front of a bulk writer that takes memory anyway.
        OutboxMessageBatchItem<TMessage>[] buffer =
            ArrayPool<OutboxMessageBatchItem<TMessage>>.Shared.Rent(1);

        try
        {
            buffer[0] = CreateItem(message, typeInfo, timeProvider.GetUtcNow(), options.TraceId, in parent);

            try
            {
                return await InsertAsync(
                    new OutboxMessageBatch<TMessage>(buffer.AsMemory(0, 1), partInfo),
                    options.Context,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                publish.Span?.SetStatus(ActivityStatusCode.Error, ex.Message);
                throw PublishFailed(ex, sent: 0, buffer, count: 1);
            }
        }
        finally
        {
            // Same reason as in Send: the rented slot must not keep the payload rooted.
            ArrayPool<OutboxMessageBatchItem<TMessage>>.Shared.Return(buffer, clearArray: true);
        }
    }

    /// <summary>
    /// Rejects a publish context before the write when the installed provider does not declare
    /// <see cref="OutboxProviderCapabilities.PublishContext"/>. The provider would reject it anyway,
    /// but its message cannot name the provider or the capability — and a provider that silently
    /// ignored the context would break the caller's transactional guarantee.
    /// </summary>
    private void EnsureContextSupported(object? context)
    {
        IOutboxProviderRegistry? providerRegistry = environment?.ProviderRegistry;
        if (context is null || providerRegistry is null) return;
        if (providerRegistry.Descriptor.Supports(OutboxProviderCapabilities.PublishContext)) return;

        throw new NotSupportedException(
            $"Outbox provider '{providerRegistry.Descriptor.Name}' does not support publish contexts. " +
            "Publish without a context, or install a provider that declares the PublishContext capability.");
    }

    private async ValueTask<ulong> SendAsync<TMessage>(
        IReadOnlyCollection<TMessage> messages,
        int tenantId,
        OutboxPublishOptions options,
        CancellationToken cancellationToken)
    {
        OutboxMessageMetadata<TMessage> typeInfo = metadataProvider.GetMetadata<TMessage>();

        DateTimeOffset now = timeProvider.GetUtcNow();
        int maxBatchSize = publishSettings.MaxBatchSize;

        // Every message of one publish call has the same tenant, part and timestamp, so one
        // immutable OutboxWriteTarget can be shared by the whole publish instead of allocating a
        // fresh record per message. The providers only read its fields.
        var partInfo = new OutboxWriteTarget(tenantId, typeInfo.PartName);

        // One span for the whole call, including every chunk below. It also provides the trace id
        // for messages the caller did not tag itself.
        using PublicationActivity publish = new(Telemetry?.StartPublish(typeInfo.PartName, tenantId, messages.Count));
        var parent = PublishParent.Capture(publish.Span ?? Activity.Current);

        var array = messages as TMessage[];
        using IEnumerator<TMessage>? enumerator = array is null ? messages.GetEnumerator() : null;

        ulong sent = 0;
        int start = 0;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();

            int len = (start + maxBatchSize < messages.Count)
                ? maxBatchSize
                : messages.Count - start;

            OutboxMessageBatchItem<TMessage>[] payloads =
                ArrayPool<OutboxMessageBatchItem<TMessage>>.Shared.Rent(len);
            Span<OutboxMessageBatchItem<TMessage>> payloadsSpan = payloads;

            try
            {
                int count = FillChunk(payloadsSpan[..len], array is null ? default : new ReadOnlySpan<TMessage>(array, start, len),
                    enumerator, typeInfo, now, options.TraceId, in parent);

                // Count can lie. Sending `len` rather than the number of items actually written
                // copied default structs (and, through the pool, the previous batch's payloads)
                // into the bulk writer.
                if (count == 0)
                    break;

                try
                {
                    sent += await InsertAsync(
                        new OutboxMessageBatch<TMessage>(payloads.AsMemory(0, count), partInfo),
                        options.Context,
                        cancellationToken);
                }
                catch (Exception ex) when (IsStorageFailure(ex))
                {
                    publish.Span?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    throw PublishFailed(ex, sent, payloads, count);
                }

                start += count;
                if (count < len)
                    break;
            }
            finally
            {
                // clearArray: the rented buffer is larger than `len` and holds payload references.
                // Without this, they stay rooted in the pool until those slots are overwritten.
                ArrayPool<OutboxMessageBatchItem<TMessage>>.Shared.Return(payloads, clearArray: true);
            }
        }
        while (start < messages.Count);

        return sent;
    }

    private int FillChunk<TMessage>(
        Span<OutboxMessageBatchItem<TMessage>> target,
        ReadOnlySpan<TMessage> source,
        IEnumerator<TMessage>? enumerator,
        OutboxMessageMetadata<TMessage> metadata,
        DateTimeOffset now,
        Guid traceId,
        in PublishParent parent)
    {
        if (enumerator is null)
        {
            for (int i = 0; i < source.Length; i++)
                target[i] = CreateItem(source[i], metadata, now, traceId, in parent);
            return source.Length;
        }

        int count = 0;
        while (count < target.Length && enumerator.MoveNext())
            target[count++] = CreateItem(enumerator.Current, metadata, now, traceId, in parent);
        return count;
    }

    // ActivityStopped listeners run synchronously inside Dispose. Their failures must not
    // change the accepted count or replace a storage exception on the way out.
    private readonly struct PublicationActivity(Activity? activity) : IDisposable
    {
        public Activity? Span { get; } = activity;

        public void Dispose()
        {
            if (Span is null) return;

            try
            {
                Span.Dispose();
            }
            catch (Exception)
            {
                // A throwing listener can interrupt Stop before it restores the ambient parent.
                if (Activity.Current == Span) Activity.Current = Span.Parent;
            }
        }
    }

    /// <summary>
    /// Writes one chunk through the provider's bulk writer, wrapped in the storage span.
    /// </summary>
    private async ValueTask<ulong> InsertAsync<TMessage>(
        OutboxMessageBatch<TMessage> batch,
        object? context,
        CancellationToken cancellationToken)
    {
        using var timing = Metrics?.For(ScopeKey).Store(batch.PartInfo, batch.Count);
        using PublicationActivity store = new(Telemetry?.StartStore(ProviderName, batch.Count));

        try
        {
            ulong inserted = await bulkWriter
                .InsertBulk(batch, context, cancellationToken)
                .ConfigureAwait(false);

            // One observation per chunk, after the provider reported what it actually wrote: a
            // multi-chunk publish that fails halfway has still stored the chunks before the failure,
            // and a single total would either lose them or overstate them.
            Metrics?.RecordPublish(ScopeKey, batch.PartInfo.Part, (long)inserted);

            return inserted;
        }
        catch (Exception ex)
        {
            Metrics?.For(ScopeKey).Failure(ex, true);
            store.Span?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Creates one batch item, resolving the trace id through
    /// <see cref="OutboxTraceIdResolver"/>.
    /// </summary>
    /// <param name="message">The message being published.</param>
    /// <param name="typeInfo">The registered metadata for <typeparamref name="TMessage"/>.</param>
    /// <param name="now">The publish timestamp; used to generate a v7 id when none is supplied.</param>
    /// <param name="explicitTraceId">
    /// A call-level trace id. A non-empty value wins over the message metadata;
    /// <see cref="Guid.Empty"/> leaves the resolver in charge.
    /// </param>
    /// <param name="parent">
    /// The W3C trace id of the publish span (or of the surrounding request) — what makes an outbox
    /// trace id equal to the OpenTelemetry one. <see cref="Guid.Empty"/> when there is no ambient
    /// W3C activity.
    /// </param>
    private OutboxMessageBatchItem<TMessage> CreateItem<TMessage>(
        TMessage message,
        OutboxMessageMetadata<TMessage> typeInfo,
        DateTimeOffset now,
        Guid explicitTraceId,
        in PublishParent parent)
    {
        Guid traceId = OutboxTraceIdResolver.Resolve(
            explicitTraceId,
            explicitTraceId == Guid.Empty ? typeInfo.GetTraceId(message) : Guid.Empty,
            parent.TraceId,
            idGenerator,
            now);

        return new(
            // A custom resolver (or a hand-written IOutboxPublishable) is typed non-nullable but can
            // still return null at runtime; the payload id column is NOT NULL, so normalise here.
            PayloadId: typeInfo.GetPayloadId(message) ?? string.Empty,
            Payload: message)
        {
            TraceId = traceId,
            ParentSpanId = traceId == parent.TraceId ? parent.SpanId : 0,
            TraceFlags = traceId == parent.TraceId ? parent.Flags : (byte)0,
        };
    }

    private readonly record struct PublishParent(Guid TraceId, long SpanId, byte Flags)
    {
        public static PublishParent Capture(Activity? activity)
        {
            if (activity is not { IdFormat: ActivityIdFormat.W3C }) return default;
            Span<byte> bytes = stackalloc byte[8];
            activity.SpanId.CopyTo(bytes);
            return new(OutboxTraceIds.ToGuid(activity.TraceId),
                System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(bytes), (byte)activity.ActivityTraceFlags);
        }
    }

    /// <summary>
    /// Distinguishes a storage failure, which is wrapped in <see cref="OutboxPublishException"/>,
    /// from a caller cancellation and from an argument / unsupported-context error, which must reach
    /// the caller unchanged: wrapping an <see cref="ArgumentException"/> from a provider would
    /// disguise a wrong publish context as a storage outage.
    /// </summary>
    /// <remarks>
    /// The test is an opt-out list, so <b>every other</b> exception — including an unexpected
    /// provider failure such as a <see cref="NullReferenceException"/> — is reported as a storage
    /// failure with the failing chunk attached. Dropping that chunk identity on an unknown exception
    /// would leave the caller unable to decide what to retry, which is worse than mislabelling an
    /// unlikely provider bug.
    /// </remarks>
    private static bool IsStorageFailure(Exception exception)
        => exception is not OperationCanceledException
            and not ArgumentException
            and not NotSupportedException;

    /// <summary>
    /// Builds the exception for the failing chunk. The items are copied into a fresh array here,
    /// before the caller's <c>finally</c> returns the pooled buffer, and only on the failure path;
    /// the exception then takes ownership of that array instead of copying it again.
    /// </summary>
    private static OutboxPublishException PublishFailed<TMessage>(
        Exception inner,
        ulong sent,
        OutboxMessageBatchItem<TMessage>[] items,
        int count)
    {
        OutboxPublishItem[] failed = new OutboxPublishItem[count];

        for (int i = 0; i < count; i++)
        {
            failed[i] = new OutboxPublishItem(items[i].PayloadId, items[i].TraceId);
        }

        return new OutboxPublishException(
            OutboxPublishException.Describe(failed.Length, sent),
            sent,
            failed,
            inner);
    }
}
