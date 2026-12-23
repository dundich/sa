using Sa.Outbox.PostgreSql.Services.Plug;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSqlTests;

public sealed class PgOutboxSchemaTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ConcurrentOperationsWaitForOnePassAndCanCancelIndependently()
    {
        var pass = new TaskCompletionSource<PartitionMigrationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var migration = new Migration(ct => pass.Task.WaitAsync(ct));
        var schema = Create(migration);
        var owner = schema.EnsureAsync(TestToken).AsTask();
        var waiter = schema.EnsureAsync(TestToken).AsTask();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var cancelled = schema.EnsureAsync(cts.Token).AsTask();
        await cts.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.False(waiter.IsCompleted);
        pass.SetResult(new(PartitionMigrationStatus.Completed, 1));
        await Task.WhenAll(owner, waiter);
        await schema.EnsureAsync(TestToken);
        Assert.Equal(1, migration.Calls);
    }

    [Fact]
    public async Task CancelledOwnerAndFailedMigrationAllowAnotherAttempt()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var migration = new Migration(async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return default;
        });
        var schema = Create(migration);
        var owner = schema.EnsureAsync(cts.Token).AsTask();
        await cts.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner);
        Assert.Equal(cts.Token, error.CancellationToken);
        migration.Run = _ => throw new InvalidOperationException("DDL failed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => schema.EnsureAsync(TestToken).AsTask());
        migration.Run = _ => Task.FromResult(new PartitionMigrationResult(PartitionMigrationStatus.Completed, 1));
        await schema.EnsureAsync(TestToken);
        Assert.Equal(3, migration.Calls);
    }

    [Theory]
    [InlineData(PartitionMigrationStatus.Busy)]
    [InlineData(PartitionMigrationStatus.TimedOut)]
    public async Task IncompletePassBlocksAccessAndCanBeRetried(PartitionMigrationStatus status)
    {
        var migration = new Migration(_ => Task.FromResult(new PartitionMigrationResult(status, 0)));
        var schema = Create(migration);
        await Assert.ThrowsAsync<TimeoutException>(() => schema.EnsureAsync(TestToken).AsTask());
        migration.Run = _ => Task.FromResult(new PartitionMigrationResult(PartitionMigrationStatus.Completed, 0));
        await schema.EnsureAsync(TestToken);
        Assert.Equal(2, migration.Calls);
    }

    [Fact]
    public async Task BusyWaitsForScheduledCompletion()
    {
        using var completed = new CancellationTokenSource();
        var migration = new Migration(_ => Task.FromResult(new PartitionMigrationResult(PartitionMigrationStatus.Busy, 0)))
        {
            OnMigrated = completed.Token
        };
        var schema = new PgOutboxSchema(migration, new() { AsBackgroundJob = true });
        var pending = schema.EnsureAsync(TestToken).AsTask();
        Assert.False(pending.IsCompleted);
        await completed.CancelAsync();
        await pending;
        Assert.Equal(1, migration.Calls);
    }

    [Fact]
    public async Task ManualAndAlreadyMigratedProvidersDoNotStartDdl()
    {
        var manual = new Migration(_ => throw new InvalidOperationException());
        await new PgOutboxSchema(manual, new() { AsBackgroundJob = false }).EnsureAsync(TestToken);
        var migrated = new Migration(_ => throw new InvalidOperationException()) { OnMigrated = new(true) };
        await Create(migrated).EnsureAsync(TestToken);
        Assert.Equal(0, manual.Calls);
        Assert.Equal(0, migrated.Calls);
    }

    private static PgOutboxSchema Create(Migration migration)
        => new(migration, new() { AsBackgroundJob = true, RunTimeout = TimeSpan.FromMilliseconds(20) });

    private sealed class Migration(Func<CancellationToken, Task<PartitionMigrationResult>> run) : IPartitionMigrationService
    {
        public CancellationToken OnMigrated { get; init; }
        public Func<CancellationToken, Task<PartitionMigrationResult>> Run { get; set; } = run;
        public int Calls { get; private set; }

        public Task<PartitionMigrationResult> MigrateAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Run(cancellationToken);
        }

        public Task<PartitionMigrationResult> MigrateAsync(DateTimeOffset[] dates, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
