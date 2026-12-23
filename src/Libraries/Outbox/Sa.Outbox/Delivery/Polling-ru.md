# Опрос и управление группами

[← Delivery](Readme-ru.md) · [English](Polling.md)

## Backoff пустой очереди

Задача доставки запускается по таймеру `Sa.Schedule`. На каждом тике она жадно сливает бэклог; когда работы нет, ожидание до следующего тика иначе было бы фиксированным `Interval`. `IEmptyQueueWaitStrategy` позволяет группе потребителей откатываться назад, пока её очередь пуста, вместо вечного опроса базы с базовой частотой.

- **`FixedIntervalWaitStrategy`** — явный отказ от backoff: всегда возвращает `Interval`, прежнее поведение. Регистрируется явно через `WithIdleWaitStrategy<FixedIntervalWaitStrategy>()`; DI-значение по умолчанию — экспоненциальная стратегия ниже.
- **`ExponentialIdleWaitStrategy`** (DI-значение по умолчанию) увеличивает ожидание с каждым пустым опросом: после `n` пустых опросов возвращает `min(IdleMaxInterval, Interval * multiplier^(n-1))`, со сдвигом вниз на джиттер и зажимом в `[Interval, IdleMaxInterval]`.

Адаптивный backoff **по умолчанию выключен**: `IdleMaxInterval` по умолчанию равен `TimeSpan.Zero`, и обе стратегии в этом случае возвращают `Interval` без изменений. Включается на группу через `WithIdleBackoff(maxInterval)` (или явно выключается через `WithFixedInterval()`); `maxInterval` обязан быть `>= Interval`. Заменить алгоритм глобально можно через DI или `IOutboxBuilder.WithIdleWaitStrategy<T>()` (или `WithIdleWaitStrategy(instance)`).

Состояние группы живёт по одному `OutboxIdleState` на группу потребителей (`IOutboxIdleStateRegistry`). `DeliveryJob` после каждого прогона сообщает число обработанных: любая работа сбрасывает состояние к `Interval`, пустой прогон продвигает его на шаг, а прогон на паузе сбрасывает, чтобы после возобновления стартовать с `Interval`. `AdaptiveIdleTiming` (реализация `IJobTiming`) читает `CurrentInterval` перед каждой итерацией. Снимок настроек фиксирован на цикл, поэтому изменение во время работы учитывается на следующей итерации.

### Настройка политики ожидания

Политика состоит из двух независимых частей: **верхняя граница на группу** (`IdleMaxInterval`), которая включает backoff для группы, и **глобальный алгоритм** (`IEmptyQueueWaitStrategy`), вычисляющий каждый шаг.

**1. Включение на группу со встроенной экспоненциальной политикой.** Короткий базовый интервал, пока идёт работа, и рост до предела, пока очередь пуста:

```csharp
services.AddSaOutbox(builder => builder
    .WithDeliveries(d => d
        .AddBatchConsumerSingleton<OrderConsumer, OrderPlaced>("orders", (_, cs) => cs
            .WithInterval(TimeSpan.FromSeconds(5))      // опрос раз в 5 с, пока идёт работа
            .WithIdleBackoff(TimeSpan.FromMinutes(2))   // рост (x2) до 2 мин, пока пусто
        )
    ));
```

Последовательность ожиданий: `5 с → 10 с → 20 с → 40 с → 80 с → 120 с → 120 с …` (каждый шаг со сдвигом вниз на джиттер до 20%). Первое доставленное сообщение сбрасывает её к `5 с`.

**2. Оставить группу с фиксированным интервалом.** Backoff включается по желанию, поэтому группа, которой важна отзывчивость, просто не вызывает `WithIdleBackoff`; `WithFixedInterval()` выражает это намерение явно:

```csharp
.AddBatchConsumerSingleton<OrderConsumer, OrderPlaced>("orders", (_, cs) => cs
    .WithInterval(TimeSpan.FromSeconds(1))
    .WithFixedInterval());     // всегда 1 с — то же, что не включать backoff
```

**3. Настроить встроенный алгоритм глобально.** Передайте экземпляр, чтобы изменить параметры (медленнее рост, больше джиттер):

```csharp
services.AddSaOutbox(builder => builder
    .WithIdleWaitStrategy(new ExponentialIdleWaitStrategy(multiplier: 1.5, jitter: 0.3))
    .WithDeliveries(/* … группы, вызывающие WithIdleBackoff … */));
```

**4. Подключить свой алгоритм.** Реализуйте `IEmptyQueueWaitStrategy` и зарегистрируйте его по типу — его будут использовать все включившие backoff группы:

```csharp
public sealed class LinearIdleWaitStrategy : IEmptyQueueWaitStrategy
{
    public TimeSpan GetNextWait(TimeSpan baseInterval, TimeSpan maxInterval, int consecutiveEmptyPolls)
    {
        if (maxInterval <= baseInterval) return baseInterval;            // выключено

        var grown = baseInterval * Math.Max(1, consecutiveEmptyPolls);   // линейный шаг
        return grown >= maxInterval ? maxInterval : grown;
    }
}

services.AddSaOutbox(builder => builder
    .WithIdleWaitStrategy<LinearIdleWaitStrategy>()
    .WithDeliveries(/* … */));
```

> `WithIdleWaitStrategy<T>()` поручает создание алгоритма DI-контейнеру; `WithIdleWaitStrategy(instance)` нужен только чтобы передать аргументы конструктора встроенному типу. Если не вызывать ни один из них, DI-значение по умолчанию — `ExponentialIdleWaitStrategy.Shared`, и он неактивен, пока группа не включит backoff.

## Настройки потребителя

`OutboxConsumerSettings` — неизменяемый `record`; `OutboxConsumerManager` хранит и подменяет целые снимки, поэтому настройка не может измениться посреди доставки.

| Настройка | По умолчанию | Билдер | Примечания |
|---|---|---|---|
| `ConsumerGroupId` | — | `WithConsumerGroupId` | Обязателен; также служит ключом DI для потребителя |
| `AsSingleton` | `true` | `AddBatchConsumerSingleton` / `AddBatchConsumer` | Один экземпляр на ключ в DI-контейнере или отдельная область DI на батч |
| `Interval` | 1 мин | `WithInterval` | Периодичность задачи |
| `InitialDelay` | 10 с | `WithInitialDelay` / `StartImmediately` | Задержка перед первым запуском после старта |
| `ConcurrencyLimit` | 1 | `WithConcurrencyLimit` | Параллелизм расписания на уровне группы |
| `MaxConcurrency` | 48 | `WithMaxConcurrency` | Потолок запланированного параллелизма группы |
| `MaxBatchSize` | 128 | `WithMaxBatchSize` | Верхняя граница для `IDeliveryBatcher` |
| `MaxProcessingIterations` | 10 | `WithMaxProcessingIterations` / `WithSingleIteration` / `WithUnlimitedIterations` | `-1` — жадно, пока очередь не опустеет |
| `IterationDelay` | ноль | `WithIterationDelay` | Вместе с нулём и `-1` цикл превращается в горячий слив |
| `LockDuration` | 10 с | `WithLockDuration` / `WithNoLockDuration` | Должен быть `> 0` |
| `LockRenewal` | 3 с | `WithLockRenewal` | Должно выполняться `0 < LockRenewal < LockDuration` |
| `LookbackInterval` | 7 дней | `WithLookbackInterval` | Нижняя граница окна выборки |
| `MaxDeliveryAttempts` | 3 | `WithMaxDeliveryAttempts` | Исчерпание превращает `Warn` в 508 |
| `BatchingWindow` | 3 с | `WithBatchingWindow` / `WithNoBatchingWindow` | `ToDate = now - BatchingWindow` — компромисс между задержкой и батчингом |
| `PerTenantTimeout` | ноль | `WithPerTenantTimeout` | Ноль = без таймаута |
| `PerTenantMaxDegreeOfParallelism` | 1 | `WithPerTenantMaxDegreeOfParallelism` / `WithTenantSequentialProcessing` / `WithTenantMaxParallelism` | `1` — последовательно, `-1` — по ядрам; `0` отклоняется |
| `Paused` | `false` | `Paused` / `Resumed` | Проверяется на каждой итерации цикла |
| `IdleMaxInterval` | ноль (выключено) | `WithIdleBackoff(max)` / `WithFixedInterval` | Верхняя граница backoff-а пустой очереди; при установке должен быть `>= Interval` |

При первом разрешении `IOutboxConsumerManager` менеджер применяет настройки по умолчанию, затем настройки провайдера и секции группы. После этого `configure` вызывается один раз на группу с корневым `IServiceProvider`. Для чтения результата используйте `GetSettings` после построения контейнера.

Регистрация определяет `ConsumerGroupId`, `ProviderKey` и `AsSingleton`. Попытка изменить их через `Apply` вызывает `InvalidOperationException`. Если для одной группы одного провайдера указать и `AddBatchConsumerSingleton`, и `AddBatchConsumer`, менеджер сообщит об ошибке при первом разрешении. `Unregister` удаляет настройки и сохраняет время жизни, заданное в DI. Для провайдера по умолчанию доступен старый строковый ключ группы. Для потребителей с `Dispose` или `DisposeAsync` он возвращает обёртку, которая передаёт вызовы исходному потребителю. Время жизни экземпляра контролирует регистрация с составным ключом.

### Инварианты блокировки

```csharp
LockDuration  > TimeSpan.Zero
LockRenewal   > TimeSpan.Zero  &&  LockRenewal < LockDuration
```

Оба проверяются в `OutboxConsumerSettings.Validate()`, который вызывается в `TryRegister` и при каждом `Apply`. Нулевой `LockDuration` оставил бы задачу в `Processing` навсегда после падения воркера; нулевой `LockRenewal` приводит к исключению внутри `PeriodicTimer`. `WithNoLockDuration()` выставляет TTL 50 мс (`OutboxConsumerSettingsBuilder.NoLockDuration`) — фактически без блокировки, ценой возможной повторной доставки.

## Управление во время выполнения

`IOutboxConsumerManager` — реестр, из которого читает задача доставки, и одновременно ручка операционного управления:

| Член | Поведение |
|---|---|
| `TryRegister` | Проверяет настройки, добавляет их, если группа неизвестна, возвращает `false`, если группа уже есть. Подписчиков уведомляет **вне** лока |
| `Apply` | Выполняет преобразование под локом, проверяет результат, сохраняет новый снимок. Бросает, если группа не зарегистрирована |
| `Get` / `IsRegistered` / `IsPaused` | Чтение под локом |
| `Pause` / `Resume` | `Apply(group, s => s with { Paused = ... })` — вступает в силу на следующей итерации цикла |
| `Unregister` | Удаляет настройки и подписчиков |
| `GetAllConsumerGroupIds` | Возвращает **копию**, а не живое представление — лок отпускается до того, как вызывающий перечислит коллекцию, поэтому выдача живого набора ключей открыла бы конкурентные мутации и привела бы к исключению |
| `Subscribe` | Возвращает дескриптор `IDisposable`; исключения подписчиков проглатываются и пишутся в `Debug`, чтобы один плохой подписчик не сломал доставку |

Поскольку настройки подменяются атомарно, изменение во время работы видно на следующей итерации и никогда посреди батча.
