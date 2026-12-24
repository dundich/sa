# Как найти отстающую группу

[← Sa.Outbox.PostgreSql](Readme-ru.md) · [English](Cursors.md)

`Offset` показывает, до какого `msg_seq` загрузчик сформировал задачи. Подтверждение доставки происходит позже. Для ключа `orders` из [примера DI](QuickConfig-ru.md) начните с дешёвого чтения существующих курсоров.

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

`GetAsync` вернёт `null`, если курсор ещё не создан. Для всех тенантов вызовите `EnumerateAsync(ct)`. Чтение не создаёт и не сдвигает курсоры.

## Проверка одной группы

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

- Растёт `PendingMessageCount` — проверьте формирование задач для подходящих сообщений после курсора. Разность номеров не даёт точного количества.
- Растёт `PendingTaskCount` — проверьте обработчики, аренды и отложенные повторы. Возраст задачи отсчитывается от её создания.
Границы относятся к доступным сообщениям. Пробелы в последовательности не доказывают потерю. Для учёта при очистке используйте `TrackLosses()`.
