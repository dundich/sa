namespace Sa.Outbox.PostgreSql.Commands;

internal interface IFinishDeliveryCommand
{
    Task<int> ExecuteAsync<TMessage>(
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages,
        IReadOnlyDictionary<long, ErrorInfo> errors,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken);
}
