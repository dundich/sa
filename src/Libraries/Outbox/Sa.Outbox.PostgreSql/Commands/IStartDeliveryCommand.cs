namespace Sa.Outbox.PostgreSql.Commands;

internal interface IStartDeliveryCommand
{
    Task<int> ExecuteFill<TMessage>(
        Memory<IOutboxContextOperations<TMessage>> writeBuffer,
        TimeSpan lockDuration,
        OutboxMessageFilter filter,
        List<RentFailure> failures,
        CancellationToken cancellationToken);
}
