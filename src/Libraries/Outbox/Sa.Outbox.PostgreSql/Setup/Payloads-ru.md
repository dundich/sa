# Сериализация и проблемные сообщения

[← Пошаговая настройка](Readme-ru.md) · [English](Payloads.md)

## Сериализация сообщений

`IOutboxMessageSerializer` живёт в ядре (`Sa.Outbox.Serialization`); ядро регистрирует
`JsonOutboxMessageSerializer` (UTF-8 JSON) как fallback, поэтому этот раздел необязателен.
Сериализатор, заданный здесь, регистрируется **за своим ключом провайдера**: другой провайдер
сохраняет свой (или общий уровня контейнера), поэтому в одном контейнере могут сосуществовать разные
кодеки. Задавайте его на уровне ядра (`AddSaOutbox(b => b.WithMessageSerializer(...))`), если все
провайдеры должны делить один.

Внутри `AddSaOutboxUsingPostgreSql`:

```csharp
.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithMessageSerializer(OrderSerializer.Instance)   // синглтон-экземпляр
    // .WithMessageSerializer<MySerializer>()                   // DI-resolved синглтон
    // .WithMessageSerializer(sp => new MySerializer(sp.GetRequiredService<MyOptions>()))  // фабрика
)
```

Ошибки формата (`JsonException`, `InvalidDataException`, `FormatException`) при чтении сообщения передаются обработчику повреждённых данных. Если ваш кодек использует другой тип исключения для повреждённых байтов, оберните его в `InvalidDataException`. Остальные исключения, включая отсутствие метаданных AOT и сбои ввода-вывода, прерывают аренду без перевода задачи в статус 508.

### AOT-совместимый сериализатор

Для Native AOT избегайте рефлексии:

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

## Обработчик «ядовитых» сообщений (permanent failures)

`__error$` и строка задачи уже сохраняют любую терминальную ошибку, поэтому dead-letter очередь
провайдеру не нужна. Если приложению нужен собственный sink — переслать payload в другую очередь,
object storage или поднять алерт — зарегистрируйте `IPgOutboxPoisonHandler`:

```csharp
.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithPoisonHandler<MyPoisonHandler>()                              // из DI
    // .WithPoisonHandler(new MyPoisonHandler())                       // экземпляр
    // .WithPoisonHandler(sp => new MyPoisonHandler(sp.GetRequiredService<MyStore>()))
)
```

Обработчик получает `PgOutboxPoisonMessage`: `OutboxId`, `TaskId`, `PayloadId`, `TraceId`,
`PayloadType`, `ConsumerGroup`, `TenantId`, `Part`, `Attempt`, `StatusCode`, `StatusMessage`,
`Exception` и исходные байты сообщения из PostgreSQL.

Он вызывается для каждого `Error`/`Error5xx` и для `MaximumAttemptsError`, **до** финализации задачи,
а возвращаемое значение выбирает стратегию:

| Возврат | Результат |
|---|---|
| `PgOutboxPoisonAction.Default` | встроенная стратегия: строка `__error$` + задача с `error_id` |
| `PgOutboxPoisonAction.Handled` | обработчик берёт ошибку на себя: `__error$` не пишется; задача всё равно финализируется как `Error`/`MaximumAttemptsError`, но с `error_id = NULL` |
| исключение | батч не финализируется, задача остаётся `Processing`, лок истекает → повторная аренда и повторный вызов (at-least-once) |

Если при завершении доставки обработчик сам отменяет операцию до истечения таймаута
тенанта, `DeliveryProcessor` сообщает об ошибке через `InvalidOperationException`.
Исходное исключение доступно в `InnerException`. Отмена вызывающей стороны завершает
проход, а истечение таймаута тенанта останавливает только этого тенанта.

Стандартный `NoOpPgOutboxPoisonHandler` возвращает `Default` — поведение остаётся прежним.

### `Handled` с пустым обработчиком

Если вернуть `Handled` и ничего не сделать, это **выбрасывание, после которого остаётся только скелет**:

| Что | Результат |
|---|---|
| `__error$` | не пишется |
| `__log$` (журнал доставок) | строка всё равно пишется: статус `Error`/`508`, `status_message`, `payload_id`, группа, tenant, `task_id`, `transact_id`, `error_id = NULL` |
| `task$` | терминальный `Error`/`Error5xx`/`508`, `error_id = NULL`, `delivery_attempt + 1`, `lock_expires_on` обновлён |
| `msg$` | строка с payload остаётся без изменений |
| повторная доставка | нет — `Error` не входит в набор статусов аренды |

То есть payload физически не теряется: его ещё можно найти через `task$`/`__log$` по `msg_payload_id`, а
затем через `msg$` по `msg_id`, пока cleanup не удалит партицию. Теряется именно запись об ошибке: в
`__error$` нет ни типа исключения, ни стека, а `status_message` содержит только текст, переданный
consumer-ом в `Error(...)`.

| Результат handler-а | `__error$` | `task$` | Повтор | Данные |
|---|---|---|---|---|
| `Default` | пишется (дедуп) | `Error`, `error_id` | нет | payload в `msg$`, ошибка в `__error$` |
| `Handled` + своё хранилище | нет | `Error`, `error_id = NULL` | нет | payload у вас |
| `Handled` + ничего | нет | `Error`, `error_id = NULL` | нет | payload только в `msg$`/`__log$` до cleanup |
| исключение | нет | остаётся `Processing` | да, после истечения лока | payload в `msg$` |

Возвращайте `Handled` только после успешной записи в sink. Если запись не удалась — либо `throw`
(задача останется арендуемой и handler вызовется снова), либо `Default` (провайдер запишет `__error$`).
