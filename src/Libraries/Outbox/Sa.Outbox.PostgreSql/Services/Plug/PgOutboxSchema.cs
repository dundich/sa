using Sa.Partitional.PostgreSql;
using System.Diagnostics.CodeAnalysis;

namespace Sa.Outbox.PostgreSql.Services.Plug;

/// <summary>One readiness check per provider, shared by publishers and consumers.</summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The semaphore must outlive queued callers during shutdown. Its wait handle is never used.")]
internal sealed class PgOutboxSchema(IPartitionMigrationService migration, PartitionMigrationSettings settings)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _ready = !settings.AsBackgroundJob;

    public ValueTask EnsureAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _ready ? ValueTask.CompletedTask : EnsureCoreAsync(cancellationToken);
    }

    private async ValueTask EnsureCoreAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ready) return;
            // A publisher may run before the scheduler starts, even without a hosted service.
            if (!migration.OnMigrated.IsCancellationRequested)
            {
                var result = await migration.MigrateAsync(cancellationToken).ConfigureAwait(false);
                if (result.Status == PartitionMigrationStatus.Busy)
                {
                    // The scheduled pass owns the migration lock. Busy alone never means ready.
                    if (!await migration.WaitMigrationAsync(settings.RunTimeout, cancellationToken).ConfigureAwait(false))
                        throw new TimeoutException("Timed out waiting for the initial PostgreSQL outbox migration.");
                }
                else if (result.Status != PartitionMigrationStatus.Completed)
                {
                    throw new TimeoutException($"Initial PostgreSQL outbox migration failed: {result.Status}.");
                }
            }

            _ready = true;
        }
        finally
        {
            _gate.Release();
        }
    }
}
