using Sa.Data.PostgreSql;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.PostgreSql.TypeResolve;

namespace Sa.Outbox.PostgreSql.Commands;

internal sealed class ExtendDeliveryCommand(
    IPgDataSource dataSource
    , IOutboxTypeResolver hashResolver
    , SqlOutboxBuilder sql
) : IExtendDeliveryCommand
{
    private readonly string _extendSelected = sql.SqlExtendDelivery
        + $" AND {sql.TableSettings.TaskQueue.Fields.TaskId} = ANY(@owned_ids);";

    public async Task<int> ExecuteAsync(TimeSpan lockExpiration, OutboxMessageFilter filter, CancellationToken cancellationToken, long[]? taskIds = null)
    {
        long typeCode = await hashResolver.GetHashCodeAsync(filter.PayloadType, cancellationToken);
        var lockExpiresOn = filter.NowDate + lockExpiration;

        return await dataSource.ExecuteNonQueryAsync(taskIds is null ? sql.SqlExtendDelivery : _extendSelected, cmd =>
        {
            if (taskIds is not null) cmd.Parameters.AddWithValue("owned_ids", taskIds);
            cmd
                .AddParamTenantId(filter.TenantId)
                .AddParamConsumerGroupId(filter.ConsumerGroupId)
                .AddParamFromDate(filter.FromDate)
                .AddParamTransactId(filter.TransactId)
                .AddParamLockExpiresOn(lockExpiresOn)
                .AddParamTypeId(typeCode);
        }, cancellationToken);
    }
}
