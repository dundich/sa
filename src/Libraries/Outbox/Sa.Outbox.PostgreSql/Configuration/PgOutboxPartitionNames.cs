using Sa.Partitional.PostgreSql;
using System.Text;

namespace Sa.Outbox.PostgreSql.Configuration;

/// <summary>
/// The 63-byte identifier budget of an Outbox partition name.
/// </summary>
/// <remarks>
/// <para>
/// The partitions are created by <c>Sa.Partitional.PostgreSql</c>, which composes a leaf name as
/// <c>table{sep}v1{sep}v2{sep}dateSuffix</c> and refuses a name over PostgreSQL's 63-byte limit. The
/// Outbox supplies that name from three inputs an operator controls independently — the base table
/// name, the consumer group id and the message part name — so the budget has to be checked where those
/// inputs are known, with a message that names the one that does not fit. Without this the first
/// failing DDL is a delivery-log partition, i.e. it fires on the first *failed* delivery, long after
/// startup and exactly when the system is already having a bad day.
/// </para>
/// <para>
/// The separator and the suffix length are not copied by hand: the separator is the partitional
/// default (pinned by a test that reads it back from the built table settings), and the suffix is
/// rendered by <see cref="PgPartBy"/> itself.
/// </para>
/// </remarks>
internal static class PgOutboxPartitionNames
{
    internal static string RequireName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '$' or '-'))
                throw new ArgumentException("Outbox partition names allow only A-Z, a-z, 0-9, _, $ and -.", nameof(name));
        }
        return name;
    }

    internal static string RequireKey(string key, bool useDefaultPartition)
    {
        if (RequireName(key).Contains(Separator, StringComparison.Ordinal))
            throw new ArgumentException($"Partition keys cannot contain the separator '{Separator}'.", nameof(key));
        if (useDefaultPartition && key == "def$")
            throw new ArgumentException("Partition key 'def$' is reserved for the DEFAULT partition.", nameof(key));
        return key;
    }

    /// <summary>PostgreSQL truncates identifiers to 63 <b>bytes</b> (UTF-8).</summary>
    public const int MaxIdentifierBytes = 63;

    /// <summary>
    /// Separator between the parts of a partition name. Must equal
    /// <see cref="PgOutboxTableSettings.Defaults.SqlPartSeparator"/> — the Outbox never configures a
    /// custom one, and <c>PgOutboxPartitionNameBudgetTests.Separator_MatchesThePartitionalDefault</c>
    /// asserts the two agree with what <c>Sa.Partitional.PostgreSql</c> actually uses.
    /// </summary>
    public const string Separator = PgOutboxTableSettings.Defaults.SqlPartSeparator;

    private static readonly int DayBytes = SuffixBytes(PgPartBy.Day);
    private static readonly int MonthBytes = SuffixBytes(PgPartBy.Month);
    private static readonly int YearBytes = SuffixBytes(PgPartBy.Year);

    private static int SuffixBytes(PgPartBy period) => Encoding.UTF8.GetByteCount(period.Fmt(DateTimeOffset.UnixEpoch));

    internal static void ValidateRoot(string name, int keyCount, PgPartBy period)
    {
        if (ValueBudget(RequireName(name), keyCount, period) < keyCount)
            throw new ArgumentException($"Table '{name}' leaves too little room for a 63-byte partition name.", nameof(name));
    }

    /// <summary>
    /// Bytes available for the partition key values of a leaf of <paramref name="tableName"/>.
    /// </summary>
    /// <param name="tableName">The unqualified table name, as configured.</param>
    /// <param name="valueCount">How many partition key values the leaf carries.</param>
    /// <param name="period">The range suffix, daily by default.</param>
    public static int ValueBudget(string tableName, int valueCount, PgPartBy? period = null)
        => MaxIdentifierBytes
           - Encoding.UTF8.GetByteCount(tableName)
           - (valueCount + 1) * Encoding.UTF8.GetByteCount(Separator)
           - (period == PgPartBy.Month ? MonthBytes : period == PgPartBy.Year ? YearBytes : DayBytes);

    /// <summary>
    /// Throws when the partition key values of <paramref name="tableName"/> would produce a name over
    /// PostgreSQL's limit, naming the value that does not fit.
    /// </summary>
    /// <param name="tableName">The unqualified table name, as configured.</param>
    /// <param name="what">
    /// What the values are, in the caller's terms — <c>"consumer group"</c>, <c>"message part"</c>.
    /// </param>
    /// <param name="values">The partition key values, in the order the name joins them.</param>
    /// <param name="period">The range suffix, daily by default.</param>
    /// <param name="useDefaultPartition">Whether the table has a DEFAULT leaf at each level.</param>
    /// <exception cref="InvalidOperationException">The composed name would be truncated by PostgreSQL.</exception>
    public static void EnsureFits(string tableName, string what, ReadOnlySpan<string> values, PgPartBy? period = null,
        bool useDefaultPartition = false)
    {
        int budget = ValueBudget(RequireName(tableName), values.Length, period);
        int needed = 0;

        foreach (string value in values)
            needed += RequireKey(value, useDefaultPartition).Length;

        if (needed <= budget) return;

        int overhead = MaxIdentifierBytes - budget;

        string detail = values.Length == 1
            ? $"'{values[0]}'"
            : string.Join(", ", values.ToArray().Select(v => $"'{v}' ({Encoding.UTF8.GetByteCount(v)} bytes)"));

        throw new InvalidOperationException(
            $"The partition name of table '{tableName}' would be {overhead + needed} bytes, over "
            + $"PostgreSQL's {MaxIdentifierBytes}-byte identifier limit. '{tableName}', "
            + $"{values.Length + 1} separators '{Separator}' and the range suffix take {overhead} bytes, "
            + $"leaving {budget} for the partition key values ({what}), which take {needed}: {detail}. "
            + "Shorten them or configure a shorter base table name.");
    }
}
