using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSql.Partitional;

internal sealed class ProtectedRetirement(OutboxRetirementGuard guard) : IPartitionCleanupGuard, IPartitionCleanupPreparation
{
    public async ValueTask<PartitionCleanupDecision> EvaluateAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
    {
        var decision = await guard.CheckAsync(context, false, !context.IsPlan, cancellationToken).ConfigureAwait(false);
        if (decision.Allowed && !context.IsPlan)
            await guard.FinalizeAsync(context, cancellationToken).ConfigureAwait(false);
        return decision;
    }

    public ValueTask<PartitionCleanupDecision> ArmAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
        => guard.ArmAsync(context, cancellationToken);

    public ValueTask<PartitionCleanupDecision> PrepareAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
        => guard.CheckAsync(context, true, false, cancellationToken);

    public ValueTask<PartitionCleanupDecision> BeforeLockAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
        => guard.ProtectRowsAsync(context, cancellationToken);

    public ValueTask ReleaseAsync(uint leafOid, Sa.Data.PostgreSql.PgTransaction transaction, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;
}
