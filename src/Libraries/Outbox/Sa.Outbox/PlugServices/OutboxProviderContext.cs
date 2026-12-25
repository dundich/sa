using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Delivery;
using Sa.Outbox.Metadata;

namespace Sa.Outbox.PlugServices;

/// <summary>Read provider configuration without exposing the internal storage registry.</summary>
public static class OutboxProviderContext
{
    /// <summary>Get the effective detector including global overrides, or null when automatic detection is off.</summary>
    public static IOutboxTenantDetector? GetAutomaticTenantDetector(IServiceProvider services, string providerKey)
    {
        ArgumentNullException.ThrowIfNull(services);
        OutboxScope.EnsureValid(providerKey);
        var storage = services.GetRequiredService<IOutboxStorage>();
        return storage.TenantSettings(providerKey).AutoDetect ? storage.TenantDetector(providerKey) : null;
    }

    /// <summary>Get registered routes without running consumer configuration. An incomplete mapping yields an empty snapshot.</summary>
    public static IReadOnlyList<(string Part, string MessageType, string Group)> GetRoutes(IServiceProvider services, string providerKey)
    {
        ArgumentNullException.ThrowIfNull(services);
        OutboxScope.EnsureValid(providerKey);
        var metadata = services.GetService<IOutboxMessageMetadataProvider>();
        if (metadata == null) return [];
        List<(string, string, string)> result = [];
        foreach (var registration in services.GetServices<DeliveryGroupSettingsRegistration>())
        {
            if (registration.ProviderKey != providerKey) continue;
            if (registration.MessageType is not { } type) return [];
            result.Add((metadata.GetMetadata(type).PartName, type.Name, registration.ConsumerGroupId));
        }
        return result;
    }
}
