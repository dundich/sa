namespace Sa.Partitional.PostgreSql;

/// <summary>
/// How the cleanup job retires partitions older than the configured retention.
/// </summary>
/// <remarks>
/// Deliberately a plain <c>enum</c> rather than an <c>Enumeration&lt;T&gt;</c> record (like
/// <see cref="PgPartBy"/>): the value is a <i>setting</i>, so it has to bind from the configuration
/// section by name, which the standard binder does for an <c>enum</c> and cannot do for a record with
/// a two-argument constructor. Same reason <see cref="PartByRange"/> is a plain enum.
/// </remarks>
public enum PartCleanupMode
{
    /// <summary>
    /// Drop expired partitions and remove their live registry entries.
    /// </summary>
    Drop = 0,

    /// <summary>
    /// Detach each expired range, move its tree into the archive schema under the same names
    /// and delete its live registry entry in one transaction.
    /// </summary>
    Archive = 1,
}
