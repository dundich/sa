namespace Sa.Outbox.PostgreSql.Commands;

internal interface IExtendDeliveryCommand
{
    Task<int> ExecuteAsync(TimeSpan lockExpiration, OutboxMessageFilter filter, long[]? taskIds, CancellationToken cancellationToken);
}
