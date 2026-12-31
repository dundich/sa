namespace Sa.Outbox.Delivery;

/// <summary>
/// Default batch size calculator — a passthrough stub.
///
/// This implementation ignores the filter and returns <c>maxBatchSize</c> unchanged;
/// the <c>[0, maxBatchSize]</c> clamp is applied by the caller (<c>DeliveryBatchReader</c>), so a
/// custom implementation may also return an out-of-range value and have it clamped.
///
/// For adaptive batching, register a custom <see cref="IDeliveryBatcher"/>
/// singleton before registering Outbox. The default uses <c>TryAddSingleton</c>.
/// </summary>
internal sealed class DeliveryBatcher : IDeliveryBatcher
{
    public ValueTask<int> CalculateBatchSizeAsync(
        int maxBatchSize,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken)
    {
        return ValueTask.FromResult(maxBatchSize);
    }
}
