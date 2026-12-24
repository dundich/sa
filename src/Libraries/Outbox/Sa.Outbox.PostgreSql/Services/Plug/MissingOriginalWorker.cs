using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.Delivery;
using Sa.Outbox.Partitional;
using Sa.Outbox.PostgreSql.Partitional;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.PostgreSql.Tracking;

namespace Sa.Outbox.PostgreSql.Services.Plug;

internal sealed partial class MissingOriginalWorker(IServiceProvider services, string key, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await SweepAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                Failed(services.GetService<ILogger<MissingOriginalWorker>>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MissingOriginalWorker>.Instance, key, ex);
            }
        }
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        var groups = OutboxRetirementGuard.Routes(services, key).Select(r => r.Group).Distinct().ToArray();
        if (groups.Length == 0) return;
        var maintenance = services.GetRequiredKeyedService<IPgOutboxMessageMaintenance>(key);
        foreach (var (tenant, group) in await TargetsAsync(groups, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await maintenance.ExpireMissingAsync(tenant, group, 256, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Failed(services.GetService<ILogger<MissingOriginalWorker>>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MissingOriginalWorker>.Instance, key, ex);
            }
        }
    }

    private async Task<List<(int Tenant, string Group)>> TargetsAsync(string[] groups, CancellationToken ct)
    {
        var storage = services.GetRequiredService<IOutboxStorage>();
        if (!storage.TenantSettings(key).AutoDetect || storage.TenantDetector(key) is not OutboxTenantDetector)
        {
            var tenants = services.GetRequiredKeyedService<IOutboxPartitionalSupport>(key);
            var ids = await tenants.GetTenantIdsAsync(ct).ConfigureAwait(false);
            return [.. ids.SelectMany(id => groups.Select(group => (id, group)))];
        }

        // Release the reader before maintenance opens a connection, even with a pool of one.
        var sql = services.GetRequiredKeyedService<SqlOutboxBuilder>(key);
        var probe = services.GetRequiredKeyedService<PgOutboxStorageTablesProbe>(key);
        return await probe.ReadAsync(async token =>
        {
            List<(int, string)> targets = [];
            if (!await probe.ExistsAsync(PgOutboxStorageTable.Task, token).ConfigureAwait(false)) return targets;
            await using var db = await PgDataSourceResolver.Resolve(services, key).OpenDbConnectionAsync(token).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand(sql.SqlSweepTargets, db);
            cmd.Parameters.AddWithValue("groups", groups);
            cmd.Parameters.AddWithValue(SqlParam.CreatedAt, clock.GetUtcNow().ToUnixTimeSeconds());
            await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                targets.Add((reader.GetInt32(0), reader.GetString(1)));
            return targets;
        }, ct).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 475, Level = LogLevel.Warning, Message = "Missing original check failed for {Provider}")]
    private static partial void Failed(ILogger logger, string provider, Exception error);
}
