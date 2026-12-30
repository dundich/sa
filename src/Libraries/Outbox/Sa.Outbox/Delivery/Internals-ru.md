# Устройство конвейера и регистрация в DI

[← Delivery](Readme-ru.md) · [English](Internals.md)

## Структура файлов

| Файл | Назначение |
|---|---|
| `IDeliveryBuilder.cs` / `DeliveryBuilder.cs` | Fluent-регистрация групп потребителей (`AddBatchConsumerSingleton` / `AddBatchConsumer`) |
| `Job/Setup.cs` | `AddDeliveryJob` — строит настройки, регистрирует потребителя по ключу, подключает задачу Sa.Schedule |
| `Job/DeliveryJob.cs` | `DeliveryJob<TMessage>` — точка входа `IJob`; находит настройки по имени задачи, вызывает `ProcessMessages` и сообщает исход прогона в idle-состояние |
| `Job/DeliveryJobInterceptor.cs` | Интерцептор Sa.Schedule, навешенный на каждую задачу доставки |
| `IDeliveryProcessor.cs` / `DeliveryProcessor.cs` | Жадный цикл по тенантам; владеет учётом итераций и батчей |
| `IDeliveryTenant.cs` / `DeliveryTenant.cs` | Вызов фонового обработчика для одного тенанта |
| `DeliveryBatchReader.cs` | Общий фильтр, расчёт размера и получение батча |
| `DeliveryBatch.cs` / `DeliveryBatch.Lease.cs` | Продление аренды, подтверждение и возврат буфера для обоих режимов |
| `IDeliveryCourier.cs` / `DeliveryCourier.cs` | Вызывает потребителя, превращает исключения в `Warn` (отмена цикла пробрасывается), применяет политику постобработки |
| `IDeliveryLifetimeInvoker.cs` / `DeliveryLifetimeInvoker.cs` | Разрешает `IBatchConsumer<TMessage>` — один закешированный синглтон или новый DI-scope на батч |
| `IDeliveryBatcher.cs` / `DeliveryBatcher.cs` | Калькулятор размера батча по умолчанию (заглушка, возвращает `MaxBatchSize`) |
| `DeliveryStatusCode.cs` | Шкала статусов и классификаторы `IsPending` / `IsSuccess` / `IsWarning` / `IsError` |
| `DeliveryStatus.cs` | `readonly record struct`, описывающий результат одной попытки доставки |
| `OutboxContext.cs` | `IOutboxContextOperations<TMessage>` — API, которым потребитель принимает, ретраит или отклоняет сообщение |
| `IOutboxContextFactory.cs` / `OutboxContextFactory.cs` | Создаёт контексты для арендованных строк |
| `OutboxConsumerSettings.cs` | Неизменяемый снимок настроек (`record`) — единственный источник истины для группы потребителей |
| `OutboxConsumerSettingsBuilder.cs` | Fluent-билдер, используемый и при старте, и для частичных изменений во время работы |
| `OutboxDefaults.cs` | Значения по умолчанию для всех настроек в одном месте |
| `IOutboxConsumerManager.cs` / `OutboxConsumerManager.cs` | Потокобезопасный реестр времени выполнения: регистрация / изменение / пауза / возобновление / подписка |
| `IDeliverySnapshot.cs` / `DeliverySnapshot.cs` | Лениво материализуемое представление задач, частей сообщений и настроек потребителей (используется на этапе загрузки outbox) |
| `IDeliveryBackoffStrategy.cs` / `ExponentialDeliveryBackoffStrategy.cs` | Экспоненциальный backoff с джиттером по умолчанию: `min(maxDelay, baseDelay * 2^(attempt-1)) * jitter` |
| `IEmptyQueueWaitStrategy.cs` / `FixedIntervalWaitStrategy.cs` / `ExponentialIdleWaitStrategy.cs` | Ожидание между опросами пустой очереди: фиксированное или экспоненциальное с джиттером (DI-значение по умолчанию) |
| `OutboxIdleState.cs` | Счётчик пустых опросов на группу, питающий адаптивное расписание |
| `AdaptiveIdleTiming.cs` | `IJobTiming`, читающий `OutboxIdleState.CurrentInterval` для следующего запуска |
| `OutboxIdleStateRegistry.cs` | Реестр `OutboxIdleState` по группам потребителей (интерфейс + реализация по умолчанию) |
| `FilterFactory.cs` | Собирает `OutboxMessageFilter` из настроек |
| `OutboxDeliveryMessage.cs` | Арендованная строка: полезная нагрузка плюс информация о доставке |
| `OutboxTaskDeliveryInfo.cs` | Информация о доставке на уровне задачи (`TaskId`, `DeliveryId`, `Attempt`, `LastErrorId`, `Status`) |
| `IConsumerGroupNamingStrategy.cs` | Стратегия именования группы потребителей (по умолчанию `cg_{hash}` от типа потребителя); своё имя должно быть `[a-z0-9_]`, потому что используется без изменений |
| `Setup.cs` | `AddOutboxDelivery` — DI-развёртывание всего перечисленного |

## DI-развёртывание

`Setup.AddOutboxDelivery` регистрирует через `TryAdd*` — любой из этих элементов можно переопределить до вызова:

```
FilterFactory (singleton)
IOutboxContextFactory      → OutboxContextFactory
IDeliveryBatcher           → DeliveryBatcher
IDeliveryProcessor         → DeliveryProcessor
IDeliveryCourier           → DeliveryCourier
IDeliveryTenant            → DeliveryTenant
IDeliveryLifetimeInvoker   → DeliveryLifetimeInvoker
IDeliverySnapshot          → DeliverySnapshot
IOutboxConsumerManager     → OutboxConsumerManager
IEmptyQueueWaitStrategy    → ExponentialIdleWaitStrategy
IOutboxIdleStateRegistry   → OutboxIdleStateRegistry
```

Дополнительно вызываются `AddOutboxPartitional()` (поддержка тенантов) и `AddMessagesMetadata()`, затем выполняется ваш колбэк `IDeliveryBuilder`.
