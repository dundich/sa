using Sa.Outbox.PlugServices;
using Sa.Outbox.Redis.Configuration;
using StackExchange.Redis;
using System.Globalization;

namespace Sa.Outbox.Redis.Services.Plug;

/// <summary>
/// Discovers tenants registered for publication without scanning stream keys.
/// Registration precedes dispatch, so a failed batch may leave a tenant with no messages.
/// </summary>
internal sealed class OutboxTenantDetector(IDatabase database, RedisOutboxSettings settings) : IOutboxTenantDetector
{
    public bool CanDetect => true;

    public async ValueTask<int[]> GetTenantIdsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        RedisValue[] values = await database
            .SetMembersAsync(settings.KeySettings.TenantsKey())
            .ConfigureAwait(false);

        if (values.Length == 0)
            return [];

        List<int> tenants = new(values.Length);

        foreach (RedisValue value in values)
        {
            if (int.TryParse((string?)value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tenantId))
                tenants.Add(tenantId);
        }

        return [.. tenants];
    }
}
