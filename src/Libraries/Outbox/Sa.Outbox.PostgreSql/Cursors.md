# Find a lagging consumer group

[← Sa.Outbox.PostgreSql](Readme.md) · [Русский](Cursors-ru.md)

`Offset` tracks the `msg_seq` reached by the task loader. Delivery confirmation comes later. For the `orders` key from the [DI example](QuickConfig.md), start with a lightweight read of existing offsets.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.PostgreSql;

var cursors = host.Services.GetRequiredKeyedService<IOutboxCursorManager>("orders");
var billing = await cursors.GetAsync(42, "billing", ct);
if (billing is not null)
    Console.WriteLine($"{billing.Offset} {billing.UpdatedAt}");

var query = new OutboxCursorQuery { TenantId = 42 };
await foreach (var row in cursors.EnumerateAsync(query, ct))
    Console.WriteLine($"{row.ConsumerGroup} {row.Offset}");
```

`GetAsync` returns `null` for a missing cursor. Use `EnumerateAsync(ct)` for all tenants. Reads never create or advance offsets.

## Inspect one group

```csharp
var details = query with
{
    IncludeMessageCount = true,
    IncludeTaskCount = true,
    IncludeLagAge = true,
    IncludeSequenceBounds = true
};
var state = await cursors.GetAsync(42, "billing", details, ct);
if (state is not null)
{
    Console.WriteLine($"{state.PendingMessageCount} / {state.PendingTaskCount}");
    Console.WriteLine($"{state.OldestPendingMessageAge} / {state.OldestPendingTaskAge}");
    Console.WriteLine($"{state.FirstAvailableSequence} .. {state.LastAvailableSequence}");
    Console.WriteLine($"{state.FirstAvailableSequence}..{state.LastAvailableSequence}");
}
```

- Rising `PendingMessageCount` points to eligible messages beyond the offset. Sequence subtraction cannot give an exact count.
- Rising `PendingTaskCount` calls for checking handlers, leases and scheduled retries. Task age starts at task creation.
Bounds cover active messages. Sequence gaps do not prove loss. Use `TrackLosses()` for retirement summaries.

## Lower bound for task searches

Each PostgreSQL provider instance keeps a local `task_id` bound in the lock key cache for up to 1,024 tenant and group pairs. The stored `msg_seq` cursor still controls message loading. Eviction or a process restart lets the next search start from the beginning of history.

The loader calculates the bound on the first eligible poll. It then refreshes the bound when the group's stored `msg_seq` has advanced since the last calculation, at most once every eight polls. Progress by another instance counts. Changes to the global task sequence alone do not trigger this refresh.

After 30 seconds the next eligible poll reconfirms the bound, even if it is at the head, the offset is unchanged and no delayed retries remain. This also removes stale IDs when another instance completes tasks. The refreshed bound becomes available after commit. There is no background timer or delay in `IOutboxReader`.

After three consecutive empty rents for a tenant and group, the provider can check for work with one read-only query. This requires a positive bound at the last observed task sequence value and an unchanged group offset. PostgreSQL verifies the sequence generation, value and offset, then checks for new messages, rentable tasks at or above the bound and any cached IDs below it. The same rent filters cover due retries, replay and expired leases. The provider skips loading and renting only if the query returns a row confirming there is no work and the local checks still hold. Otherwise the same poll uses the regular loader and rent. Renting work resets the count.

By default, up to 64 delayed `Retry` IDs can stay below it. The first ID that does not fit remains in the inclusive main range. Other unfinished tasks (`Pending`, `Processing`, `Postpone`, `Warn` and due retries) stop further advancement.

Configure the limit at provider registration. It applies separately to each tenant and group pair. Use `Postgres:MaxCachedRetryIds` with `FromConfiguration`, or `MaxCachedRetryIds` in the section bound by `WithOutboxSettingsFromConfiguration`. In code:

```csharp
pg.WithOutboxSettings((_, settings) => settings.ConsumeSettings.MaxCachedRetryIds = 200);
```

Set the limit to `0` to keep all retries in the main scan. Negative values are rejected. This setting does not cap the queue or batch size. With 200 delayed retries and a limit of 64, the remaining 136 stay in the main scan even without new publications. Larger limits can increase memory use and the size of the ID array sent to PostgreSQL.

When renting, PostgreSQL checks the cached IDs first and fills the remaining slots from the main range in the same statement. Both branches use the same filters and `FOR UPDATE SKIP LOCKED`. Available tasks are returned in ascending ID order. Each instance checks the current database state. When another instance rents an old retry, the ID stays in the list until completion or removal so an expired lease can be recovered.

Loaders serialize on the group key. The loader samples the task sequence before reading `pg_locks`. It defers a refresh if it sees the tenant's replay lock. Otherwise a fresh READ COMMITTED snapshot includes already committed inserts. The bound never exceeds the sampled ID, even for an empty queue. The cache advances after COMMIT.

The optimization assumes provider-managed inserts and an increasing sequence with `CACHE 1 NO CYCLE`. Unsupported sequence settings disable the optimization. Use replay to allocate a new ID for redelivery. Manual inserts with old IDs, resetting the sequence with `setval` and directly reopening completed rows in SQL bypass this protection.

## Task floor benchmark before the idle check

A is `4efd5521`, B is `b484dc3b`. Both clients waited 10 ms after empty reads. PostgreSQL 15.19, 2 million historical tasks, 2 tenants × 2 parts, 4 readers and 3 concurrent publishers. Each run sent 120,000 JSON messages of 3,000 bytes in 144 COPY batches of 1–5,000, reading up to 4,096 at a time. The 64 deferred retries across the queue used three pairs AB, BA, AB. The 256 retries used one pair BA. Rates use total elapsed time and p95 pools all nonempty batches. SQL counts average pg_stat_statements calls per run excluding the observer, session and transaction control.

| Retries | Version | Publish msg/s | Through ACK msg/s | Read p95 ms | ACK p95 ms | SQL calls | Probes per 1,000 reads |
|---:|:---:|---:|---:|---:|---:|---:|---:|
| 64 | A | 3754 | 2926 | 7045 | 2121 | 2704 | 119.32 |
| 64 | B | 4589 | 3156 | 4506 | 1406 | 3232 | 57.19 |
| 256 | A | 2656 | 1856 | 8734 | 2305 | 5499 | 123.30 |
| 256 | B | 3740 | 2292 | 4517 | 1834 | 3526 | 48.48 |

`SqlTaskFloor` accounted for at most 0.31% of total SQL execution time. Throughput varied widely on a shared disk. With 64 retries the mean empty read count increased from 289 to 379 per run. The reduction in probes per 1,000 reads was consistent. These runs do not establish a reliable ACK speedup.

Idle measurements used one 33-second run per version after warm-up. All four routes had caught up to the high watermark and each held 64 deferred retries. Database container CPU uses cgroup counters with 100% representing one core.

| Version | Empty reads/s | SQL/s | SQL per 1,000 reads | Probes/s | DB CPU % | DB CPU ms per 1,000 reads |
|:---:|---:|---:|---:|---:|---:|---:|
| A | 212.75 | 1090.30 | 5124.73 | 26.54 | 148.12 | 6962.01 |
| B | 188.11 | 940.65 | 5000.64 | 0.12 | 149.37 | 7940.53 |

Idle probes fell from 876 to 4 in 33 seconds. Each empty read still required about five SQL statements, so the reduction per 1,000 reads was 2.4%. This sample showed no reduction in overall database CPU.
