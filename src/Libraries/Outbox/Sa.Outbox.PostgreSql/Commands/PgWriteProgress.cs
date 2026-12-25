using Npgsql;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSql.Commands;

/// <summary>Tracks the point after which losing a response makes a retry ambiguous.</summary>
internal sealed class PgWriteProgress
{
    internal int? SerializationIndex { get; set; }
    internal bool CopyStarted { get; set; }
    internal bool AwaitingConfirmation { get; set; }
    internal ulong? ConfirmedCount { get; set; }

    internal bool CanRetry(Exception error, int attempt)
        => !AwaitingConfirmation && SerializationIndex is null && error is NpgsqlException { IsTransient: true };

    internal OutboxWriteResult[] Failure(int count, Exception error)
    {
        if (ConfirmedCount is { } written) return OutboxWriteResult.FromCount(count, written);
        if (AwaitingConfirmation && !IsDefiniteRefusal(error))
            return OutboxWriteResult.All(count, OutboxPublishStatus.Unknown, error);

        if (SerializationIndex is { } index)
        {
            var results = OutboxWriteResult.PreparationFailed(count, index, error);
            for (int i = 0; i < index; i++) results[i] = new(OutboxPublishStatus.Rejected, error, OutboxRejectionReason.StorageRejected);
            return results;
        }

        return OutboxWriteResult.All(count, OutboxPublishStatus.Rejected, error,
            CopyStarted ? OutboxRejectionReason.StorageRejected : OutboxRejectionReason.NotAttempted);
    }

    private static bool IsDefiniteRefusal(Exception error)
        => error is PostgresException pg && (pg.SqlState.StartsWith("23", StringComparison.Ordinal)
            || pg.SqlState.StartsWith("22", StringComparison.Ordinal) || pg.SqlState is "40001" or "40P01");
}
