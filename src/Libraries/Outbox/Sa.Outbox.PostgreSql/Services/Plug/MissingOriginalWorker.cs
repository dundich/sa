using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sa.Outbox.Partitional;
using Sa.Outbox.PostgreSql.Partitional;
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
        var tenants = services.GetRequiredKeyedService<IOutboxPartitionalSupport>(key);
        var maintenance = services.GetRequiredKeyedService<IPgOutboxMessageMaintenance>(key);
        foreach (int tenant in await tenants.GetTenantIdsAsync(ct).ConfigureAwait(false))
        {
            foreach (string group in groups)
            {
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
    }

    [LoggerMessage(EventId = 475, Level = LogLevel.Warning, Message = "Missing original check failed for {Provider}")]
    private static partial void Failed(ILogger logger, string provider, Exception error);
}
