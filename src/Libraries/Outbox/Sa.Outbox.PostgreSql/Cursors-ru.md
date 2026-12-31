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

## Нижняя граница поиска задач

Каждый экземпляр PostgreSQL-провайдера хранит локальную границу `task_id` в кеше ключей блокировок для 1 024 пар (тенант, группа). Курсор `msg_seq` в базе по-прежнему отвечает за загрузку сообщений. При вытеснении записи или перезапуске процесса поиск снова начинается с начала истории.

При первом подходящем опросе и затем через восемь опросов загрузчик пересчитывает границу для всей группы. По умолчанию он может оставить ниже неё до 64 отложенных задач `Retry`. Первая задача, которая не помещается в список, остаётся в основном диапазоне. Другие незавершённые задачи (`Pending`, `Processing`, `Postpone`, `Warn` и доступные `Retry`) ограничивают продвижение границы.

Лимит задаётся для провайдера при регистрации и применяется отдельно к каждой паре тенант/группа. В конфигурации `FromConfiguration` используйте `Postgres:MaxCachedRetryIds`, в секции `WithOutboxSettingsFromConfiguration` — `MaxCachedRetryIds`. В коде можно указать его так:

```csharp
pg.WithOutboxSettings((_, settings) => settings.ConsumeSettings.MaxCachedRetryIds = 200);
```

Значение `0` оставляет все повторы в основном диапазоне. Отрицательные значения запрещены. Лимит не ограничивает число задач или размер батча. При 200 отложенных задачах и лимите 64 оставшиеся 136 проверяются основным запросом даже без новых публикаций. Увеличение лимита повышает расход памяти и размер передаваемого массива ID.

При аренде PostgreSQL сначала проверяет сохранённые ID, затем добирает остаток батча из основного диапазона в том же запросе. Обе части используют одинаковые фильтры и `FOR UPDATE SKIP LOCKED`. Доступные задачи возвращаются по возрастанию ID. Каждый инстанс проверяет актуальное состояние строк в базе. Если другой инстанс арендовал старую задачу, её ID остаётся в списке до завершения или удаления строки, чтобы можно было восстановить истёкшую аренду.

Загрузчики сериализуются по ключу группы. Перед чтением `pg_locks` загрузчик запоминает верхнюю границу последовательности задач. Если видна активная блокировка replay тенанта, пересчёт откладывается. Иначе следующий запрос видит уже завершившиеся вставки в новом снимке READ COMMITTED. Даже при пустой очереди нижняя граница не превышает запомненный ID. Кеш обновляется после COMMIT.

Оптимизация рассчитана на вставки через провайдер и возрастающую последовательность с `CACHE 1 NO CYCLE`. При неподходящей настройке последовательности поиск выполняется без отсечки. Для повторной обработки используйте replay, который выделяет новый ID. Ручная вставка старых ID, сброс через `setval` и возврат завершённых строк в очередь напрямую через SQL обходят эту защиту.
