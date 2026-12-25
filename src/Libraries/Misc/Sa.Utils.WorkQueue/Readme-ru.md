# Sa.Utils.WorkQueue

[English](Readme.md)

Высокопроизводительная асинхронная очередь задач для .NET с ограниченной ёмкостью, динамическим контролем параллелизма и типобезопасным API. Построена на базе `System.Threading.Channels`.

## Установка

```bash
dotnet add package Sa.Utils.WorkQueue
```

## Получение результата одного задания

```csharp
using Sa.Utils.WorkQueue;

await using var queue = new SaWorkChannel<int, int>(
    (value, ct) => Task.FromResult(checked(value * value)),
    new SaWorkQueueSettings
    {
        MaxConcurrency = 4,
        ConcurrencyLimit = 2,
        QueueCapacity = 16,
        MaxPendingWriters = 8
    });

using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(30));
int square = await queue.ExecuteAsync(7, TimeSpan.FromSeconds(2), caller.Token);
Console.WriteLine(square); // 49
```

Две секунды отводятся на запись и ожидание обработчика. После старта отмену могут
запросить вызывающий код и пул. Ошибка обработчика передаётся только соответствующему
вызову. Подробнее в [контракте очереди с результатом](Reference-ru.md#очередь-с-результатом).

## Как отправить несколько заданий без ожидания каждого результата

```csharp
int[] inputs = [7, 3, 7];
Task<int>[] tasks = inputs
    .Select(input => queue.ExecuteAsync(input, cancellationToken: caller.Token))
    .ToArray();

int[] results = await Task.WhenAll(tasks); // [49, 9, 49]
```

`ToArray()` вызывает `ExecuteAsync` для каждого входа. Возвращённая задача отслеживает
и приём, и выполнение. Её получение ещё не гарантирует место в буфере.
При успехе `Task.WhenAll` сохраняет порядок входов. Если один вызов завершился ошибкой,
после завершения группы можно проверить каждую задачу по индексу.
При стратегии `Wait` учитывайте `MaxPendingWriters`. Для больших наборов ограничьте
число отправленных запросов, например через `inputs.Chunk(16)` с ожиданием каждой
порции. Если достаточно узнать число принятых заданий, используйте
`SaWorkChannel<TInput>.EnqueueManyAsync`.

## Управление очередями с результатом

Каждый вызов получает собственную задачу, даже если дважды передать один и тот же объект.
Можно менять число обработчиков у каждой очереди отдельно и управлять несколькими
очередями через `SaWorkQueueGroup`. Пример продолжает предыдущий.

```csharp
queue.ConcurrencyLimit = 3;
await using var names = new SaWorkChannel<string, int>(
    (name, ct) => Task.FromResult(name.Length));
var group = new SaWorkQueueGroup([queue, names]);

group.PauseProcessing();
Task<int> first = queue.ExecuteAsync(7, cancellationToken: caller.Token);
Task<int> second = names.ExecuteAsync("Ada", cancellationToken: caller.Token);
group.ResumeProcessing();
Console.WriteLine(await first);  // 49
Console.WriteLine(await second); // 3
await group.ShutdownAsync();
```

## Обработка одного задания

```csharp
using Sa.Utils.WorkQueue;

var options = SaWorkQueueOptions.Create<int>((item, ct) =>
{
    Console.WriteLine(item);
    return Task.CompletedTask;
}).WithMaxConcurrency(2).WithConcurrencyLimit(2).WithQueueCapacity(16);

await using var queue = new SaWorkChannel<int>(options);
await queue.EnqueueAsync(42, CancellationToken.None);
await queue.WaitForIdleAsync();
await queue.ShutdownAsync();
```

В консоли появится `42`. Успешный `EnqueueAsync` означает приём задания. Для ожидания завершения используйте `WaitForIdleAsync`.

## Какой лимит менять?

| Задача | Параметр |
|---|---|
| Ограничить одновременную обработку | `ConcurrencyLimit` в пределах `MaxConcurrency`. Ноль ставит чтение на паузу. |
| Ограничить число заданий в буфере | `QueueCapacity`. Большой буфер сглаживает всплески, но дольше удерживает данные в памяти. |
| Ограничить ожидающие записи | `MaxPendingWriters` (по умолчанию 1024). Эти операции учитываются отдельно от заданий в буфере. |

## Оглавление

- [Регистрация обработчика и appsettings](Registration-ru.md)
- [Число обработчиков и пауза](Concurrency-ru.md)
- [Переполнение очереди и ошибки обработки](Backpressure-ru.md)
- [API очереди, память и остановка](Reference-ru.md)
