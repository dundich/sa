using Sa.Extensions;
using Sa.Outbox.Metadata;


namespace Sa.Outbox.Delivery;


/// <summary>
/// Creates filters for outbox message queries.
/// </summary>
internal sealed class FilterFactory(IOutboxMessageMetadataProvider metadata)
{
    /// <summary>
    /// Read once: the property is a native call plus a string allocation on every read, and the
    /// filter is built per tenant per delivery iteration.
    /// </summary>
    private static readonly string MachineName = Environment.MachineName;

    public OutboxMessageFilter CreateFilter<TMessage>(
        int tenantId,
        string consumerGroupId,
        DateTimeOffset now,
        TimeSpan lookbackInterval,
        TimeSpan batchingWindow,
        string providerKey)
    {
        return new OutboxMessageFilter
        {
            TransactId = GenerateTransactId(),
            ConsumerGroupId = consumerGroupId,
            PayloadType = typeof(TMessage).Name,
            TenantId = tenantId,
            Part = metadata.GetMetadata<TMessage>().PartName,
            FromDate = now.StartOfDay() - lookbackInterval,
            ToDate = now - batchingWindow,
            NowDate = now,
            ProviderKey = providerKey
        };
    }

    private static string GenerateTransactId()
    {
        // One string instead of two: the interpolation used to call Guid.ToString("N") and then
        // concatenate, allocating an intermediate 32-character string per filter (i.e. per tenant
        // per delivery iteration). TryFormat writes straight into the destination.
        Guid guid = Guid.CreateVersion7();
        string machine = MachineName;

        return string.Create(
            machine.Length + 1 + 32,
            (machine, guid),
            static (span, state) =>
            {
                state.machine.AsSpan().CopyTo(span);
                span[state.machine.Length] = '-';
                state.guid.TryFormat(span[(state.machine.Length + 1)..], out _, "N");
            });
    }
}
