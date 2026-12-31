using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Partitional;

namespace Sa.Outbox.PostgreSql.Services.Plug;

/// <summary>One snapshot per provider for publication, rental, tracking and retention.</summary>
internal sealed class PgOutboxRoutes
{
    private readonly Dictionary<(string Part, string Name), Type> _types = [];
    private readonly Dictionary<string, (string Part, Type Type)> _groups = new(StringComparer.Ordinal);

    internal PgOutboxRoutes(IServiceProvider services, string key)
    {
        var registrations = OutboxProviderContext.GetTypedRoutes(services, key);
        foreach (var (part, type, group) in registrations)
        {
            // The loader filters by part and type, but advances one cursor per tenant and group.
            if (!_groups.TryAdd(group, (part, type)))
            {
                var previous = _groups[group];
                if (previous == (part, type))
                {
                    throw new InvalidOperationException(
                        $"PostgreSQL outbox provider '{key}' has multiple consumers for group '{group}' " +
                        $"and route '{part}/{type.Name}'. Register each group only once.");
                }
                throw new InvalidOperationException(
                    $"PostgreSQL outbox provider '{key}' has one cursor per tenant for group '{group}'. " +
                    $"Use separate group IDs for '{previous.Part}/{previous.Type.Name}' and '{part}/{type.Name}'.");
            }
            _types[(part, type.Name)] = type;
        }
        Routes = registrations.OrderBy(r => r.Group, StringComparer.Ordinal)
            .Select(r => new OutboxRoute(r.Part, r.MessageType.Name, r.Group, services, key)).ToArray();
    }

    internal OutboxRoute[] Routes { get; }

    internal void ValidatePublish<TMessage>(string part)
    {
        var type = typeof(TMessage);
        if (_types.TryGetValue((part, type.Name), out var expected) && expected != type)
        {
            throw new ArgumentException(
                $"Cannot publish '{type}' to route '{part}/{type.Name}' registered for '{expected}'. " +
                "Assign different message parts to these types.", nameof(part));
        }
    }

    internal void ValidateDelivery<TMessage>(OutboxMessageFilter filter)
    {
        if (!_groups.TryGetValue(filter.ConsumerGroupId, out var route)) return;
        if (route.Type != typeof(TMessage) || route.Part != filter.Part || route.Type.Name != filter.PayloadType)
        {
            throw new ArgumentException(
                $"Group '{filter.ConsumerGroupId}' requires '{route.Part}/{route.Type.Name}' ({route.Type}), " +
                $"received '{filter.Part}/{filter.PayloadType}' ({typeof(TMessage)}).", nameof(filter));
        }
    }
}
