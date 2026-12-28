# Find messages and diagnose delays

[← Sa.Outbox.PostgreSql](Readme.md) · [Русский](Tracking-ru.md)

## Tracking (read-only)

`IPgOutboxMessageTracker` answers "what happened to the message I published" without raw SQL. The
provider registers it for you — keyed by the outbox `scopeKey`, plus an unkeyed registration for the
default key:

```csharp
IPgOutboxMessageTracker tracker = serviceProvider.GetRequiredService<IPgOutboxMessageTracker>();

IReadOnlyList<PgOutboxMessageTrace> traces = await tracker.GetAsync(
    payloadId: orderId,
    tenantId: 1,
    part: "orders",                                  // optional partition narrowing
    fromDate: DateTimeOffset.UtcNow.AddDays(-2),     // the default window is 7 days
    cancellationToken: ct);

foreach (PgOutboxMessageTrace trace in traces)
{
    Console.WriteLine($"seq={trace.MsgSeq} loaded={trace.IsLoaded}");

    foreach (PgOutboxDeliveryState delivery in trace.Deliveries)   // one per consumer group
    {
        Console.WriteLine(
            $"  {delivery.ConsumerGroup}: {delivery.StatusCode} attempt={delivery.Attempt} " +
            $"terminal={delivery.IsTerminal} stuck={delivery.IsStuck} " +
            $"error={delivery.ErrorType}: {delivery.ErrorMessage}");
    }
}

// The attempt timeline (finished deliveries only) from __log$:
IReadOnlyList<PgOutboxDeliveryAttempt> history = await tracker.GetHistoryAsync(
    payloadId: orderId, tenantId: 1, consumerGroup: "orders_group");

// A message published with a caller-supplied trace id (see AddMetadata):
IReadOnlyList<PgOutboxMessageTrace> traced = await tracker.GetByTraceIdAsync(
    traceId: orderTraceId, tenantId: 1, cancellationToken: ct);
```

`GetByTraceIdAsync` is the direct answer to "what happened to the message I just published" when
the publish side supplied a trace id: every message carrying that id, each with one state per
consumer group. A trace id is not necessarily unique per message — a bulk publish or a request
activity stamps one id on every message it produces — so the result can contain several messages in
publish order. The read is capped at `TrackingLimits.MaxRows` rows (one row per message and group)
and fails rather than truncating when a trace is larger; use `SearchAsync` with
`PgOutboxTaskQuery.TraceId` and page through the tasks when the trace can be big. An empty `Guid` is
rejected because it is the value of a row written before the trace-id schema upgrade.
`PgOutboxMessageTrace.TraceId` carries the id in every other tracking result as well.

What the result means:

| Field | Meaning |
|---|---|
| `Deliveries` empty | stored, but no consumer group has loaded it yet — **not** `Pending` |
| `StatusCode` + `StatusMessage` | the last outcome the consumer reported (`Pending` = loaded, not rented) |
| `Attempt` | `delivery_attempt`; `Postpone` deliberately does not increase it |
| `LockExpiresOn` | when the task becomes rentable again; `null` = no lease taken yet |
| `IsStuck` | `Processing` with an expired lease — a crashed worker, not a failure |
| `IsTerminal` | no further delivery without a manual requeue |
| `ErrorType` / `ErrorMessage` | the `__error$` row; `Warn` does not write one |
| `GetHistoryAsync` | every finished attempt, oldest first — the only view of change over time |

For a page of messages, queue health and support:

```csharp
IReadOnlyList<PgOutboxMessageTrace> page = await tracker.GetManyAsync(orderIds, tenantId: 1, cancellationToken: ct);
IReadOnlyList<PgOutboxStatusCount> counts = await tracker.CountAsync(
    tenantId: 1, consumerGroup: "orders_group", cancellationToken: ct);
if (page.Count > 0)
{
    long msgSeq = page[0].MsgSeq;
    PgOutboxMessageTrace? current = await tracker.GetBySequenceAsync(msgSeq, tenantId: 1, cancellationToken: ct);
    PgOutboxMessagePayload? stored = await tracker.GetPayloadAsync(msgSeq, tenantId: 1, cancellationToken: ct);
}
```

`GetManyAsync` is the same projection with `msg_payload_id = ANY(@ids)`, blank ids dropped and
duplicates collapsed. `CountAsync` returns one row per `(group, status)` with `Count` and `Stuck`
(`Processing` with an expired lease) — the shape a health metric wants, without reading payloads.
`GetPayloadAsync` returns the stored bytes, the payload size and the type name from `__type$`;
deserialize with the same `IOutboxMessageSerializer` the provider uses.

`SearchAsync` is the dashboard query. Its unit is a **task**, not a message — status, attempts and the
lease belong to one consumer group — and it pages by keyset, so a deep page costs the same as the first
*in OFFSET terms*: no skipped rows, just the cursor comparison (the sort itself still covers the whole
window, see below):

```csharp
IReadOnlyList<PgOutboxTaskEntry> failing = await tracker.SearchAsync(new PgOutboxTaskQuery
{
    TenantId = 1,
    ConsumerGroup = "orders_group",
    Statuses = [DeliveryStatusCode.Error501, DeliveryStatusCode.MaximumAttemptsError],
    Limit = 100,
}, ct);

// Next page: pass the cursor of the last entry, never an offset.
if (failing.Count > 0)
{
    var next = await tracker.SearchAsync(new PgOutboxTaskQuery
    {
        TenantId = 1, ConsumerGroup = "orders_group", After = failing[^1].Cursor,
    }, ct);
}
```

An empty `Statuses` collection matches nothing. Ordering is by `msg_seq`, which the task table does not
index — combine a group/status filter with a narrow window on large queues.

Set `TraceId` to page the tasks of one trace instead of collecting it through `GetByTraceIdAsync`:

```csharp
IReadOnlyList<PgOutboxTaskEntry> traced = await tracker.SearchAsync(new PgOutboxTaskQuery
{
    TenantId = 1,
    TraceId = orderTraceId,        // null = every message; Guid.Empty is rejected
    ConsumerGroup = "orders_group",
    Limit = 100,
}, ct);
```

The trace filter is read from the message table, so this query joins it; the other filters stay on
the task table. A trace can cover many messages (a bulk publish or a request activity shares one id),
which is exactly why the paged task view is the right shape for a large trace.

`trace.Stage` is the documented worst-of over the groups that loaded the message: `Failed` if any group
ended in a permanent error, otherwise `InFlight` if any group still has work scheduled, otherwise
`Settled`; `NotLoaded` when no group has taken it yet. Groups that have **not** loaded the message are
invisible to it, so match it against the storage's registry:

```csharp
IReadOnlyList<PgOutboxConsumerGroup> groups = await tracker.GetConsumerGroupsAsync(tenantId: 1, ct);
IReadOnlyList<string> missing = trace.GetMissingGroups(groups.Select(g => g.ConsumerGroup));
```

`__offset$.group_offset_seq` also shows how far each group has read: a message whose `msg_seq` is above
a group's offset has not even been handed to that group yet. A registered group that never started has
no offset row at all.
