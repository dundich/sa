namespace Sa.Outbox.Delivery;

internal sealed class ContextConsumer<T>(IServiceProvider provider, ConsumerHandler<T> handler) : IConsumer
{
    internal ValueTask ConsumeAsync(IOutboxContextOperations<T> message, CancellationToken cancellationToken)
        => handler.Invoke(provider, message.Payload, message as IDeliveryContext ?? new Adapter(message), cancellationToken);

    // The built-in pooled context implements IDeliveryContext directly. Support pre-existing
    // custom context factories without adding members to the provider contract.
    private sealed class Adapter(IOutboxContextOperations<T> message) : IDeliveryContext
    {
        public Guid OutboxId => message.OutboxId;
        public Guid TraceId => message.TraceId;
        public string PayloadId => message.PayloadId;
        public int TenantId => message.PartInfo.TenantId;
        public int Attempt => message.DeliveryInfo.Attempt;
        public void Postpone(TimeSpan postpone, string? text = null) => message.Postpone(postpone, text);
        public void Retry(TimeSpan postpone, string? text = null) => message.Retry(postpone, text);
        public void Warn(Exception exception, string? text = null, TimeSpan? postpone = null)
            => message.Warn(exception, text, postpone);
        public void Fail(Exception exception, string? text = null) => message.Fail(exception, text);
        public void Aborted(string? text = null) => message.Aborted(text);
    }
}
