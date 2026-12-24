using Sa.Data.PostgreSql;

namespace Sa.Partitional.PostgreSql;

/// <summary>Inspect a candidate using the supplied transaction. A plan must be read only. Do not commit the transaction.</summary>
public interface IPartitionCleanupGuard
{
    /// <summary>Return an explicit allow decision only when retirement is safe.</summary>
    ValueTask<PartitionCleanupDecision> EvaluateAsync(PartitionCleanupContext context, CancellationToken cancellationToken);
}

/// <summary>One leaf in the current cleanup transaction. QualifiedLeaf is already SQL-quoted.</summary>
public sealed record PartitionCleanupContext(PgTransaction Transaction, string QualifiedLeaf, PartByRangeInfo Partition, bool IsPlan);

/// <summary>Default denies cleanup.</summary>
public readonly record struct PartitionCleanupDecision(bool Allowed, string Reason);

/// <summary>Optional preflight outside the DDL transaction. A positive result still requires a locked guard evaluation.</summary>
public interface IPartitionCleanupPreparation
{
    /// <summary>Prepare dependent tables outside the candidate transaction. Never called during planning.</summary>
    ValueTask EnsureDependenciesAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    /// <summary>Install candidate-specific change tracking in a short transaction before the scan.</summary>
    ValueTask<PartitionCleanupDecision> ArmAsync(PartitionCleanupContext context, CancellationToken cancellationToken);
    /// <summary>Prepare evidence for one candidate. Never called during planning.</summary>
    ValueTask<PartitionCleanupDecision> PrepareAsync(PartitionCleanupContext context, CancellationToken cancellationToken);
    /// <summary>Protect evidence in the DDL transaction before acquiring the exclusive candidate lock.</summary>
    ValueTask<PartitionCleanupDecision> BeforeLockAsync(PartitionCleanupContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(new PartitionCleanupDecision(true, "ready"));
    /// <summary>Best-effort disposal of obsolete proof data after DDL commit.</summary>
    ValueTask ReleaseAsync(uint leafOid, PgTransaction transaction, CancellationToken cancellationToken);
}
