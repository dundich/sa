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

After 30 seconds the next eligible poll can refresh the bound even if the offset is unchanged or fewer than eight polls have run. This removes stale IDs when another instance completes tasks. The loader skips the query when the bound already covers the sampled high and there are no cached IDs. There is no background timer or delay in `IOutboxReader`. Each rent still checks due retries and expired leases.

By default, up to 64 delayed `Retry` IDs can stay below it. The first ID that does not fit remains in the inclusive main range. Other unfinished tasks (`Pending`, `Processing`, `Postpone`, `Warn` and due retries) stop further advancement.

Configure the limit at provider registration. It applies separately to each tenant and group pair. Use `Postgres:MaxCachedRetryIds` with `FromConfiguration`, or `MaxCachedRetryIds` in the section bound by `WithOutboxSettingsFromConfiguration`. In code:

```csharp
pg.WithOutboxSettings((_, settings) => settings.ConsumeSettings.MaxCachedRetryIds = 200);
```

Set the limit to `0` to keep all retries in the main scan. Negative values are rejected. This setting does not cap the queue or batch size. With 200 delayed retries and a limit of 64, the remaining 136 stay in the main scan even without new publications. Larger limits can increase memory use and the size of the ID array sent to PostgreSQL.

When renting, PostgreSQL checks the cached IDs first and fills the remaining slots from the main range in the same statement. Both branches use the same filters and `FOR UPDATE SKIP LOCKED`. Available tasks are returned in ascending ID order. Each instance checks the current database state. When another instance rents an old retry, the ID stays in the list until completion or removal so an expired lease can be recovered.

Loaders serialize on the group key. The loader samples the task sequence before reading `pg_locks`. It defers a refresh if it sees the tenant's replay lock. Otherwise a fresh READ COMMITTED snapshot includes already committed inserts. The bound never exceeds the sampled ID, even for an empty queue. The cache advances after COMMIT.

The optimization assumes provider-managed inserts and an increasing sequence with `CACHE 1 NO CYCLE`. Unsupported sequence settings disable the optimization. Use replay to allocate a new ID for redelivery. Manual inserts with old IDs, resetting the sequence with `setval` and directly reopening completed rows in SQL bypass this protection.
