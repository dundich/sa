using Npgsql;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.Cache;

namespace Sa.Partitional.PostgreSqlTests.Cache;

/// <summary>
/// Unit tests (no database) for <see cref="PartCache"/>:
/// a faulted (or cancelled) cached task must be evicted so the next call re-queries the
/// database instead of rethrowing the stale exception forever; a caller that walks away from a
/// shared load must not cancel it for everybody else; concurrent callers must share one round-trip;
/// and the snapshot must be reloaded once its TTL has passed.
/// </summary>
public class PartCacheFaultTests
{
    private const string Table = "test";

    private static readonly DateTimeOffset FixedNow = new(2026, 9, 25, 10, 0, 0, TimeSpan.Zero);

    private static readonly StrOrNum[] PartValues = [1, "some"];

    private static readonly PartitionCacheSettings Settings = new();

    // Cached window start: (FixedNow - CachedFromDate).StartOfDay()
    private static readonly DateTimeOffset ExpectedFrom = (FixedNow - Settings.CachedFromDate).StartOfDay();

    private static PostgresException PgError(string sqlState) => new("simulated", "ERROR", "ERROR", sqlState);

    [Fact]
    public async Task EnsureCache_EvictsOldestMarkerAndHonorsCancellationOnHit()
    {
        FakePartRepository repository = new();
        for (int i = 0; i < 3; i++) repository.EnqueueGetParts(_ => Task.FromResult(new List<PartByRangeInfo>()));
        PartCache cache = new(repository, new FakeSqlBuilder(), new() { MaxEnsuredEntries = 1 }, new FixedTimeProvider(FixedNow));
        foreach (int day in new[] { -30, -31, -30 })
        {
            await cache.EnsureCacheAsync(Table, FixedNow.AddDays(day), PartValues, TestContext.Current.CancellationToken);
        }

        Assert.Equal(3, repository.CreatePartCalls);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cache.EnsureCacheAsync(Table, FixedNow.AddDays(-30), PartValues, cts.Token));
    }

    [Fact]
    public async Task InCache_TransientError_RecoversOnNextCall()
    {
        FakePartRepository repository = new();
        repository.EnqueueGetParts(_ => throw PgError(PostgresErrorCodes.QueryCanceled));
        repository.EnqueueGetParts(_ => Task.FromResult(new List<PartByRangeInfo> { MatchingPart(repository) }));

        PartCache cache = CreateCache(repository);

        // 1st call: the only cached task faults — the caller gets the original exception.
        await Assert.ThrowsAsync<PostgresException>(() => cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken));

        // 2nd call (same table/date/partValues): the faulted entry is evicted and
        // re-queried — before the fix this rethrew the stale 57014 forever.
        bool actual = await cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken);

        Assert.True(actual);
        Assert.Equal(2, repository.GetPartsFromDateCalls);
    }

    [Fact]
    public async Task EnsureCache_TransientError_RecoversAndCreatesPart()
    {
        FakePartRepository repository = new();
        repository.EnqueueGetParts(_ => throw PgError(PostgresErrorCodes.QueryCanceled));
        repository.EnqueueGetParts(_ => Task.FromResult(new List<PartByRangeInfo>()));                          // part not visible yet
        repository.EnqueueGetParts(_ => Task.FromResult(new List<PartByRangeInfo> { MatchingPart(repository) })); // part visible after creation

        PartCache cache = CreateCache(repository);

        // 1st EnsureCache: InCache faults and the exception propagates —
        // CreatePart must not be attempted on the broken path.
        await Assert.ThrowsAsync<PostgresException>(() => cache.EnsureCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken));
        Assert.Equal(0, repository.CreatePartCalls);

        // 2nd EnsureCache: cache recovers and the partition is created exactly once.
        await cache.EnsureCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken);

        Assert.Equal(1, repository.CreatePartCalls);
    }

    [Fact]
    public async Task EnsureCache_BackdatedDate_DoesNotRerunTheDdlWithinTheTtl()
    {
        FakePartRepository repository = new();

        // The snapshot window never reaches the backdated date, so `InCache` can only answer "absent".
        repository.EnqueueGetParts(_ => Task.FromResult(new List<PartByRangeInfo>()));

        PartCache cache = CreateCache(repository);
        DateTimeOffset backdated = FixedNow.AddDays(-30);

        await cache.EnsureCacheAsync(Table, backdated, PartValues, TestContext.Current.CancellationToken);
        Assert.Equal(1, repository.CreatePartCalls);

        // Before the fix each of these drove a full DDL pass (and a snapshot flush) again.
        await cache.EnsureCacheAsync(Table, backdated, PartValues, TestContext.Current.CancellationToken);
        await cache.EnsureCacheAsync(Table, backdated, PartValues, TestContext.Current.CancellationToken);

        Assert.Equal(1, repository.CreatePartCalls);
        Assert.Equal(1, repository.GetPartsFromDateCalls);
    }

    [Fact]
    public async Task EnsureCache_AfterTheJobsFlushTheCache_ReChecksTheBackdatedPartition()
    {
        FakePartRepository repository = new();
        repository.EnqueueGetParts(_ => Task.FromResult(new List<PartByRangeInfo>()));
        repository.EnqueueGetParts(_ => Task.FromResult(new List<PartByRangeInfo>()));

        PartCache cache = CreateCache(repository);
        DateTimeOffset backdated = FixedNow.AddDays(-30);

        await cache.EnsureCacheAsync(Table, backdated, PartValues, TestContext.Current.CancellationToken);
        Assert.Equal(1, repository.CreatePartCalls);

        // A migration or cleanup run calls this after changing partitions behind the cache's back;
        // the "already ensured" memory must not survive it.
        await cache.RemoveCacheAsync();

        await cache.EnsureCacheAsync(Table, backdated, PartValues, TestContext.Current.CancellationToken);

        Assert.Equal(2, repository.CreatePartCalls);
    }

    [Fact]
    public async Task InCache_UndefinedTable_ReturnsFalse_AndStaysCached()
    {
        FakePartRepository repository = new();
        repository.EnqueueGetParts(_ => throw PgError(PostgresErrorCodes.UndefinedTable));

        PartCache cache = CreateCache(repository);

        // 42P01 is swallowed: an empty (successful) result is cached, not the failure.
        bool actual = await cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken);

        Assert.False(actual);

        // The successful empty list must remain cached: no re-query on the 2nd call (regression check).
        actual = await cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken);

        Assert.False(actual);
        Assert.Equal(1, repository.GetPartsFromDateCalls);
    }

    [Fact]
    public async Task InCache_InvalidSchemaName_ReturnsFalse()
    {
        FakePartRepository repository = new();
        repository.EnqueueGetParts(_ => throw PgError(PostgresErrorCodes.InvalidSchemaName));

        PartCache cache = CreateCache(repository);

        // 3F000 is swallowed as well: returns false without throwing.
        bool actual = await cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken);

        Assert.False(actual);
        Assert.Equal(1, repository.GetPartsFromDateCalls);
    }

    [Fact]
    public async Task InCache_ParallelCallers_AllRecover()
    {
        FakePartRepository repository = new();

        // Phase 1 (single caller): transient error faults the only cached task —
        // the triggering caller receives the original exception.
        repository.EnqueueGetParts(_ => throw PgError(PostgresErrorCodes.QueryCanceled));

        PartCache cache = CreateCache(repository);

        await Assert.ThrowsAsync<PostgresException>(() => cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken));
        Assert.Equal(1, repository.GetPartsFromDateCalls);

        // Phase 2 (8 parallel callers): every caller sees the faulted entry and must
        // recover through TryRemove + GetOrAdd — none of them may observe the stale 57014.
        repository.EnqueueGetParts(_ => Task.FromResult(new List<PartByRangeInfo> { MatchingPart(repository) }));

        Task<bool>[] tasks =
        [
            ..Enumerable.Range(0, 8)
                .Select(_ => cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken))
        ];

        bool[] results = await Task.WhenAll(tasks);

        Assert.All(results, actual => Assert.True(actual));
        Assert.Equal(2, repository.GetPartsFromDateCalls);
    }

    [Fact]
    public async Task InCache_CancelledCaller_DoesNotPoisonTheSharedEntry()
    {
        FakePartRepository repository = new();

        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.EnqueueGetParts(async token =>
        {
            // WaitAsync on the token the cache handed us: a repository that honours it (as Npgsql
            // does) is what makes the difference visible.
            await gate.Task.WaitAsync(token).ConfigureAwait(false);
            return new List<PartByRangeInfo> { MatchingPart(repository) };
        });

        PartCache cache = CreateCache(repository);

        using CancellationTokenSource cts = new();

        // 1st caller starts the shared load and then gives up on it.
        Task<bool> abandoned = cache.InCacheAsync(Table, ExpectedFrom, PartValues, cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.Equal(1, repository.GetPartsFromDateCalls);

        // The load runs on its own token, so it is still pending rather than cancelled: the entry
        // must survive. Before the fix the caller's token was handed to the cached task, which
        // left a cancelled task in the cache that every later caller replayed.
        Task<bool> second = cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken);

        gate.SetResult();

        Assert.True(await second);

        // Still a single round-trip: the second caller joined the in-flight load.
        Assert.Equal(1, repository.GetPartsFromDateCalls);
    }

    [Fact]
    public async Task InCache_ConcurrentCallers_ShareOneDatabaseRoundTrip()
    {
        FakePartRepository repository = new();

        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.EnqueueGetParts(async token =>
        {
            await gate.Task.WaitAsync(token).ConfigureAwait(false);
            return new List<PartByRangeInfo> { MatchingPart(repository) };
        });

        PartCache cache = CreateCache(repository);

        Task<bool>[] tasks =
        [
            .. Enumerable.Range(0, 16)
                .Select(_ => cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken))
        ];

        gate.SetResult();

        bool[] results = await Task.WhenAll(tasks);

        Assert.All(results, actual => Assert.True(actual));
        Assert.Equal(1, repository.GetPartsFromDateCalls);
    }

    [Fact]
    public async Task InCache_WithinTtl_ReusesTheSnapshot_ThenReloadsAfterItExpires()
    {
        FakePartRepository repository = new();
        repository.EnqueueGetParts(_ => Task.FromResult(new List<PartByRangeInfo> { MatchingPart(repository) }));
        repository.EnqueueGetParts(_ => Task.FromResult(new List<PartByRangeInfo> { MatchingPart(repository) }));

        MutableTimeProvider clock = new(FixedNow);
        PartCache cache = new(repository, new FakeSqlBuilder(), Settings, clock);

        Assert.True(await cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken));
        Assert.Equal(1, repository.GetPartsFromDateCalls);

        // Just inside the TTL: the snapshot is reused.
        clock.Advance(Settings.CacheTtl - TimeSpan.FromSeconds(1));

        Assert.True(await cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken));
        Assert.Equal(1, repository.GetPartsFromDateCalls);

        // Past the TTL: the next read re-queries.
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.True(await cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken));
        Assert.Equal(2, repository.GetPartsFromDateCalls);
    }

    [Fact]
    public async Task RemoveCache_All_ForcesTheNextReadToRequery()
    {
        FakePartRepository repository = new();
        repository.EnqueueGetParts(_ => Task.FromResult(new List<PartByRangeInfo> { MatchingPart(repository) }));
        repository.EnqueueGetParts(_ => Task.FromResult(new List<PartByRangeInfo> { MatchingPart(repository) }));

        PartCache cache = CreateCache(repository);

        Assert.True(await cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken));
        Assert.Equal(1, repository.GetPartsFromDateCalls);

        // This is what the migration and cleanup jobs call after they have changed partitions
        // behind the cache's back.
        await cache.RemoveCacheAsync();

        Assert.True(await cache.InCacheAsync(Table, ExpectedFrom, PartValues, TestContext.Current.CancellationToken));
        Assert.Equal(2, repository.GetPartsFromDateCalls);
    }

    private static PartCache CreateCache(FakePartRepository repository)
        => new(repository, new FakeSqlBuilder(), Settings, new FixedTimeProvider(FixedNow));

    private static PartByRangeInfo MatchingPart(FakePartRepository repository)
        => new()
        {
            Id = $"{Table}_y2026m09d24",
            RootTableName = Table,
            PartValues = PartValues,
            PartBy = PgPartBy.Day,
            FromDate = repository.LastFrom ?? ExpectedFrom,
        };

    /// <summary>
    /// Fixed clock so the cache window start (<c>(now - CachedFromDate).StartOfDay()</c>)
    /// is deterministic across all tests.
    /// </summary>
    private sealed class FixedTimeProvider(DateTimeOffset fixedUtcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => fixedUtcNow;
    }

    /// <summary>
    /// Clock the test can move forward, so the lazy <see cref="PartitionCacheSettings.CacheTtl"/>
    /// deadline can be crossed on demand.
    /// </summary>
    private sealed class MutableTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}

internal sealed class FakePartRepository : IPartRepository
{
    private readonly Queue<Func<CancellationToken, Task<List<PartByRangeInfo>>>> _getPartsFromDateBehaviors = new();

    public int GetPartsFromDateCalls { get; private set; }

    public int CreatePartCalls { get; private set; }

    /// <summary>The <c>fromDate</c> captured from the last <see cref="GetPartsFromDateAsync"/> call.</summary>
    public DateTimeOffset? LastFrom { get; private set; }

    public void EnqueueGetParts(Func<CancellationToken, Task<List<PartByRangeInfo>>> behavior) => _getPartsFromDateBehaviors.Enqueue(behavior);

    public async Task<List<PartByRangeInfo>> GetPartsFromDateAsync(string tableName, DateTimeOffset fromDate, CancellationToken cancellationToken = default)
    {
        GetPartsFromDateCalls++;
        LastFrom = fromDate;
        return await _getPartsFromDateBehaviors.Dequeue()(cancellationToken).ConfigureAwait(false);
    }

    public Task<int> CreatePartAsync(string tableName, DateTimeOffset date, StrOrNum[] partValues, CancellationToken cancellationToken = default)
    {
        CreatePartCalls++;
        return Task.FromResult(1);
    }

    public Task<int> MigrateAsync(DateTimeOffset[] dates, CancellationToken cancellationToken = default)
        => Task.FromResult(0);

    public Task<int> MigrateAsync(DateTimeOffset[] dates, Func<string, Task<StrOrNum[][]>> resolve, CancellationToken cancellationToken = default)
        => Task.FromResult(0);

    public Task<List<PartByRangeInfo>> GetPartsToDateAsync(string tableName, DateTimeOffset toDate, CancellationToken cancellationToken = default)
        => Task.FromResult(new List<PartByRangeInfo>());

    public Task<int> DropPartsToDateAsync(string tableName, DateTimeOffset toDate, CancellationToken cancellationToken = default)
        => Task.FromResult(0);

    public Task<int> ArchivePartsToDateAsync(string tableName, DateTimeOffset toDate, string archiveSchemaName, CancellationToken cancellationToken = default)
        => Task.FromResult(0);

    public Task<int> ArchivePartsToDateAsync(string tableName, DateTimeOffset toDate, string archiveSchemaName, ArchiveCollisionMode collisionMode, CancellationToken cancellationToken = default)
        => Task.FromResult(0);

    public Task<int> PruneEmptyListPartsAsync(string tableName, CancellationToken cancellationToken = default)
        => Task.FromResult(0);
}

internal sealed class FakeSqlBuilder : ISqlBuilder
{
    private readonly FakeSqlTableBuilder _testTable = new();

    public ISqlTableBuilder? this[string tableName] => tableName == "test" ? _testTable : null;

    public IReadOnlyCollection<ISqlTableBuilder> Tables { get; } = Array.Empty<ISqlTableBuilder>();

    public IAsyncEnumerable<MigrateBatch> MigrateSql(DateTimeOffset[] dates, Func<string, Task<StrOrNum[][]>> resolve)
        => throw new NotImplementedException();

    public string SelectPartsFromDateSql(string tableName)
        => string.Empty;

    public string SelectPartsToDateSql(string tableName)
        => string.Empty;
}

internal sealed class FakeSqlTableBuilder : ISqlTableBuilder
{
    public string FullName => "public.test";

    public ITableSettings Settings => throw new NotImplementedException();

    public PgPartBy PartBy => PgPartBy.Day;

    public string SelectPartsFromDate => string.Empty;

    public string SelectPartsToDate => string.Empty;

    public string CreateSql(DateTimeOffset date, params StrOrNum[] partValues) => string.Empty;

    public string CreatePartSql(DateTimeOffset date, StrOrNum[] partValues) => string.Empty;

    public string CreateRootSql() => string.Empty;

    public string CreateCacheSql() => string.Empty;
}
