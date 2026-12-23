# Call partition services directly

[← Sa.Partitional.PostgreSql](Readme.md) · [Русский](Services-ru.md)

## Key Types

### <a name="api-manager"></a>IPartitionManager

Main entry point for programmatic partition management:

```csharp
public interface IPartitionManager
{
    Task<PartitionMigrationResult> MigrateAsync();
    Task<PartitionMigrationResult> MigrateAsync(CancellationToken ct);
    Task<PartitionMigrationResult> MigrateAsync(DateTimeOffset[] dates, CancellationToken ct = default);
    Task EnsurePartsAsync(string tableName, DateTimeOffset periodStart, StrOrNum[] partValues, CancellationToken ct = default);
    Task<bool> WaitMigrationAsync(TimeSpan timeout, CancellationToken ct = default);
    Task<int> CleanAsync();
    Task<int> CleanAsync(CancellationToken ct);
    Task<int> CleanAsync(DateTimeOffset toDate, CancellationToken ct = default);
}
```

- [`MigrateAsync()`](#api-manager) — pre-create all missing partitions for today + the forward window
- [`MigrateAsync(dates[])`](#api-manager) — pre-create only for specific dates
- [`EnsurePartsAsync()`](#api-manager) — guarantee a specific partition exists (creates it if missing). It completes when the
  partition exists and reports failures as exceptions; it does **not** return a bool, because a cache miss is not a failure

### <a name="api-migration"></a>IPartitionMigrationService

Resolve this service directly for the one-shot `OnMigrated` signal.

```csharp
public interface IPartitionMigrationService
{
    CancellationToken OnMigrated { get; }
    Task<PartitionMigrationResult> MigrateAsync();
    Task<PartitionMigrationResult> MigrateAsync(CancellationToken ct);
    Task<PartitionMigrationResult> MigrateAsync(DateTimeOffset[] dates, CancellationToken ct = default);
    Task<bool> WaitMigrationAsync(TimeSpan timeout, CancellationToken ct = default);  // true = completed, timeout = false
}
```

A window migration returns `Busy` when the lock wait expires. Explicit dates wait for the lock until cancellation.
`Completed` reports the number of idempotent DDL batches in `ExecutedBatches`. On `TimedOut` some batches may already have committed.
Caller cancellation throws `OperationCanceledException` during both waiting and execution.

- `OnMigrated` is a **one-shot** signal — once a migration completes it stays triggered, answering "has a migration ever completed", not "is one running now".

### <a name="api-cleanup"></a>IPartitionCleanupService

```csharp
public interface IPartitionCleanupService
{
    Task<int> CleanAsync(CancellationToken ct);          // older than DropPartsAfterRetention
    Task<int> CleanAsync(DateTimeOffset toDate, CancellationToken ct);
}
```

Cleanup retires ranges with `to_date <= cutoff`. Drop deletes them and Archive moves them into `ArchiveSchemaName`. A parent with a DEFAULT partition requires ordinary DETACH with an ACCESS EXCLUSIVE lock on the parent. Other parents use DETACH CONCURRENTLY.

### PgPartBy

Partitioning strategy with three predefined values. Both the name and the covered range are computed from the **UTC** calendar:

| Value | Name pattern | Example | Range |
|-------|--------------|---------|-------|
| `PgPartBy.Day` | `y{YYYY}m{MM}d{DD}` | `events__y2026m06d26` | StartOfDay → +1 day |
| `PgPartBy.Month` | `y{YYYY}m{MM}` | `events__y2026m07` | StartOfMonth → +1 month |
| `PgPartBy.Year` | `y{YYYY}` | `events__y2026` | StartOfYear → +1 year |

Additional factory methods:
```csharp
PgPartBy.FromRange(PartByRange.Day);   // from PartByRange enum (falls back to Day)
PgPartBy.FromPartName("root");         // from a partition name; null/unknown => Part.Root
```

### StrOrNum

Discriminated union for list partition keys — supports both string and numeric values:

```csharp
// Implicit conversions
StrOrNum s = "tenant_a";     // → ChoiceStr
StrOrNum n = 42L;            // → ChoiceNum

// Pattern matching
result.Match(
    onChoiceStr: v => Console.WriteLine($"String: {v}"),
    onChoiceNum: v => Console.WriteLine($"Number: {v}")
);

// Formatting
s.ToFmtString();             // "s:tenant_a"
StrOrNum.FromFmtStr("n:42"); // → ChoiceNum(42)
StrOrNum.TryFromFmtStr("n:x", out _);  // false — strict counterpart, no fallback
```

- Supported implicit conversions: `string`, `int`, `long`, `short`.
- A string payload is **escaped** in the `s:`/`n:` protocol: `,` and `\` are backslash-escaped, so a key like `"EU,west"` survives the round-trip through the cache table's `part_values` column. A malformed `n:` value falls back to `ChoiceStr` with the raw text; use `TryFromFmtStr` to detect the corruption.
- The explicit numeric conversions are lossy by design: `(long)"abc"` is `0`, and `(long)42L` stringifies through the invariant culture.

## Naming Conventions

Partitions follow predictable naming patterns (separator defaults to `"__"`):

| Component | Pattern | Example |
|-----------|---------|---------|
| Range (day) | `{table}{sep}y{YYYY}m{MM}d{DD}` | `events__y2026m06d26` |
| Range (month) | `{table}{sep}y{YYYY}m{MM}` | `events__y2026m07` |
| Range (year) | `{table}{sep}y{YYYY}` | `events__y2026` |
| List (nested) | `{table}{sep}{val1}{sep}{val2}` | `orders__RU__Moscow` |
| List + range leaf | `{table}{sep}{val1}...{sep}y{YYYY}m{MM}d{DD}` | `orders__RU__y2026m06d26` |
| Cache table | `{table}{sep}{postfix}` | `events__part$` |
| Catch-all | `{table}{sep}def$` | `orders__def$` |

**Constraints and guarantees:**

- Identifiers must fit **63 bytes** of UTF-8, not 63 characters. `Build()` rejects a too-long schema, root-table or cache-table name; a too-long partition name throws when its DDL is generated (key values are only known then).
- A key value must not contain the separator: `["a__b"]` and `["a", "b"]` would otherwise collapse onto one table name.
- All identifiers and literals are quoted and escaped, so a key holding `"` or `'` cannot terminate them and append SQL.
- Schemas are auto-created via `CREATE SCHEMA IF NOT EXISTS`.
- Child partitions use `PARTITION OF parent FOR VALUES FROM (...) TO (...)` (range) or `FOR VALUES IN (...)` (list). Range bounds are integers for a `bigint` key and quoted timestamps/dates for a timestamp/date key.
- After each range partition is created, a row is written into the cache table (`id`, `root`, `part_values`, `part_by`, `from_date`, `to_date`). The insert is an upsert (`ON CONFLICT (id) DO UPDATE`), so a partition re-created on a date whose earlier incarnation was archived becomes visible to the cache and to cleanup again (`archived` is reset to `FALSE`).

### Keeping identifiers under 63 bytes

A generated partition name is `root + separator + values + separator + range suffix`. The error message
breaks that down, reports how many bytes are over the limit, and names the levers:

| Lever | Effect |
|---|---|
| `WithPartSeparator("_")` | shrinks every separator in every partition name |
| shorter table/root name | removes bytes from every name and from the cache table |
| shorter key values (e.g. numeric tenant ids) | removes the value contribution |
| `WithPartTablePostfix("meta$")` | shrinks **only** the cache table name, not partition names |

Practical rules: prefer numeric ids over long strings for list keys, keep table names short, and do
not build deep list hierarchies from long values. A name the *library derives itself* (the adoption
backup `{table}{sep}backup$` and the archived-copy replacements `{name}{sep}prev$N`) is trimmed to
make room for its own suffix; every name built from a user-declared table name and key values is
never truncated silently — it fails with the byte breakdown instead.

#### Overflow callback

If the values cannot be shortened, supply a replacement name with `WithLongPartitionName`. It is
called **only** when the regular name exceeds 63 bytes — short names are never rewritten:

```csharp
using System.Security.Cryptography;
using System.Text;

schema.AddTable("orders", /* ... */)
    .PartByRange(PgPartBy.Day, "created_at")
    .WithLongPartitionName(ctx =>
    {
        string token = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(ctx.IdealName)))[..26].ToLowerInvariant();

        return $"{ctx.RootTableName}__h${token}"
             + (ctx.RangeSuffix is null ? string.Empty : $"__{ctx.RangeSuffix}");
    });
```

- Called for intermediate list levels and `DEFAULT` partitions too (`ctx.IsDefaultPartition`).
- Must be a pure function: same context → same name on every host and restart.
- Result must be a bare name of at most 63 UTF-8 bytes; the library validates it.
- Uniqueness is the callback's responsibility. A hash of `ctx.IdealName` is the usual approach;
  make sure the result fits even when the root name is long (otherwise fall back to `p_<hash>`).
- The cache-table name is not affected — use `WithPartTablePostfix` for it; the root name itself
  cannot be replaced.
