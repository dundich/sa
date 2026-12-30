using Sa.Outbox.Metadata;

namespace Sa.Outbox.Delivery;

internal sealed class DeliverySnapshot(
    IEnumerable<DeliveryGroupSettingsRegistration> registrations,
    IOutboxConsumerManager consumerManager,
    IOutboxMessageMetadataProvider metadataProvider,
    string providerKey) : IDeliverySnapshot
{

    // Manual readers have no scheduled job but need the same partition pre-creation.
    private readonly Lazy<string[]> _lazyParts = new(() => [.. registrations
        .Where(r => r.ProviderKey == providerKey && r.MessageType is not null)
        .Select(r => metadataProvider.GetMetadata(r.MessageType!).PartName)
        .Distinct()]);

    private readonly Lazy<OutboxConsumerSettings[]> _lazyDeliveries = new(() =>
    {
        // Only this provider's groups: the manager is container-wide, and a group id may repeat
        // across providers, so the composite key is the only unambiguous lookup. Enumerating all
        // ids and keeping the ones this provider owns also excludes the other providers' groups from
        // partition creation.
        OutboxConsumerSettings[] settings = [.. consumerManager
                .GetAllConsumerGroupIds()
                .Select(groupId => consumerManager.GetSettings(new OutboxGroupKey(providerKey, groupId)))
                .Where(s => s != null)
                .Cast<OutboxConsumerSettings>()];
        return settings;
    });


    public string[] Parts => _lazyParts.Value;
    public OutboxConsumerSettings[] ConsumerSettings => _lazyDeliveries.Value;
}
