# Переполнение очереди и ошибки обработки

[← Sa.Utils.WorkQueue](Readme-ru.md) · [English](Backpressure.md)

## Стратегии Enqueue

`EnqueueAsync` возвращает `ValueTask<bool>` и при полном буфере ведёт себя согласно настроенной `SaEnqueueStrategy`:

```csharp
var opts = SaWorkQueueOptions.Create<OrderInput>(processor)
    .WithEnqueueStrategy(SaEnqueueStrategy.Wait);   // Wait | Skip | Throw
```

| Стратегия | Поведение при полном буфере | Лучше всего для |
|-----------|------------------------------|-----------------|
| `Wait` (по умолчанию) | Блокирует до освобождения места, затем возвращает `true` | Производители, которым нужен back-pressure |
| `Skip` | Бросает элемент и возвращает `false` (не учитывается в `QueueTasks`; сообщается как `Skipped`) | Fire-and-forget производители: метрики, телеметрия, логи |
| `Throw` | Бросает `SaWorkQueueFullException` (несёт `QueueCapacity`, `QueuedCount` и отображаемое имя элемента) | Производители, которым нужна явная реакция на перегрузку |

```csharp
var accepted = await queue.EnqueueAsync(input, ct);
if (!accepted)
{
    // Режим Skip: буфер был полон, элемент отброшен (сообщён как Skipped)
}

// Свободные слоты до переполнения (информационно)
int free = queue.AvailableCapacity;
```

**Остановленная или disposed** очередь всегда бросает исключение (`InvalidOperationException` / `ObjectDisposedException`) независимо от стратегии. Так как `EnqueueAsync` — async-метод, исключение несёт возвращённый `ValueTask` — наблюдайте его через `await`.

`TryEnqueue(input)` — неблокирующая версия, не зависящая от стратегии: всегда выполняет один try-write — `true`, если элемент принят, `false`, если буфер полон (элемент отброшен, не учитывается и сообщается как `Skipped`). Используйте на hot-путях, где вызывающий код не может блокироваться или делать `await`. Остановленная или disposed очередь всё равно бросает исключение — только теперь синхронно.

`EnqueueManyAsync(inputs, ct)` добавляет несколько элементов одним вызовом и возвращает число принятых (`ValueTask<int>`). Каждый элемент ведёт себя согласно настроенной стратегии: `Wait` блокирует до освобождения места, так что в итоге принимаются все элементы; `Skip` бросает элементы, которым не хватило места, сообщая каждый из них как `Skipped`; `Throw` бросает `SaWorkQueueFullException` сразу, как только буфер наполняется, — с `AcceptedCount` и `TotalCount`. Элементы, принятые до сбоя `Throw`, остаются в очереди.

### Отмена со стороны продюсера

В версии 0.22 по умолчанию включён `Detached`. Токен в `EnqueueAsync(item, ct)` отменяет ожидание свободного места. После принятия задание продолжит работу, даже если HTTP-запрос завершится. Чтобы вернуть прежнее поведение, укажите `.WithProducerCancellation(SaProducerCancellationMode.Observe)`. Отменяемый токен выполнения требует связанного `CancellationTokenSource` на время обработки.

Для отдельного задания можно явно передать два токена. Этот вызов имеет приоритет над настройкой очереди.

```csharp
await queue.EnqueueAsync(item, admissionToken: requestToken, executionToken: stoppingToken);
```

### Ограничение ожидания и пакетная запись

`QueueCapacity` ограничивает буфер. `MaxPendingWriters` ограничивает число одновременных записей, ожидающих места в режиме `Wait`. Значение по умолчанию 1024, ноль запрещает ожидание. Если места и свободных слотов ожидания нет, вызов выбрасывает `SaWorkQueueFullException`. Для пакета `AcceptedCount` указывает число уже принятых элементов. При отмене ожидания слот освобождается. Учитывайте размер объектов и массивов, которые удерживает каждый ожидающий вызов.

`TryEnqueueMany(ReadOnlySpan<TInput>)` возвращает длину принятого префикса. Остаток можно повторить, для него нет уведомлений. `EnqueueManyAsync(ReadOnlyMemory<TInput>, ct)` соблюдает стратегию очереди. Сохраняйте память неизменной до завершения вызова. Для ленивых источников остаётся перегрузка с `IEnumerable<TInput>`.

### Переход на 0.22

Замените синхронные методы остановки на `await queue.ShutdownAsync()` и `await queue.ForceCancelReadersAsync(timeout, ct)`. Без таймаута аварийная остановка ждёт завершения читателей без ограничения времени. Синхронный `Dispose()` сохранён для DI.

Обработчик статуса принимает `(input, result)`. У структуры `SaWorkResult` есть поля `Status`, `CancelReason` и `Error`. При очистке буфера причина указывается в `CancelReason`, а `Error` остаётся пустым. Исключения обработчика по-прежнему доступны в `Error`.

## Стратегии обработки ошибок

Управляют поведением при исключении в `ISaWork<TInput>.ExecuteAsync`.

```csharp
var opts = SaWorkQueueOptions.Create<OrderInput>(processor)
    .WithHandleItemFaulted((input, ex) =>
        ex is OutOfMemoryException
            ? SaExecutionErrorStrategy.ShutdownQueue
            : SaExecutionErrorStrategy.Continue);
```

| Стратегия | Поведение |
|-----------|----------|
| `Continue` | Пометить элемент как `Faulted`, продолжить обработку остальных |
| `StopReader` | Пометить элемент как `Faulted`, остановить текущего читателя (ёмкость уменьшается; восстановите через `ConcurrencyLimit = X`) |
| `ShutdownQueue` (по умолчанию) | Пометить элемент как `Faulted`, инициировать полное завершение очереди |

Для отказоустойчивых пайплайнов переопределите дефолт на `Continue` или `StopReader`.

## Жизненный цикл статусов

Каждый элемент проходит через статусы, которые сообщаются через callback `StatusChanged`:

```csharp
var opts = SaWorkQueueOptions.Create<OrderInput>(processor)
    .WithStatusCallback((input, result) =>
    {
        // например: logger.LogDebug("Заказ {Id} → {Status}", input.OrderId, result.Status);
    });
```

| Статус | Значение |
|--------|----------|
| `Running` | Элемент обрабатывается |
| `Completed` | Успешно завершён |
| `Faulted` | Произошла необработанная ошибка |
| `Cancelled` | Отменён системой (shutdown, таймаут) |
| `Aborted` | Отменён явно токеном вызывающего |
| `Skipped` | Не принят, так как буфер был полон (стратегия `Skip`, `TryEnqueue` или `EnqueueManyAsync`); элемент не обрабатывался |
