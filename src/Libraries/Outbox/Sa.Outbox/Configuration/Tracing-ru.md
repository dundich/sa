# Передача TraceId через HTTP и Outbox

[← Конфигурация](Readme-ru.md) · [English](Tracing.md)

## OpenTelemetry

Outbox пишет activities в собственный `ActivitySource`. Зависимости на OpenTelemetry нет:
`ActivitySource` входит в фреймворк, экспортёр живёт в приложении. По умолчанию без слушателя
Outbox не создаёт Activity.

Любое имя можно не задавать. Незаданное имя собирается в рантайме как `{ApplicationName}.<суффикс>`,
где `ApplicationName` — имя entry assembly (или имя application domain, если entry assembly нет).
Поэтому два приложения, пишущие в один бэкенд, различимы без единой строки кода: для процесса
`Billing.Api` источник называется `Billing.Api.Sa.Outbox`, а спан публикации —
`Billing.Api.outbox.publish`.

```csharp
// Один префикс для всех производных имён. AddSaOutbox уже регистрирует источник, а без префикса
// берётся имя сборки — вызов ниже нужен только чтобы задать своё.
services.AddOutboxTelemetry(o => o.WithPrefix("Billing.Api"));
```

Явно заданные имена переопределяют вывод и используются как есть; остальные сохраняют префикс:

```csharp
services.AddOutboxTelemetry(o =>
{
    o.WithPrefix("Billing.Api");
    o.PublishSpanName = "billing.publish";   // без префикса, как задано
    o.Enabled = false;                       // не писать спаны вообще
});
```

| Настройка | Итоговое имя по умолчанию при `ApplicationName = "Billing.Api"` |
|---|---|
| `SourceName` | `Billing.Api.Sa.Outbox` |
| `PublishSpanName` | `Billing.Api.outbox.publish` |
| `StoreSpanName` | `Billing.Api.outbox.store` |
| `MessageSpanName` | `Billing.Api.outbox.message` |

В tracer provider регистрируется **итоговое** имя источника — единственное, которое нужно
продублировать:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t
        .AddSource("Billing.Api.Sa.Outbox")      // telemetry.Names.SourceName
        .AddOtlpExporter());
```

| Спан | Kind | Где | Атрибуты |
|---|---|---|---|
| publish | `Producer` | один на вызов публикации | `outbox.part`, `outbox.tenant_id`, `messaging.batch.message_count` |
| store | `Client` | один на чанк bulk-записи | `outbox.operation` (`insert`), `outbox.provider`, `messaging.batch.message_count` |
| message | `Consumer` | автоматически для IConsumer и при MaxBatchSize = 1 | `messaging.message.id`, `outbox.trace_id`, `outbox.attempt` |

Тик планировщика и вызовы rent / settle по тенантам намеренно **не** спаны: один тик на группу на
каждый интервал, умноженный на число тенантов, утопил бы реальные трейсы сообщений. Их сигнал —
число взятых и обработанных сообщений, латентность хранилища — место в метриках, а не в трейсах.

Для `IConsumer<T>` и для `IBatchConsumer<T>` с `WithMaxBatchSize(1)` Outbox автоматически устанавливает `Activity.Current`
на время `ConsumeAsync`. Стандартный `HttpClient` передаёт W3C `traceparent` без ручной
установки заголовков. После завершения или исключения прежняя Activity восстанавливается.

Для передачи контекста без слушателя или при `Enabled = false` включите
`PropagateWithoutListener`. Если спан не создан, Outbox создаст отдельную Activity
для сообщения с TraceId. По умолчанию эта опция выключена.

При `MaxBatchSize > 1` пакетный обработчик управляет контекстом каждого сообщения сам, даже когда в пакете
оказалось только одно сообщение.

```csharp
for (int i = 0; i < messages.Length; i++)
{
    var ctx = messages.Span[i];
    using Activity? span = telemetry.StartConsume(ctx);   // трейс, в котором сообщение опубликовано
    await HandleAsync(ctx, ct);
    ctx.Ok();
}
```

`OutboxTelemetry` регистрируется в `AddSaOutbox`; внедрите его, чтобы вызвать `StartConsume`.

### Trace id = trace id OpenTelemetry

Trace id сообщения резолвится в таком порядке:

1. явный `traceId` из `PublishAsync`;
2. `AddMetadata`;
3. `IOutboxPublishable.GetTraceId()`;
4. W3C trace id спана публикации — или `Activity.Current`, если спан outbox не сэмплировался;
5. сгенерированный `Guid` v7.

Шаг 4 и делает `IOutboxContext.TraceId` равным trace id OpenTelemetry того запроса, который породил
сообщение, без кода в приложении. Явно заданный id по-прежнему выигрывает.

`TraceId` — это `Guid`; и он, и W3C trace id занимают 128 бит, поэтому преобразование без потерь —
но только через hex:

```csharp
string hex = OutboxTraceIds.ToHex(traceId);            // 32 символа, как показывает Jaeger/Tempo
Guid back = OutboxTraceIds.FromHex(headerValue);       // 32 hex-символа или GUID с дефисами
ActivityTraceId id = OutboxTraceIds.ToActivityTraceId(traceId);
```

Не преобразуйте через `Guid.ToByteArray()`: W3C trace id — big-endian, а раскладка байт `Guid` —
нет, и id молча изменится. `OutboxTraceIds.TryFromHex` намеренно отвергает 64-битные id и
произвольные строки, а не дополняет и не хеширует их: выдуманный id не найти в системе, которая его
породила.

При публикации из ASP.NET Core Outbox автоматически берёт W3C TraceId из текущей Activity.
Если итоговый TraceId совпадает с активным, провайдер сохраняет SpanId и флаги Activity
публикации или окружающей Activity.
Для `IConsumer<T>` при любом размере выборки и для `IBatchConsumer<T>` с `WithMaxBatchSize(1)` Outbox автоматически открывает Activity на время `ConsumeAsync`.
Если вы уже вызываете `StartConsume` вручную, уберите вызов или задайте
`AutoStartConsumerSpan = false`, чтобы не получить два спана на сообщение.
Для `IBatchConsumer<T>` с `MaxBatchSize > 1` вызывайте `using var span = telemetry.StartConsume(message);` в цикле.
Для передачи TraceId в `HttpClient` и повторный `PublishAsync` без слушателя включите
`services.AddOutboxTelemetry(o => o.PropagateWithoutListener = true);`.
Для старых записей и при несовпадении TraceId используется условный родитель в том же трейсе.
Outbox не переносит `tracestate` и baggage.

Поддерживаются payload-ы и `class`, и `struct`. Для value-типа зарегистрируйте метаданные
(`AddMetadata<T>()`, если он реализует `IOutboxPublishable`, или
`AddMetadata<T>(partName, getter)`), чтобы PayloadId резолвился через типизированный делегат.
Незарегистрированный struct, реализующий `IOutboxPublishable`, тоже работает, но fallback
боксит payload.
