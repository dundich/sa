using Npgsql;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.PostgreSql.TypeResolve;

namespace Sa.Outbox.PostgreSqlTests.TypeResolve;

/// <summary>
/// The type map is cached in-process. These tests pin the two ways it used to go stale or lie:
/// <see cref="OutboxTypeCache.Reset"/> never invalidated, and <c>0</c> doubled as the
/// "unknown type" sentinel.
/// </summary>
public class OutboxTypeCacheTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reset_DropsTheCachedSnapshot()
    {
        var repository = new FakeTypeRepository();
        var cache = new OutboxTypeCache(repository);

        Assert.Null(await cache.GetCodeAsync("A", TestToken));

        repository.Rows.Add((1, "A"));

        // Still the snapshot taken by the first call.
        Assert.Null(await cache.GetCodeAsync("A", TestToken));

        await cache.ResetAsync(TestToken);

        Assert.Equal(1, await cache.GetCodeAsync("A", TestToken));
    }

    [Fact]
    public async Task GetCode_StoredHashZero_IsFoundButMissingTypeIsNull()
    {
        var repository = new FakeTypeRepository();
        repository.Rows.Add((0, "Zero"));
        var cache = new OutboxTypeCache(repository);

        Assert.Equal(0, await cache.GetCodeAsync("Zero", TestToken));
        Assert.Null(await cache.GetCodeAsync("Absent", TestToken));
    }

    [Fact]
    public async Task GetCode_FailedLoad_IsRetriedAfterReset()
    {
        var repository = new FakeTypeRepository { FailOnSelect = true };
        var cache = new OutboxTypeCache(repository);

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetCodeAsync("A", TestToken));

        // A faulted load used to be cached for the lifetime of the process.
        repository.FailOnSelect = false;
        repository.Rows.Add((1, "A"));

        Assert.Equal(1, await cache.GetCodeAsync("A", TestToken));
    }

    [Fact]
    public async Task GetHashCode_HashCollision_ThrowsInsteadOfReturningTheOtherTypesCode()
    {
        var repository = new FakeTypeRepository();
        var cache = new OutboxTypeCache(repository);
        var resolver = new OutboxTypeResolver(cache, repository);

        long code = await resolver.GetHashCodeAsync("B", TestToken);

        // Same hash, different name: what a Murmur3 collision looks like to the resolver.
        repository.Rows.Clear();
        repository.Rows.Add((code, "A"));
        await cache.ResetAsync(TestToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await resolver.GetHashCodeAsync("B", TestToken));

        Assert.Contains("'B'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'A'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetHashCode_CachedType_DoesNotReloadTheTable()
    {
        var repository = new FakeTypeRepository();
        repository.Rows.Add((1, "A"));
        var cache = new OutboxTypeCache(repository);
        var resolver = new OutboxTypeResolver(cache, repository);

        Assert.Equal(1, await resolver.GetHashCodeAsync("A", TestToken));
        var loadsAfterFirst = repository.SelectAllCalls;

        // Served by the synchronous snapshot: no second SELECT, no task on the hot path.
        Assert.Equal(1, await resolver.GetHashCodeAsync("A", TestToken));
        Assert.Equal(loadsAfterFirst, repository.SelectAllCalls);
    }

    [Fact]
    public async Task GetHashCode_UnknownType_InsertsOnceAndCachesIt()
    {
        var repository = new FakeTypeRepository();
        var cache = new OutboxTypeCache(repository);
        var resolver = new OutboxTypeResolver(cache, repository);

        long code = await resolver.GetHashCodeAsync("NewType", TestToken);

        Assert.NotEqual(0, code);
        Assert.Single(repository.Rows);
        Assert.Equal("NewType", repository.Rows[0].typeName);
        Assert.Equal(1, repository.InsertCalls);

        // Cached now: no second insert.
        Assert.Equal(code, await resolver.GetHashCodeAsync("NewType", TestToken));
        Assert.Equal(1, repository.InsertCalls);
    }

    [Fact]
    public async Task GetCode_AlreadyCancelledToken_DoesNotStartTheLoad()
    {
        var repository = new FakeTypeRepository();
        var cache = new OutboxTypeCache(repository);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.GetCodeAsync("A", cts.Token));

        Assert.Equal(0, repository.SelectAllCalls);
    }

    [Fact]
    public async Task GetCode_CompletedCache_IsStillServedAfterCallerCancellation()
    {
        var repository = new FakeTypeRepository();
        repository.Rows.Add((1, "A"));
        var cache = new OutboxTypeCache(repository);
        Assert.Equal(1, await cache.GetCodeAsync("A", TestToken));

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Assert.Equal(1, await cache.GetCodeAsync("A", cts.Token));
        Assert.Equal(1, repository.SelectAllCalls);
    }

    [Fact]
    public async Task GetCode_CancelledCaller_DoesNotFailOtherCallersWaitingOnTheSameLoad()
    {
        var repository = new BlockingTypeRepository();
        var cache = new OutboxTypeCache(repository);
        using var cts = new CancellationTokenSource();

        Task<long?> abandoned = cache.GetCodeAsync("A", cts.Token);
        await repository.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);

        // A second caller joins the load the first one started.
        Task<long?> waiting = cache.GetCodeAsync("A", TestToken);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);

        // The abandoned caller's token used to fault the shared load, so this await failed too.
        repository.Release.TrySetResult();
        Assert.Null(await waiting);
    }

    private sealed class FakeTypeRepository : IOutboxMsgTypeRepository
    {
        public List<(long id, string typeName)> Rows { get; } = [];

        public int InsertCalls { get; private set; }

        public int SelectAllCalls { get; private set; }

        public bool FailOnSelect { get; set; }

        public Task<int> InsertAsync(long id, string typeName, CancellationToken cancellationToken)
        {
            InsertCalls++;

            // Mirrors INSERT ... ON CONFLICT DO NOTHING: an existing key is left untouched.
            if (Rows.All(r => r.id != id))
                Rows.Add((id, typeName));

            return Task.FromResult(1);
        }

        public Task<IReadOnlyCollection<(long id, string typeName)>> SelectAll(CancellationToken cancellationToken)
        {
            SelectAllCalls++;

            if (FailOnSelect)
                throw new InvalidOperationException("select failed");

            return Task.FromResult<IReadOnlyCollection<(long id, string typeName)>>([.. Rows]);
        }

        // Test fake never uses a caller-supplied connection/transaction; the interface has no
        // default implementations anymore, so these are explicit no-ops that would loudly fail
        // if anything ever routed through them.
        public Task<int> InsertAsync(long id, string typeName, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
            => throw new NotSupportedException("FakeTypeRepository does not support connection-scoped inserts.");

        public Task<IReadOnlyCollection<(long id, string typeName)>> SelectAll(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
            => throw new NotSupportedException("FakeTypeRepository does not support connection-scoped selects.");

        public Task<string?> SelectNameAsync(long id, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
            => throw new NotSupportedException("FakeTypeRepository does not support connection-scoped name lookups.");
    }

    /// <summary>A repository whose first SELECT blocks until released, honouring the token it is given.</summary>
    private sealed class BlockingTypeRepository : IOutboxMsgTypeRepository
    {
        private int _selects;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> InsertAsync(long id, string typeName, CancellationToken cancellationToken)
            => Task.FromResult(1);

        public async Task<IReadOnlyCollection<(long id, string typeName)>> SelectAll(
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _selects) == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            return [];
        }

        public Task<int> InsertAsync(long id, string typeName, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
            => throw new NotSupportedException("BlockingTypeRepository does not support connection-scoped inserts.");

        public Task<IReadOnlyCollection<(long id, string typeName)>> SelectAll(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
            => throw new NotSupportedException("BlockingTypeRepository does not support connection-scoped selects.");

        public Task<string?> SelectNameAsync(long id, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
            => throw new NotSupportedException("BlockingTypeRepository does not support connection-scoped name lookups.");
    }
}
