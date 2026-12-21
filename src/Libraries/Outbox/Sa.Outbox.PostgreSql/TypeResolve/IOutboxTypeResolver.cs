using Npgsql;

namespace Sa.Outbox.PostgreSql.TypeResolve;

internal interface IOutboxTypeResolver
{
    /// <summary>
    /// Resolves a type name to its stored Murmur3 code. The common case is served synchronously
    /// from the loaded snapshot and allocates nothing; the insert/retry path is a cold fallback.
    /// </summary>
    ValueTask<long> GetHashCodeAsync(string typeName, CancellationToken cancellationToken);

    /// <summary>
    /// Cold-path resolution that uses the caller's open connection/transaction instead of
    /// opening a second pooled connection while the first one is held.
    /// </summary>
    ValueTask<long> GetHashCodeAsync(string typeName, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken);

    ValueTask<string> GetTypeNameAsync(long typeHashCode, CancellationToken cancellationToken);
}
