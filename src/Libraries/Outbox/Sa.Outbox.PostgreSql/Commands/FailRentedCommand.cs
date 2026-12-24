using Sa.Data.PostgreSql;
using Sa.Extensions;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.PostgreSql.SqlBuilder;

namespace Sa.Outbox.PostgreSql.Commands;

internal sealed class FailRentedCommand(
    IPgDataSource dataSource,
    SqlOutboxBuilder sql,
    IOutboxPartRepository partRepository,
    TimeProvider? timeProvider = null) : IFailRentedCommand
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<int> ExecuteAsync(
        RentFailure failure,
        bool persistError,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        string message = ErrorDeliveryCommand.GetErrorMessage(failure.Exception);
        long errorId = ErrorDeliveryCommand.ErrorIdOf(message);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        // The statement inserts into the lazily created delivery-log table. Default also inserts
        // into __error$; Handled deliberately has no reference to that table at all and therefore
        // never touches (or creates) it.
        Task<int> ensureDelivery = partRepository.EnsureDeliveryPartsAsync(
            [new OutboxPartInfo(failure.TenantId, filter.ConsumerGroupId, now)],
            cancellationToken);
        Task<int> ensureError = persistError
            ? partRepository.EnsureErrorPartsAsync([now], cancellationToken)
            : Task.FromResult(0);

        await Task.WhenAll(ensureDelivery, ensureError).ConfigureAwait(false);

        string commandText = persistError ? sql.SqlFailRentedTask : sql.SqlFailRentedTaskHandled;
        if (failure.Expired) commandText = sql.SqlExpireTask;

        return await dataSource.ExecuteNonQueryAsync(commandText, cmd => cmd
            .AddParamTenantId(failure.TenantId)
            .AddParamConsumerGroupId(filter.ConsumerGroupId)
            .AddParamTaskId(failure.TaskId)
            .AddParamTransactId(filter.TransactId)
            .AddParamErrorId(errorId)
            .AddParamTypeName(failure.Exception.GetType().Name)
            .AddParamStatusMessage(message)
            .AddParamCreatedAt(now)
            .AddParamErrorCreatedAt(now.StartOfDay()), cancellationToken)
            .ConfigureAwait(false);
    }
}
