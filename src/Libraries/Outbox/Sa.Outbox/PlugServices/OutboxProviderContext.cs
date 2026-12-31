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
    /// <exception cref="InvalidOperationException">Two CLR types share a part and a short type name in this provider.</exception>
    public static IReadOnlyList<(string Part, string MessageType, string Group)> GetRoutes(IServiceProvider services, string providerKey)
    {
        return GetTypedRoutes(services, providerKey)
            .Select(route => (route.Part, route.MessageType.Name, route.Group)).ToArray();
    }

    /// <summary>Get registered routes with their CLR types. An incomplete mapping yields an empty snapshot.</summary>
    /// <exception cref="InvalidOperationException">Two CLR types share a part and a short type name in this provider.</exception>
    public static IReadOnlyList<(string Part, Type MessageType, string Group)> GetTypedRoutes(IServiceProvider services, string providerKey)
    {
        ArgumentNullException.ThrowIfNull(services);
        OutboxScope.EnsureValid(providerKey);
        var metadata = services.GetService<IOutboxMessageMetadataProvider>();
        if (metadata == null) return [];
        List<(string, Type, string)> routes = [];
        Dictionary<(string Part, string Name), Type> types = [];
        foreach (var registration in services.GetServices<DeliveryGroupSettingsRegistration>())
        {
            if (registration.ProviderKey != providerKey) continue;
            if (registration.MessageType is not { } type) return [];
            var part = metadata.GetMetadata(type).PartName;
            // Delivery filters use the short type name, so namespaces cannot disambiguate these rows.
            if (types.TryGetValue((part, type.Name), out var existing) && existing != type)
            {
                throw new InvalidOperationException(
                    $"Outbox provider '{providerKey}' maps both '{existing}' and '{type}' to route '{part}/{type.Name}'. " +
                    "Assign different message parts to these types.");
            }
            types[(part, type.Name)] = type;
            routes.Add((part, type, registration.ConsumerGroupId));
        }
        return routes;
    }
}
