using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Services;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Outbox.PostgreSql.TypeResolve;

namespace Sa.Outbox.PostgreSqlTests.TypeResolve;

/// <summary>
/// Connection-aware type registration must not hold the process-wide insert gate while a
/// PostgreSQL INSERT waits for another transaction: that wait is the classic cross-transaction
/// deadlock when both transactions then register another cold type.
/// </summary>
public class OutboxTypeResolverTransactionTests(OutboxTypeResolverTransactionTests.Fixture fixture)
    : IClassFixture<OutboxTypeResolverTransactionTests.Fixture>
{
    public sealed class Fixture : PgDataSourceFixture
    {
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ConcurrentTransactions_DifferentSecondType_DoNotDeadlock()
    {
        const string schema = "resolver_no_deadlock";
        await PrepareSchemaAsync(schema);

        var repository = new SignallingRepository(CreateProductionRepository(schema));
        var resolver = new OutboxTypeResolver(new OutboxTypeCache(repository), repository);
        using var resolverScope = resolver;

        await using var connection1 = new NpgsqlConnection(fixture.ConnectionString);
        await using var connection2 = new NpgsqlConnection(fixture.ConnectionString);
        await connection1.OpenAsync(Ct);
        await connection2.OpenAsync(Ct);
        await using NpgsqlTransaction transaction1 = await connection1.BeginTransactionAsync(Ct);
        await using NpgsqlTransaction transaction2 = await connection2.BeginTransactionAsync(Ct);

        long codeA = await resolver.GetHashCodeAsync("TypeA", connection1, transaction1, Ct);

        repository.SignalInsert = true;
        Task<long> typeAInSecondTransaction = resolver
            .GetHashCodeAsync("TypeA", connection2, transaction2, Ct)
            .AsTask();

        await repository.InsertStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // Transaction 2 is blocked inside INSERT waiting for transaction 1 to finish TypeA.
        // Transaction 1 now resolves a different cold type. Holding _insertLock in transaction 2
        // would block this call forever (and prevent transaction 1 from ever committing TypeA).
        Task<long> typeBInFirstTransaction = resolver
            .GetHashCodeAsync("TypeB", connection1, transaction1, Ct)
            .AsTask();

        long codeB = await typeBInFirstTransaction.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.NotEqual(0, codeB);

        await transaction1.CommitAsync(Ct);

        long resolvedA = await typeAInSecondTransaction.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(codeA, resolvedA);

        await transaction2.CommitAsync(Ct);

        // The snapshot was reset conservatively; a fresh call after commit loads both row names.
        Assert.Equal(codeA, await resolver.GetHashCodeAsync("TypeA", Ct));
        Assert.Equal(codeB, await resolver.GetHashCodeAsync("TypeB", Ct));
    }

    [Fact]
    public async Task RolledBackRegistration_IsNotCachedAndCanBeRegisteredAgain()
    {
        const string schema = "resolver_rollback";
        await PrepareSchemaAsync(schema);

        var repository = CreateProductionRepository(schema);
        var resolver = new OutboxTypeResolver(new OutboxTypeCache(repository), repository);
        using var resolverScope = resolver;

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);

        long rolledBack = await resolver.GetHashCodeAsync("RolledBackType", connection, transaction, Ct);
        await transaction.RollbackAsync(Ct);

        Assert.Equal(0, await CountTypesAsync(schema, "RolledBackType"));

        // If a rollback had left a local cache entry, this would return without writing and the
        // count would stay zero.
        long committed = await resolver.GetHashCodeAsync("RolledBackType", Ct);
        Assert.Equal(rolledBack, committed);
        Assert.Equal(1, await CountTypesAsync(schema, "RolledBackType"));
    }

    [Fact]
    public async Task ConnectionPath_DetectsHashCollisionBeforeUsingTheOtherTypesCode()
    {
        const string schema = "resolver_collision";
        await PrepareSchemaAsync(schema);

        var repository = CreateProductionRepository(schema);
        var resolver = new OutboxTypeResolver(new OutboxTypeCache(repository), repository);
        using var firstScope = resolver;

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);

        long code = await resolver.GetHashCodeAsync("CollisionB", connection, transaction, Ct);

        // Simulate the stored row belonging to another type under the same code.
        await using (var update = new NpgsqlCommand(
            $"""
            UPDATE {Quote(schema)}."outbox__type$"
            SET type_name = 'CollisionA'
            WHERE type_id = @id
            """,
            connection,
            transaction))
        {
            update.Parameters.Add(new NpgsqlParameter("id", code));
            Assert.Equal(1, await update.ExecuteNonQueryAsync(Ct));
        }

        // A new resolver/cache so the local snapshot cannot hide the changed row.
        var freshRepository = CreateProductionRepository(schema);
        var freshResolver = new OutboxTypeResolver(
            new OutboxTypeCache(freshRepository), freshRepository);
        using var secondScope = freshResolver;

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => freshResolver.GetHashCodeAsync("CollisionB", connection, transaction, Ct).AsTask());

        Assert.Contains("'CollisionB'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'CollisionA'", exception.Message, StringComparison.Ordinal);
    }

    private async Task PrepareSchemaAsync(string schema)
    {
        await fixture.DataSource.ExecuteNonQueryAsync(
            $"""
            CREATE SCHEMA IF NOT EXISTS {Quote(schema)};
            """,
            Ct);

        var settings = new PgOutboxTableSettings { DatabaseSchemaName = schema };
        var sql = new SqlOutboxBuilder(settings);
        await fixture.DataSource.ExecuteNonQueryAsync(sql.SqlCreateTypeTable, Ct);
    }

    private ProductionRepository CreateProductionRepository(string schema)
        => new(fixture.DataSource, schema);

    private async Task<long> CountTypesAsync(string schema, string typeName)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT COUNT(*)
            FROM {Quote(schema)}."outbox__type$"
            WHERE type_name = @name
            """,
            connection);
        command.Parameters.Add(new NpgsqlParameter("name", typeName));
        return (long)TestValue.Required((await command.ExecuteScalarAsync(Ct)));
    }

    private static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private sealed class ProductionRepository : IOutboxMsgTypeRepository
    {
        private readonly IOutboxMsgTypeRepository _inner;

        public ProductionRepository(IPgDataSource dataSource, string schema)
        {
            var settings = new PgOutboxTableSettings { DatabaseSchemaName = schema };
            var sql = new SqlOutboxBuilder(settings);
            var reader = new NpgsqlOutboxReader(settings);
            _inner = new OutboxMsgTypeRepository(
                new InsertMsgTypeCommand(dataSource, sql),
                new SelectMsgTypeCommand(dataSource, sql, reader));
        }

        public Task<int> InsertAsync(long id, string typeName, CancellationToken cancellationToken)
            => _inner.InsertAsync(id, typeName, cancellationToken);

        public Task<IReadOnlyCollection<(long id, string typeName)>> SelectAll(CancellationToken cancellationToken)
            => _inner.SelectAll(cancellationToken);

        public Task<int> InsertAsync(
            long id,
            string typeName,
            NpgsqlConnection connection,
            NpgsqlTransaction? transaction,
            CancellationToken cancellationToken)
            => _inner.InsertAsync(id, typeName, connection, transaction, cancellationToken);

        public Task<IReadOnlyCollection<(long id, string typeName)>> SelectAll(
            NpgsqlConnection connection,
            NpgsqlTransaction? transaction,
            CancellationToken cancellationToken)
            => _inner.SelectAll(connection, transaction, cancellationToken);

        public Task<string?> SelectNameAsync(
            long id,
            NpgsqlConnection connection,
            NpgsqlTransaction? transaction,
            CancellationToken cancellationToken)
            => _inner.SelectNameAsync(id, connection, transaction, cancellationToken);
    }

    private sealed class SignallingRepository(IOutboxMsgTypeRepository inner) : IOutboxMsgTypeRepository
    {
        public bool SignalInsert { get; set; }

        public TaskCompletionSource InsertStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> InsertAsync(long id, string typeName, CancellationToken cancellationToken)
            => inner.InsertAsync(id, typeName, cancellationToken);

        public Task<IReadOnlyCollection<(long id, string typeName)>> SelectAll(CancellationToken cancellationToken)
            => inner.SelectAll(cancellationToken);

        public Task<int> InsertAsync(
            long id,
            string typeName,
            NpgsqlConnection connection,
            NpgsqlTransaction? transaction,
            CancellationToken cancellationToken)
        {
            Task<int> result = inner.InsertAsync(id, typeName, connection, transaction, cancellationToken);
            if (SignalInsert) InsertStarted.TrySetResult();
            return result;
        }

        public Task<IReadOnlyCollection<(long id, string typeName)>> SelectAll(
            NpgsqlConnection connection,
            NpgsqlTransaction? transaction,
            CancellationToken cancellationToken)
            => inner.SelectAll(connection, transaction, cancellationToken);

        public Task<string?> SelectNameAsync(
            long id,
            NpgsqlConnection connection,
            NpgsqlTransaction? transaction,
            CancellationToken cancellationToken)
            => inner.SelectNameAsync(id, connection, transaction, cancellationToken);
    }
}
