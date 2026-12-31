using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Sa.Data.PostgreSql;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class ExpiryWorker(IPgDataSource db, PostgresFileStorageOptions options,
    TimeProvider clock, ILogger<ExpiryWorker>? logger) : BackgroundService
{
    private readonly string _sql = $"""
        WITH expired AS (
            SELECT tenant_id,path FROM {PostgresFileStorage.Qualify(options)}
            WHERE expires_at <= @now ORDER BY expires_at LIMIT @batch FOR UPDATE SKIP LOCKED
        ) DELETE FROM {PostgresFileStorage.Qualify(options)} f USING expired e
          WHERE f.tenant_id=e.tenant_id AND f.path=e.path
        """;

    private readonly PostgresFileStorageTable _table = new(db, options);

    internal async Task<int> SweepAsync(CancellationToken ct)
    {
        if (options.IsReadOnly || !await _table.OwnsTableAsync(ct).ConfigureAwait(false)) return 0;
        var now = clock.GetUtcNow();
        if (options.Indexed) return await _table.SweepIndexedAsync(now, logger, ct).ConfigureAwait(false);
        int deleted = await db.ExecuteNonQueryAsync(_sql,
            [new NpgsqlParameter<DateTimeOffset>("now", now), new NpgsqlParameter<int>("batch", options.CleanupBatchSize)], ct).ConfigureAwait(false);
        if (options.Split && deleted < options.CleanupBatchSize) await _table.PruneAsync(now, ct).ConfigureAwait(false);
        return deleted;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "File expiry failed for {Table}")]
    private static partial void Failed(ILogger logger, string table, Exception error);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.IsReadOnly || options.CleanupInterval is not { } delay) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (await SweepAsync(stoppingToken).ConfigureAwait(false) == options.CleanupBatchSize)
                    stoppingToken.ThrowIfCancellationRequested();
            }
            catch (PostgresException ex) when (ex.SqlState is "42P01" or "3F000") { }
            catch (Exception ex) when (ex is not OperationCanceledException && logger != null)
            {
                Failed(logger, options.TableName, ex);
            }
            await Task.Delay(delay, clock, stoppingToken).ConfigureAwait(false);
        }
    }
}
