using Npgsql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSql.Partitional;

/// <summary>Keep primary delivery evidence until its original leaves active storage.</summary>
internal sealed class PrimaryTaskRetention(PgOutboxTableSettings settings, OutboxRetirementGuard messages,
    IPartitionCleanupGuard? completion) : IPartitionCleanupGuard
{
    public async ValueTask<PartitionCleanupDecision> EvaluateAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
    {
        if (completion != null)
        {
            var decision = await completion.EvaluateAsync(context, cancellationToken).ConfigureAwait(false);
            if (!decision.Allowed) return decision;
        }

        // The retiring task leaf is locked during execution. Compare actual identities because
        // different calendars, delayed creation and blocked message leaves defeat age alone.
        var (tx, leaf, _, _) = context;
        await using var cmd = new NpgsqlCommand($"""
            SELECT EXISTS(
                SELECT FROM {leaf} t JOIN {settings.GetQualifiedMsgTableName()} m ON {messages.Identity("t", "m")}
                WHERE t.{settings.TaskQueue.Fields.ParentTaskId} IS NULL)
            """, tx.Connection, tx.Transaction);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is false
            ? new(true, "complete")
            : new(false, "message_still_active");
    }
}
