using Npgsql;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSql.Publication;

/// <summary>Creates publication options for caller-owned PostgreSQL transactions.</summary>
public static class PgOutboxPublishOptions
{
    /// <summary>Enlists writes in the transaction. The caller owns commit, rollback and disposal.</summary>
    public static OutboxPublishOptions InTransaction(NpgsqlTransaction transaction, Guid traceId = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return new(traceId, transaction);
    }
}
