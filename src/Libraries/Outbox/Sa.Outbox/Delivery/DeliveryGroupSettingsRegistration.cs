namespace Sa.Outbox.Delivery;

/// <summary>Describes a group without resolving services during registration or provider validation.</summary>
internal sealed record DeliveryGroupSettingsRegistration(
    string ConsumerGroupId,
    string ProviderKey,
    bool AsSingleton,
    Func<IServiceProvider, OutboxConsumerSettings> BuildSettings,
    bool SingleMessage = false,
    Type? MessageType = null,
    bool Manual = false);
