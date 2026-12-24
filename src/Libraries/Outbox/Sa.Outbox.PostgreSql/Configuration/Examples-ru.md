# Поля, сериализация и примеры

[← Конфигурация](Readme-ru.md) · [English](Examples.md)

## OutboxFieldDefaults

Static-класс с именами колонок по умолчанию, которые используются каждым свойством `Fields`. Сгруппировано по таблицам, к которым они принадлежат:

| Группа | Константа | Значение по умолчанию |
|---|---|---|
| Общие (сообщение) | `MsgId` | `msg_id` |
| Общие (сообщение) | `TenantId` | `tenant_id` |
| Общие (сообщение) | `MsgPart` | `msg_part` |
| Общие (сообщение) | `MsgPayloadId` | `msg_payload_id` |
| Общие (сообщение) | `MsgPayloadType` | `msg_payload_type` |
| Общие (сообщение) | `MsgPayload` | `msg_payload` |
| Общие (сообщение) | `MsgPayloadSize` | `msg_payload_size` |
| Общие (сообщение) | `MsgSeq` | `msg_seq` |
| Общие (сообщение) | `MsgTraceId` | `msg_trace_id` |
| Общие (сообщение) | `MsgSpanId` | `msg_span_id` |
| Общие (сообщение) | `MsgTraceFlags` | `msg_trace_flags` |
| Общие (сообщение) | `MsgCreatedAt` | `msg_created_at` |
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

Константы «Общие (сообщение)» разделяют несколько таблиц (одна и та же колонка `msg_id` есть в таблицах сообщений, очереди задач и доставки); `MsgSeq` есть и в таблице сообщений, и в таблице очереди задач; `ConsumerGroup`, `TenantId`, `TaskId`, `TaskLockExpiresOn`, `TaskTransactId`, `TaskCreatedAt` и `ErrorId` разделяются между таблицами очереди задач / доставки / offsets, как показано выше.

## Сериализация

Сериализация живёт в ядре (`Sa.Outbox.Serialization`) и общая для всех провайдеров:

- `IOutboxMessageSerializer` — контракт (`Serialize<T>(Stream, T)` / `Deserialize<T>(Stream)`).
- `JsonOutboxMessageSerializer` — дефолт: UTF-8 JSON на рефлексии (AOT-предупреждения `IL2026`/`IL3050`
  подавлены), регистрируется `AddSaOutbox` через `TryAddSingleton`.
- `OutboxPayloadCodec` — мост в байты через пул-стрим для провайдеров, хранящих payload массивом
  (путь `COPY` в PostgreSQL его не использует — он пишет поток напрямую).

Когда менять дефолт: (a) публикация в **Native AOT** и нужен source-generated JSON
(`[JsonSourceGenerationOptions]` + `JsonSerializerContext`) вместо рефлексии; (b) нужен не-JSON
wire-формат (ProtoBuf, MessagePack); (c) нужны кастомные опции (naming policy, полиморфизм,
конвертеры). Используйте любую из трёх перегрузок `WithMessageSerializer(...)` — см. секцию
`IPgOutboxConfiguration` — либо настройте сериализатор один раз на уровне ядра, где он покрывает
все провайдеры.

## Примеры использования

### 1. Кастомная схема, базовое имя таблиц и retention

```csharp
services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds
        .Options(ob => ob.Configure(o => o.ConnectionString =
            "Host=localhost;Database=outbox_db;Username=postgres;Password=postgres")))
    .WithOutboxSettings((_, settings) =>
    {
        // схема + все шесть имён таблиц одним вызовом
        settings.TableSettings
            .UseBaseTableName("outbox")
            .WithSchema("my_outbox");

        // fill factor
        settings.TableSettings.TaskQueue.FillFactor = 65;
        settings.TableSettings.Message.FillFactor = 100;

        // обслуживание партиций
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

### 2. Отключение background-миграции

```csharp
services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds.Options(ob => ob.Configure(o => o.ConnectionString = "Host=localhost;Database=outbox_db;Username=postgres;Password=postgres")))
    .WithOutboxSettings((_, settings) =>
    {
        settings.MigrationSettings.AsBackgroundJob = false;  // job будет Disable()
        // IPartitionMigrationService по-прежнему резолвится — миграцию можно запускать вручную:
        // var migration = host.Services.GetRequiredKeyedService<IPartitionMigrationService>(OutboxScope.DefaultKey);
        // await migration.WaitMigrationAsync(TimeSpan.FromSeconds(30), ct);
    })
);
```

### 3. Минимальный offset + кастомный сериализатор

```csharp
// ваш сериализатор: stateless, parameterless-конструктор
public sealed class OrderMessageSerializer : IOutboxMessageSerializer
{
    public T? Deserialize<T>(Stream stream) => JsonSerializer.Deserialize<T>(stream);
    public void Serialize<T>(Stream stream, T value) => JsonSerializer.Serialize(stream, value);
}

services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds.Options(ob => ob.Configure(o => o.ConnectionString = "Host=localhost;Database=outbox_db;Username=postgres;Password=postgres")))
    .WithOutboxSettings((_, settings) =>
    {
        // новая группа консьюмеров стартует «с сейчас» — без пережёвывания исторической очереди
        settings.ConsumeSettings
            .WithMinOffset("cg_order_consumer", DateTimeOffset.UtcNow)
            .WithMinOffset("cg_analytics", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    })
    // задаёт сериализатор этого провайдера
    .WithMessageSerializer<OrderMessageSerializer>()
);
```

---

Полный quick start — см. readme пакета: [`../Readme-ru.md`](../Readme-ru.md).
