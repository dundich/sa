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
