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
        + $" AND {sql.TableSettings.TaskQueue.Fields.TaskId} = ANY({SqlParam.OwnedIds});";

    public async Task<int> ExecuteAsync(TimeSpan lockExpiration, OutboxMessageFilter filter, long[]? taskIds, CancellationToken cancellationToken)
    {
        long typeCode = await hashResolver.GetHashCodeAsync(filter.PayloadType, cancellationToken);
        var lockExpiresOn = filter.NowDate + lockExpiration;

        string statement = taskIds is null ? sql.SqlExtendDelivery
            : filter.IsReleasing ? sql.SqlExtendDuringRelease : _extendSelected;
        return await dataSource.ExecuteNonQueryAsync(statement, cmd =>
        {
            if (taskIds is not null) cmd.Parameters.AddWithValue(SqlParam.OwnedIds, taskIds);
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
