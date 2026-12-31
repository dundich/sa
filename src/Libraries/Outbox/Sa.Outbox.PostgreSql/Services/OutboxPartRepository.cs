using Sa.Extensions;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Partitional.PostgreSql;
using System.Globalization;

namespace Sa.Outbox.PostgreSql.Services;

internal sealed class OutboxPartRepository(
    IPartitionManager partManager,
    PgOutboxSettings settings) : IOutboxPartRepository
{
    /// <summary>What the two partition key values of a message-table leaf are, for error messages.</summary>
    private const string MessageKey = "tenant id, message part";

    /// <summary>What the two partition key values of a task/delivery leaf are, for error messages.</summary>
    private const string ConsumerGroupKey = "tenant id, consumer group";

    public Task<int> EnsureMsgPartsAsync(IEnumerable<OutboxPartInfo> outboxParts, CancellationToken cancellationToken)
        => EnsurePartsAsync(settings.TableSettings.Message.TableName, settings.Partitions.Message.Period, MessageKey, outboxParts, cancellationToken);

    public Task<int> EnsureTaskPartsAsync(IEnumerable<OutboxPartInfo> outboxParts, CancellationToken cancellationToken)
        => EnsurePartsAsync(settings.TableSettings.TaskQueue.TableName, settings.Partitions.TaskQueue.Period, ConsumerGroupKey, outboxParts, cancellationToken);

    public Task<int> EnsureDeliveryPartsAsync(IEnumerable<OutboxPartInfo> outboxParts, CancellationToken cancellationToken)
        => EnsurePartsAsync(settings.TableSettings.Delivery.TableName, settings.Partitions.Delivery.Period, ConsumerGroupKey, outboxParts, cancellationToken);


    public async Task<int> EnsureErrorPartsAsync(IEnumerable<DateTimeOffset> dates, CancellationToken cancellationToken)
    {
        // Callers hand over a day-keyed set (ReturnDelivery builds it with StartOfDay), so the
        // extra Select(...).Distinct() pass only allocated an iterator and a second set.
        // StartOfDay is repeated defensively for any direct caller; it is a value-type operation.
        int i = 0;
        foreach (DateTimeOffset date in dates)
        {
            i++;
            await partManager.EnsureRangeAsync(settings.TableSettings.Error.TableName, date.StartOfDay(), [], cancellationToken);
        }

        return i;
    }

    private async Task<int> EnsurePartsAsync(
        string databaseTableName,
        PgPartBy period,
        string partitionKeyNames,
        IEnumerable<OutboxPartInfo> outboxParts,
        CancellationToken cancellationToken)
    {
        // Partitions are daily, so the dedup key is (day, tenant, part) — the exact timestamp on
        // OutboxPartInfo is noise that used to fan one batch into multiple EnsureParts round trips
        // (and the old Distinct() compared it as part of the record). The day passed to the part
        // manager is StartOfDay-truncated, matching what the error path already did (M6).
        int i = 0;
        var seen = new HashSet<(DateTimeOffset Day, int TenantId, string Part)>();

        foreach (OutboxPartInfo part in outboxParts)
        {
            var day = part.CreatedAt.StartOfDay();
            if (!seen.Add((day, part.TenantId, part.Part))) continue;

            // A leaf is named `table__{tenant}__{key}__{date}`, and PostgreSQL truncates an identifier
            // over 63 bytes. Checked here, where the real tenant and key are known, so the message can
            // name the value that does not fit instead of leaving the reader to count bytes in the
            // generated name. The startup check in PgOutboxTableSettings covers the group ids alone,
            // because the tenant is only known at this point.
            PgOutboxPartitionNames.EnsureFits(
                databaseTableName,
                partitionKeyNames,
                [part.TenantId.ToString(CultureInfo.InvariantCulture), part.Part], period, settings.TableSettings.UseDefaultPartition);

            i++;

            await partManager.EnsureRangeAsync(
                databaseTableName,
                day,
                [part.TenantId, part.Part],
                cancellationToken);
        }

        return i;
    }
}
