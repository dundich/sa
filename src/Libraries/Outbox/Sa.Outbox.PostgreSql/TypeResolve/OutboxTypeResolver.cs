using Npgsql;
using Sa.Extensions;
using Sa.Outbox.PostgreSql.Services;

namespace Sa.Outbox.PostgreSql.TypeResolve;

internal sealed class OutboxTypeResolver(
    IOutboxTypeCache cache,
    IOutboxMsgTypeRepository repository) : IOutboxTypeResolver, IDisposable
{
    /// <summary>
    /// Serializes the cold insert path.
    /// </summary>
    /// <remarks>
    /// Deliberately not disposed: the resolver is a singleton and a hot-path caller may hold or be
    /// waiting on this gate when the container tears its singletons down, at which point
    /// <c>Release</c> throws <see cref="ObjectDisposedException"/> and fails a publish that was
    /// otherwise fine. A <see cref="SemaphoreSlim"/> without a wait handle owns no unmanaged
    /// resource, so leaving it to the GC is safe.
    /// </remarks>
    private readonly SemaphoreSlim _insertLock = new(1, 1);

    /// <summary>
    /// Satisfies CA1001's requirement for the gate above; it intentionally does nothing.
    /// </summary>
    public void Dispose()
    {
        // See _insertLock: disposing the semaphore could break a concurrent caller mid-publish.
    }

    public ValueTask<long> GetHashCodeAsync(string typeName, CancellationToken cancellationToken)
    {
        // Hot path: the snapshot is loaded and already knows this type. Returning a ValueTask
        // avoids the Task<long> the async method would allocate even when it completes
        // synchronously — this runs on every publish, poll and lock-renewal.
        if (cache.TryGetCode(typeName, out long cached))
        {
            return new ValueTask<long>(cached);
        }

        return new ValueTask<long>(GetHashCodeSlowAsync(typeName, cancellationToken));
    }

    public ValueTask<long> GetHashCodeAsync(
        string typeName,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetCode(typeName, out long cached))
        {
            return new ValueTask<long>(cached);
        }

        return new ValueTask<long>(GetHashCodeOnConnectionSlowAsync(typeName, connection, transaction, cancellationToken));
    }

    private async Task<long> GetHashCodeOnConnectionSlowAsync(
        string typeName,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        // Deliberately no _insertLock here. The INSERT may wait for another transaction that holds
        // the same type row; waiting while holding the process-wide gate would deadlock with that
        // transaction if it next publishes a different cold type. PostgreSQL's primary key plus
        // ON CONFLICT serializes concurrent registrations without a process-wide lock.
        if (cache.TryGetCode(typeName, out long alreadyCached))
            return alreadyCached;

        long computed = typeName.GetMurmurHash3();
        string? stored = await repository
            .SelectNameAsync(computed, connection, transaction, cancellationToken)
            .ConfigureAwait(false);

        if (stored is not null)
            return ValidateStoredName(typeName, computed, stored);

        await repository
            .InsertAsync(computed, typeName, connection, transaction, cancellationToken)
            .ConfigureAwait(false);

        stored = await repository
            .SelectNameAsync(computed, connection, transaction, cancellationToken)
            .ConfigureAwait(false);

        _ = ValidateStoredName(typeName, computed, stored);

        // Clear the snapshot only; a reload before the caller's transaction commits would not see
        // the new row. The next lookup after commit loads it from the database. Clearing instead of
        // adding locally is what keeps a rolled-back registration from becoming a permanent cache hit.
        await cache.ResetAsync(cancellationToken).ConfigureAwait(false);
        return computed;
    }

    private static long ValidateStoredName(string typeName, long computed, string? stored)
    {
        if (string.Equals(stored, typeName, StringComparison.Ordinal))
            return computed;

        throw new InvalidOperationException(
            $"Outbox message type '{typeName}' hashes to {computed}, which is already registered as '{stored ?? "<missing>"}'.");
    }

    private async Task<long> GetHashCodeSlowAsync(string typeName, CancellationToken cancellationToken)
    {
        long? code = await cache.GetCodeAsync(typeName, cancellationToken).ConfigureAwait(false);

        if (code is not null) return code.Value;

        long computed = typeName.GetMurmurHash3();

        await _insertLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Double-check after acquiring the lock — another thread may have inserted it already.
            long? existing = await cache.GetCodeAsync(typeName, cancellationToken).ConfigureAwait(false);
            if (existing is not null) return existing.Value;

            await repository.InsertAsync(computed, typeName, cancellationToken).ConfigureAwait(false);
            await cache.ResetAsync(cancellationToken).ConfigureAwait(false);

            // ON CONFLICT DO NOTHING does not tell us we won. Two short names can share a
            // Murmur3 value; returning the colliding code would make a consumer deserialize
            // the other type's payload. The hash input stays Type.Name — changing it would
            // split the cursor from rows already stored.
            string? stored = await cache.GetTypeNameAsync(computed, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(stored, typeName, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Outbox message type '{typeName}' hashes to {computed}, which is already registered as '{stored ?? "<missing>"}'.");
            }
        }
        finally
        {
            _insertLock.Release();
        }

        return computed;
    }

    public ValueTask<string> GetTypeNameAsync(long typeHashCode, CancellationToken cancellationToken)
    {
        if (cache.TryGetTypeName(typeHashCode, out string? known) && known is not null)
        {
            return new ValueTask<string>(known);
        }

        return new ValueTask<string>(GetTypeNameSlowAsync(typeHashCode, cancellationToken));
    }

    private async Task<string> GetTypeNameSlowAsync(long typeHashCode, CancellationToken cancellationToken)
    {
        string? typeName = await cache.GetTypeNameAsync(typeHashCode, cancellationToken).ConfigureAwait(false);
        if (typeName != null) return typeName;

        await cache.ResetAsync(cancellationToken).ConfigureAwait(false);

        return await cache.GetTypeNameAsync(typeHashCode, cancellationToken).ConfigureAwait(false) ?? typeHashCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
