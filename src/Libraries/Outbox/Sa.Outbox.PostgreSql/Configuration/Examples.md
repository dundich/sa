# Field defaults, serialization and examples

[← Configuration](Readme.md) · [Русский](Examples-ru.md)

## OutboxFieldDefaults

Static class with the default column names used by every `Fields` property. Grouped by the table they belong to:

| Group | Constant | Default value |
|---|---|---|
| Common (message) | `MsgId` | `msg_id` |
| Common (message) | `TenantId` | `tenant_id` |
| Common (message) | `MsgPart` | `msg_part` |
| Common (message) | `MsgPayloadId` | `msg_payload_id` |
| Common (message) | `MsgPayloadType` | `msg_payload_type` |
| Common (message) | `MsgPayload` | `msg_payload` |
| Common (message) | `MsgPayloadSize` | `msg_payload_size` |
| Common (message) | `MsgSeq` | `msg_seq` |
| Common (message) | `MsgTraceId` | `msg_trace_id` |
| Common (message) | `MsgSpanId` | `msg_span_id` |
| Common (message) | `MsgTraceFlags` | `msg_trace_flags` |
| Common (message) | `MsgCreatedAt` | `msg_created_at` |
| TaskQueue (`outbox`) | `TaskId` | `task_id` |
| TaskQueue (`outbox`) | `ConsumerGroup` | `consumer_group` |
| TaskQueue (`outbox`) | `TaskLockExpiresOn` | `task_lock_expires_on` |
| TaskQueue (`outbox`) | `TaskTransactId` | `task_transact_id` |
| TaskQueue (`outbox`) | `MsgSeq` | `msg_seq` |
| TaskQueue (`outbox`) | `TaskCreatedAt` | `task_created_at` |
| Delivery (`__log$`) | `DeliveryId` | `delivery_id` |
| Delivery (`__log$`) | `DeliveryAttempt` | `delivery_attempt` |
| Delivery (`__log$`) | `DeliveryStatusCode` | `delivery_status_code` |
| Delivery (`__log$`) | `DeliveryStatusMessage` | `delivery_status_message` |
| Delivery (`__log$`) | `DeliveryCreatedAt` | `delivery_created_at` |
| Error (`__error$`) | `ErrorId` | `error_id` |
| Error (`__error$`) | `ErrorType` | `error_type` |
| Error (`__error$`) | `ErrorMessage` | `error_message` |
| Error (`__error$`) | `ErrorCreatedAt` | `error_created_at` |
| Type (`__type$`) | `TypeId` | `type_id` |
| Type (`__type$`) | `TypeName` | `type_name` |
| Offset (`__offset$`) | `GroupOffset` | `group_offset` |
| Offset (`__offset$`) | `GroupOffsetSeq` | `group_offset_seq` |
| Offset (`__offset$`) | `GroupUpdatedAt` | `group_updated_at` |

"Common (message)" constants are shared by several tables (the same `msg_id` column exists in the message, task queue, and delivery tables); `MsgSeq` exists on both the message and task queue tables; `ConsumerGroup`, `TenantId`, `TaskId`, `TaskLockExpiresOn`, `TaskTransactId`, `TaskCreatedAt`, and `ErrorId` are shared between the task queue / delivery / offset tables as listed above.

## Serialization

Serialization lives in the core (`Sa.Outbox.Serialization`) and is shared by every provider:

- `IOutboxMessageSerializer` — the contract (`Serialize<T>(Stream, T)` / `Deserialize<T>(Stream)`).
- `JsonOutboxMessageSerializer` — the default, reflection-based UTF-8 JSON (AOT warnings
  `IL2026`/`IL3050` suppressed), registered by `AddSaOutbox` via `TryAddSingleton`.
- `OutboxPayloadCodec` — the pooled-stream byte bridge for providers that store a payload as a
  self-contained array (not used by the PostgreSQL `COPY` path, which streams directly).

When to replace the default: (a) you are publishing with **Native AOT** and want source-generated
JSON (`[JsonSourceGenerationOptions]` + `JsonSerializerContext`) instead of reflection; (b) you need
a non-JSON wire format (e.g. ProtoBuf, MessagePack); (c) you need custom options (naming policy,
polymorphism, converters). Use any of the three `WithMessageSerializer(...)` overloads — see the
`IPgOutboxConfiguration` section — or configure the serializer once at the core level, where it
covers every provider.

## Usage examples

### 1. Custom schema, base table name, and retention

```csharp
services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds
        .Options(ob => ob.Configure(o => o.ConnectionString =
            "Host=localhost;Database=outbox_db;Username=postgres;Password=postgres")))
    .WithOutboxSettings((_, settings) =>
    {
        // schema + all six table names in one call
        settings.TableSettings
            .UseBaseTableName("outbox")
            .WithSchema("my_outbox");

        // fill factors
        settings.TableSettings.TaskQueue.FillFactor = 65;
        settings.TableSettings.Message.FillFactor = 100;

        // partition maintenance
        settings.MigrationSettings
            .RunAsJob()
            .WithExecutionInterval(TimeSpan.FromHours(6));
        settings.MigrationSettings.ForwardDays = 3;

        settings.CleanupSettings
            .RunAsJob();
settings.Partitions.Message.DropAfter(TimeSpan.FromDays(30)).RequireCompletedDeliveries();
        settings.CleanupSettings.ExecutionInterval = TimeSpan.FromHours(4);
    })
);
```

### 2. Disabling background migration

```csharp
services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds.Options(ob => ob.Configure(o => o.ConnectionString = "Host=localhost;Database=outbox_db;Username=postgres;Password=postgres")))
    .WithOutboxSettings((_, settings) =>
    {
        settings.MigrationSettings.AsBackgroundJob = false;  // job is Disable()
        // IPartitionMigrationService stays resolvable — run migrations manually:
        // var migration = host.Services.GetRequiredKeyedService<IPartitionMigrationService>(OutboxScope.DefaultKey);
        // await migration.WaitMigrationAsync(TimeSpan.FromSeconds(30), ct);
    })
);
```

### 3. Minimum offset + custom serializer

```csharp
// your serializer: stateless, parameterless constructor
public sealed class OrderMessageSerializer : IOutboxMessageSerializer
{
    public T? Deserialize<T>(Stream stream) => JsonSerializer.Deserialize<T>(stream);
    public void Serialize<T>(Stream stream, T value) => JsonSerializer.Serialize(stream, value);
}

services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds.Options(ob => ob.Configure(o => o.ConnectionString = "Host=localhost;Database=outbox_db;Username=postgres;Password=postgres")))
    .WithOutboxSettings((_, settings) =>
    {
        // new consumer group starts "from now" — no historical backlog replay
        settings.ConsumeSettings
            .WithMinOffset("cg_order_consumer", DateTimeOffset.UtcNow)
            .WithMinOffset("cg_analytics", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    })
    // sets this provider’s serializer
    .WithMessageSerializer<OrderMessageSerializer>()
);
```

---

Full quick start — see the package readme: [`../Readme.md`](../Readme.md).
