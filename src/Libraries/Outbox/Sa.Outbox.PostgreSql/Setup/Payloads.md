# Serialize payloads and handle poison messages

[← Setup walkthrough](Readme.md) · [Русский](Payloads-ru.md)

## Message Serialization

`IOutboxMessageSerializer` lives in the core (`Sa.Outbox.Serialization`); the core registers
`JsonOutboxMessageSerializer` (UTF-8 JSON) as the fallback, so this section is optional. A serializer
set here is registered **for this provider key**: another provider keeps its own one (or the
container-level one), so a container with several providers can hold different codecs side by side.
Configure it at the core level (`AddSaOutbox(b => b.WithMessageSerializer(...))`) when every provider
should share one.

Where inside `AddSaOutboxUsingPostgreSql`:

```csharp
.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithMessageSerializer(OrderSerializer.Instance)   // singleton instance
    // .WithMessageSerializer<MySerializer>()                   // DI-resolved singleton
    // .WithMessageSerializer(sp => new MySerializer(sp.GetRequiredService<MyOptions>()))  // factory
)
```

During deserialization, `JsonException`, `InvalidDataException` and `FormatException` identify malformed messages for the poison handler. If your codec uses another exception for invalid bytes, wrap it in `InvalidDataException`. Other failures, including missing AOT metadata and I/O errors, abort the rent without moving the task to status 508.

### AOT-friendly serializer

For Native AOT, avoid reflection-based serialization:

```csharp
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(OrderCreated))]
public partial class OrderJsonContext : JsonSerializerContext { }

public class OrderSerializer : IOutboxMessageSerializer
{
    public T? Deserialize<T>(Stream stream) => typeof(T) switch
    {
        Type t when t == typeof(OrderCreated) =>
            (T?)(object?)JsonSerializer.Deserialize(stream, OrderJsonContext.Default.OrderCreated),
        _ => throw new NotSupportedException(typeof(T).FullName)
    };

    public void Serialize<T>(Stream stream, T value)
    {
        if (typeof(T) == typeof(OrderCreated))
            JsonSerializer.Serialize(stream, (OrderCreated)(object)value!, OrderJsonContext.Default.OrderCreated);
        else
            throw new NotSupportedException(typeof(T).FullName);
    }
}
```

## Poison Handler (permanent failures)

`__error$` and the task row already persist every terminal failure, so the provider does not need a
dead-letter queue. If the application needs its own sink — forward the payload to another queue,
object storage, or raise an alert — register `IPgOutboxPoisonHandler`:

```csharp
.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithPoisonHandler<MyPoisonHandler>()                              // DI-resolved
    // .WithPoisonHandler(new MyPoisonHandler())                       // instance
    // .WithPoisonHandler(sp => new MyPoisonHandler(sp.GetRequiredService<MyStore>()))
)
```

The handler receives `PgOutboxPoisonMessage`: `OutboxId`, `TaskId`, `PayloadId`, `TraceId`,
`PayloadType`, `ConsumerGroup`, `TenantId`, `Part`, `Attempt`, `StatusCode`, `StatusMessage`,
`Exception`, and the original payload bytes read from PostgreSQL.

It is called for every `Error`/`Error5xx` and for `MaximumAttemptsError`, **before** the task is
finalized, and its return value selects the strategy:

| Return | Result |
|---|---|
| `PgOutboxPoisonAction.Default` | keep the built-in persistence: `__error$` row + task finalized with `error_id` |
| `PgOutboxPoisonAction.Handled` | the handler owns the error record: `__error$` is skipped; the task is still finalized as `Error`/`MaximumAttemptsError` with `error_id = NULL` |
| throw | the batch is not finalized, the task stays `Processing`, its lock expires and it is re-rented, so the handler runs again (at-least-once) |

If the handler cancels its own operation during confirmation before the tenant deadline,
`DeliveryProcessor` reports an `InvalidOperationException` with the original cancellation
in `InnerException`. Caller cancellation stops the cycle. A tenant timeout stops only that tenant.

The default `NoOpPgOutboxPoisonHandler` returns `Default`, which keeps the previous behaviour.

### `Handled` with an empty handler

Returning `Handled` and doing nothing is a **drop that leaves only the skeleton behind**:

| Item | Result |
|---|---|
| `__error$` | not written |
| `__log$` (delivery log) | a row is still written: status `Error`/`508`, `status_message`, `payload_id`, group, tenant, `task_id`, `transact_id`, `error_id = NULL` |
| `task$` | terminal `Error`/`Error5xx`/`508`, `error_id = NULL`, `delivery_attempt + 1`, `lock_expires_on` updated |
| `msg$` | the payload row stays unchanged |
| re-delivery | none — `Error` is not in the rent status set |

The payload is therefore not lost physically: it can still be found through `task$`/`__log$` by
`msg_payload_id` and then through `msg$` by `msg_id`, until cleanup drops the partition. What is lost
is the error record: no exception type or stack in `__error$`, and `status_message` holds only the text
the consumer passed to `Error(...)`.

| Handler result | `__error$` | `task$` | Retry | Data |
|---|---|---|---|---|
| `Default` | written (de-duplicated) | `Error`, `error_id` | no | payload in `msg$`, error in `__error$` |
| `Handled` + own store | no | `Error`, `error_id = NULL` | no | payload owned by the handler |
| `Handled` + nothing | no | `Error`, `error_id = NULL` | no | payload only in `msg$`/`__log$` until cleanup |
| throw | no | stays `Processing` | yes, after the lock expires | payload in `msg$` |

Return `Handled` only after the sink succeeded. If the write failed, either `throw` (the task stays
claimable and the handler runs again) or return `Default` (the provider writes `__error$`).
