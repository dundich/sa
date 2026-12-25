using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sa.Classes;
using Sa.Outbox.Delivery;
using Sa.Outbox.Redis.Commands;
using Sa.Outbox.Redis.Configuration;
using Sa.Outbox.Redis.Poison;
using Sa.Outbox.Serialization;
using Sa.Outbox.Telemetry;
using StackExchange.Redis;
using System.Text.Json;

namespace Sa.Outbox.Redis.Services;

/// <summary>
/// Fills the delivery buffer with the next batch of a consumer group: first stale pending entries
/// that another worker left behind, then new entries.
/// </summary>
/// <remarks>
/// The provider keeps no retry bookkeeping of its own — the stream and its pending entries list
/// (PEL) are the whole state:
/// <list type="number">
/// <item><c>XAUTOCLAIM</c> walks the PEL page by page (<c>NextStartId</c>) and claims entries idle
/// for at least <see cref="RedisOutboxConsumeSettings.PendingClaimIdle"/>;</item>
/// <item><c>XPENDING</c> supplies the delivery counter of the claimed ids; an entry delivered more
/// than <see cref="RedisOutboxConsumeSettings.MaxDeliveryAttempts"/> times is handed to
/// <see cref="Sa.Outbox.Redis.Poison.IRedisOutboxPoisonHandler"/> and acknowledged instead of being delivered
/// again;</item>
/// <item><c>XREADGROUP &gt;</c> fills the rest of the batch with entries no group member has read
/// yet.</item>
/// </list>
/// </remarks>
internal sealed partial class RentDeliveryCommand(
    IDatabase database,
    RedisOutboxSettings settings,
    RedisOutboxGroupRegistry groups,
    IRedisOutboxPoisonHandler poisonHandler,
    IOutboxContextFactory contextFactory,
    IOutboxMessageSerializer serializer,
    RedisRentDiagnostics diagnostics)
{
    /// <summary>How many PEL entries one <c>XAUTOCLAIM</c> page may inspect.</summary>
    private const int AutoClaimPageSize = 100;

    private readonly ILogger _logger = diagnostics.Logger ?? NullLogger<RentDeliveryCommand>.Instance;

    public async Task<int> ExecuteFillAsync<TMessage>(
        Memory<IOutboxContextOperations<TMessage>> writeBuffer,
        TimeSpan lockDuration,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        int batchSize = writeBuffer.Length;

        cancellationToken.ThrowIfCancellationRequested();
        if (batchSize == 0)
            return 0;

        RedisKey streamKey = settings.KeySettings.StreamKey(filter.TenantId, filter.Part, filter.PayloadType);

        for (int attempt = 0; ; attempt++)
        {
            await groups.EnsureAsync(streamKey, filter.ConsumerGroupId, filter.FromDate, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await RentAsync(writeBuffer, streamKey, filter, cancellationToken).ConfigureAwait(false);
            }
            catch (RedisServerException ex) when (ex.Message.StartsWith("NOGROUP ", StringComparison.Ordinal))
            {
                // A restart, stream eviction or XGROUP DESTROY invalidated the cached group.
                // Discard any partial page from the previous group before retrying.
                groups.Forget(streamKey, filter.ConsumerGroupId);
                cancellationToken.ThrowIfCancellationRequested();
                if (attempt != 0) throw;
            }
        }
    }

    private async Task<int> RentAsync<TMessage>(Memory<IOutboxContextOperations<TMessage>> writeBuffer,
        RedisKey streamKey, OutboxMessageFilter filter, CancellationToken cancellationToken)
    {
        int batchSize = writeBuffer.Length;
        // One consumer name per delivery call: ExtendDelivery then addresses exactly this call's
        // pending entries, and a later call never confuses its own entries with them.
        string consumer = RedisOutboxGroupRegistry.ConsumerName(filter.TransactId);

        List<StreamEntry> entries = new(batchSize);
        List<int> attempts = new(batchSize);

        long started = diagnostics.Clock.GetTimestamp();
        var poison = await ClaimStaleAsync(streamKey, consumer, batchSize, entries, attempts, filter, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        // Do not spend a fresh entry's first attempt if the handler cancels this rent.
        if (poison is not null)
            await HandlePoisonWithRenewalAsync(streamKey, poison, filter, cancellationToken).ConfigureAwait(false);

        if (entries.Count < batchSize)
        {
            StreamEntry[] read = await database
                .StreamReadGroupAsync(streamKey, filter.ConsumerGroupId, consumer, ">", batchSize - entries.Count)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            foreach (StreamEntry entry in read)
            {
                entries.Add(entry);
                attempts.Add(0);
            }
        }

        if (entries.Count == 0) return 0;

        int written = Materialize(writeBuffer, entries, attempts, filter, out var invalid, cancellationToken);
        if (invalid is not null)
            await HandlePoisonWithRenewalAsync(streamKey, invalid, filter, cancellationToken).ConfigureAwait(false);

        // A slow serializer or context factory can outlive the lease even for a clean batch.
        if (poison is null && invalid is null && diagnostics.Clock.GetElapsedTime(started) < RenewalPeriod)
            return written;

        return await OwnedEntries.RefreshOwnedAsync(database, streamKey, filter, writeBuffer[..written], cancellationToken)
            .ConfigureAwait(false);
    }

    private int Materialize<TMessage>(Memory<IOutboxContextOperations<TMessage>> buffer,
        List<StreamEntry> entries, List<int> attempts, OutboxMessageFilter filter,
        out List<(RedisValue Id, RedisOutboxPoisonMessage Message)>? invalid, CancellationToken ct)
    {
        invalid = null;
        int written = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            OutboxDeliveryMessage<TMessage> message;
            try
            {
                message = CreateDeliveryMessage<TMessage>(entries[i], attempts[i], filter);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException)
            {
                (invalid ??= []).Add((entries[i].Id, RedisOutboxPoisonMessageFactory.FromEntry(entries[i], filter, attempts[i] + 1,
                    DeliveryStatusCode.Error, ex.Message, ex)));
                continue;
            }

            // A factory or infrastructure failure applies to the operation, not the payload.
            buffer.Span[written++] = contextFactory.Create(message);
        }
        ct.ThrowIfCancellationRequested();
        return written;
    }

    private TimeSpan RenewalPeriod => TimeSpan.FromMilliseconds(
        Math.Clamp(settings.ConsumeSettings.PendingClaimIdle.Ticks / TimeSpan.TicksPerMillisecond / 3, 1, int.MaxValue));

    private async Task HandlePoisonWithRenewalAsync(RedisKey stream,
        List<(RedisValue Id, RedisOutboxPoisonMessage Message)> invalid, OutboxMessageFilter filter, CancellationToken ct)
    {
        // The core renewer starts only after rent returns.
        await using (LockRenewer.KeepLocked(RenewalPeriod,
            token => OwnedEntries.RenewAsync(database, stream, filter, token), cancellationToken: ct))
        {
            await HandlePoisonAsync(stream, invalid, filter, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Claims pending entries idle for at least <see cref="RedisOutboxConsumeSettings.PendingClaimIdle"/>,
    /// dead-letters those that exceeded the delivery limit and keeps the rest.
    /// </summary>
    private async Task<List<(RedisValue Id, RedisOutboxPoisonMessage Message)>?> ClaimStaleAsync(
        RedisKey streamKey,
        string consumer,
        int batchSize,
        List<StreamEntry> entries,
        List<int> attempts,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        // StackExchange.Redis has no CancellationToken on these commands, so the token is checked
        // between every awaited Redis call. A command already in flight cannot be interrupted, but
        // no further XAUTOCLAIM/XPENDING/XREADGROUP runs and no contexts are materialized after the
        // shutdown request is observed.
        cancellationToken.ThrowIfCancellationRequested();
        List<StreamEntry> claimed = await CollectClaimedAsync(
            streamKey, consumer, batchSize, filter, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (claimed.Count == 0)
            return null;

        // XAUTOCLAIM hands back the entry body but not its delivery counter, so ask XPENDING once
        // for this call's pending entries. The consumer name is unique to this call.
        Dictionary<string, int> deliveryCounts = await LoadDeliveryCountsAsync(
            streamKey, consumer, claimed, filter, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        int maxAttempts = settings.ConsumeSettings.MaxDeliveryAttempts;
        var poison = SplitByDeliveryLimit(claimed, deliveryCounts, maxAttempts, entries, attempts, filter);

        return poison.Count == 0 ? null : poison;
    }

    /// <summary>Pages through <c>XAUTOCLAIM</c> until the batch is full or the PEL is exhausted.</summary>
    private async Task<List<StreamEntry>> CollectClaimedAsync(
        RedisKey streamKey,
        string consumer,
        int batchSize,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        List<StreamEntry> claimed = new(batchSize);

        RedisValue cursor = "0-0";
        long minIdle = settings.ConsumeSettings.PendingClaimIdle.Ticks / TimeSpan.TicksPerMillisecond;

        while (claimed.Count < batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(batchSize - claimed.Count, AutoClaimPageSize);

            StreamAutoClaimResult page = await database
                .StreamAutoClaimAsync(
                    streamKey,
                    filter.ConsumerGroupId,
                    consumer,
                    minIdle,
                    cursor,
                    count)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (page.IsNull)
                break;

            foreach (StreamEntry entry in page.ClaimedEntries)
            {
                if (claimed.Count == batchSize)
                    break;

                claimed.Add(entry);
            }

            // NextStartId is "0-0" after the whole PEL has been scanned; otherwise it is where the
            // next XAUTOCLAIM must continue.
            if (page.NextStartId == cursor && page.ClaimedEntries.Length == 0)
                break;

            cursor = page.NextStartId;

            if (cursor == "0-0")
                break;
        }

        return claimed;
    }

    /// <summary>Reads the delivery counter of every claimed entry in one <c>XPENDING</c> call.</summary>
    private async Task<Dictionary<string, int>> LoadDeliveryCountsAsync(
        RedisKey streamKey,
        string consumer,
        List<StreamEntry> claimed,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StreamPendingMessageInfo[] pending = await database
            .StreamPendingMessagesAsync(
                streamKey,
                filter.ConsumerGroupId,
                claimed.Count,
                consumer,
                minId: null,
                maxId: null)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        Dictionary<string, int> deliveryCounts = new(pending.Length, StringComparer.Ordinal);
        foreach (StreamPendingMessageInfo info in pending)
            deliveryCounts[info.MessageId.ToString()] = info.DeliveryCount;

        return deliveryCounts;
    }

    /// <summary>
    /// Keeps the entries still under the delivery limit and returns the ones that exceeded it.
    /// </summary>
    private static List<(RedisValue Id, RedisOutboxPoisonMessage Message)> SplitByDeliveryLimit(
        List<StreamEntry> claimed,
        Dictionary<string, int> deliveryCounts,
        int maxAttempts,
        List<StreamEntry> entries,
        List<int> attempts,
        OutboxMessageFilter filter)
    {
        List<(RedisValue Id, RedisOutboxPoisonMessage Message)> poison = [];

        foreach (StreamEntry entry in claimed)
        {
            // A concurrent claim can remove an entry from this consumer's PEL.
            if (!deliveryCounts.TryGetValue(entry.Id.ToString(), out int deliveryCount)) continue;

            if (deliveryCount > maxAttempts)
            {
                poison.Add((entry.Id, RedisOutboxPoisonMessageFactory.FromEntry(entry, filter, deliveryCount,
                    DeliveryStatusCode.MaximumAttemptsError,
                    $"Pending delivery count {deliveryCount} exceeded MaxDeliveryAttempts {maxAttempts}.")));
                continue;
            }

            // Attempt is zero-based for the pipeline: the first delivery (delivery count 1) is
            // attempt 0, exactly as before.
            entries.Add(entry);
            attempts.Add(deliveryCount - 1);
        }

        return poison;
    }

    /// <summary>
    /// Hands malformed and over-limit entries to the poison handler and acknowledges the ones it accepted.
    /// A refused entry is left pending so it is claimed and handled again.
    /// </summary>
    private async Task HandlePoisonAsync(
        RedisKey streamKey,
        List<(RedisValue Id, RedisOutboxPoisonMessage Message)> poison,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        List<OwnedEntries.Outcome> acknowledged = new(poison.Count);

        foreach (var (id, message) in poison)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await poisonHandler.HandleAsync(message, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The handler refused it (or failed): leave the entry pending so it is claimed and
                // handled again instead of acknowledging work that was not persisted.
                LogPoisonHandlerFailed(_logger, message.PayloadType, message.PayloadId, ex);
                continue;
            }

            acknowledged.Add(new(id, true));
        }

        if (acknowledged.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int confirmed = await OwnedEntries.FinishAsync(database, streamKey, filter, acknowledged, cancellationToken)
                .ConfigureAwait(false);

            // Other workers may have acknowledged some IDs while the handler was running.
            // These rows bypass DeliveryTenant, so report only the transitions confirmed here.
            if (confirmed > 0)
            {
                diagnostics.Metrics.RecordDead(filter.ConsumerGroupId, confirmed);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private OutboxDeliveryMessage<TMessage> CreateDeliveryMessage<TMessage>(
        StreamEntry entry,
        int attempt,
        OutboxMessageFilter filter)
    {
        string payloadId = (string?)entry[RedisOutboxFields.PayloadId] ?? string.Empty;
        if (!entry[RedisOutboxFields.CreatedAt].TryParse(out long createdAt)
            || createdAt is < -62135596800000L or > 253402300799999L)
        {
            throw new InvalidDataException("Invalid Redis Outbox creation timestamp.");
        }

        // A stream entry written by an older version has no trace field. The core publisher always
        // stamps a non-empty id, so Guid.Empty here means exactly that: the entry predates the field.
        Guid traceId = RedisStreamEntry.GetTraceId(entry);

        TMessage payload = OutboxPayloadCodec.Deserialize<TMessage>(serializer, (byte[]?)entry[RedisOutboxFields.Payload] ?? [])
            ?? throw new InvalidDataException(
                $"The Redis Outbox entry '{entry.Id}' of type '{typeof(TMessage).FullName}' deserialized to null.");

        var partInfo = new OutboxPartInfo(
            filter.TenantId,
            filter.Part,
            DateTimeOffset.FromUnixTimeMilliseconds(createdAt));

        var deliveryInfo = new OutboxTaskDeliveryInfo(
            TaskId: ToTaskId(entry.Id),
            DeliveryId: attempt,
            Attempt: attempt,
            LastErrorId: 0,
            Status: default,
            PartInfo: new OutboxPartInfo(filter.TenantId, filter.ConsumerGroupId, filter.NowDate));

        // The stream id is the provider's rent identity. It used to be packed into the Guid
        // OutboxId and unpacked on finish; now it travels in the explicit token, so the public id
        // and the rent identity are separate concerns.
        OutboxRentToken rentToken = RedisStreamId.ParseRentToken(entry.Id);

        return new OutboxDeliveryMessage<TMessage>(
            OutboxId: RedisStreamId.ToOutboxId(entry.Id),
            PayloadId: payloadId,
            Payload: payload,
            PartInfo: partInfo,
            DeliveryInfo: deliveryInfo,
            RentToken: rentToken)
        {
            TraceId = traceId,
            ParentSpanId = entry[RedisOutboxFields.SpanId].TryParse(out long span) ? span : 0,
            TraceFlags = entry[RedisOutboxFields.TraceFlags].TryParse(out int flags) && flags is >= 0 and <= 255
                ? (byte)flags : (byte)0,
        };
    }

    /// <summary>
    /// A monotonic <c>TaskId</c> derived from the stream id: milliseconds scaled by 10^6 plus the
    /// sequence. The pipeline treats it as an opaque identifier of the message.
    /// </summary>
    private static long ToTaskId(RedisValue streamId)
        => RedisStreamId.TryParse(streamId, out ulong milliseconds, out ulong sequence)
            ? (long)(milliseconds * 1_000_000 + (sequence % 1_000_000))
            : 0;

    [LoggerMessage(
        EventId = 8202,
        Level = LogLevel.Error,
        Message = "Redis Outbox poison handler failed for {PayloadType}/{PayloadId}; the entry is left pending and will be claimed again.")]
    static partial void LogPoisonHandlerFailed(ILogger logger, string payloadType, string payloadId, Exception exception);
}

internal sealed record RedisRentDiagnostics(
    OutboxProviderMetrics Metrics,
    TimeProvider Clock,
    ILogger<RentDeliveryCommand>? Logger);
