# Получение сообщений и повторы

[← Sa.Outbox.Redis](Readme-ru.md) · [English](Delivery.md)

## Доставка: алгоритм

```
Sa.Schedule job  (одна на consumer group; Interval / InitialDelay / IdleMaxInterval)
  └─ DeliveryJob<TMessage>
      └─ DeliveryProcessor        цикл: MaxProcessingIterations, IterationDelay
          ├─ SMEMBERS sa:outbox:tenants  → id тенантов
          └─ по тенантам (последовательно или PerTenantMaxDegreeOfParallelism)
              └─ DeliveryTenant.ProcessInTenant
                  ├─ фильтр: PayloadType=Name, TenantId, Part, ConsumerGroupId, TransactId,
                  │          FromDate = now - LookbackInterval, NowDate = now
                  ├─ размер батча = clamp(batcher.CalculateBatchSize, 0, MaxBatchSize)
                  ├─ RentDelivery            ← XAUTOCLAIM / XPENDING / XREADGROUP  (ниже)
                  ├─ LockRenewer             → ExtendDelivery каждые LockRenewal (XCLAIM JUSTID)
                  ├─ IBatchConsumer<TMessage>.Consume(...)  → context.Ok()/Warn()/Retry()/Error()…
                  ├─ ReturnDelivery          → XACK | оставить pending | poison handler + XACK
                  └─ вернуть контексты в пул
```

1. Планировщик запускает один `DeliveryJob<TMessage>` на consumer group. Период — `Interval`,
   растягивается адаптивным backoff-ом на пустых очередях до `IdleMaxInterval`; `Paused` пропускает
   цикл.
2. `DeliveryProcessor` один раз за запуск снимает снапшот `OutboxConsumerSettings`, читает список
   тенантов и повторяет цикл, пока предыдущая итерация что-то обработала, но не более
   `MaxProcessingIterations` (с `IterationDelay` между итерациями). Тенанты обрабатываются
   последовательно или параллельно по `PerTenantMaxDegreeOfParallelism`.
3. `DeliveryTenant` строит `OutboxMessageFilter` (тип payload — то же простое имя, что и при
   публикации), запрашивает размер батча у `IDeliveryBatcher` и вызывает `RentDelivery`.
4. `RentDelivery` наполняет буфер (детали ниже). Всё, что он вернул, уже лежит в PEL группы под
   именем `TransactId` этого вызова.
5. Пока consumer работает, `LockRenewer` каждые `LockRenewal` вызывает `ExtendDelivery`, сбрасывая
   idle-таймер, чтобы долгий батч не увели.
6. `ReturnDelivery` применяет исход: успех → `XACK`, retryable → ничего (запись остаётся pending),
   permanent → poison handler + `XACK`.

### Аренда: один опрос

1. `XGROUP CREATE … MKSTREAM` при первом обращении (`BUSYGROUP` — норма), с позицией из
   `ConsumeSettings.StartFrom` (`Lookback` = `FromDate`, `Beginning` = `0-0`, `Now` = `$`). Позиция
   важна только при создании группы; позже её смена группу не двигает.
2. `XAUTOCLAIM <group> <consumer> <PendingClaimIdle> <cursor>` листает PEL страницами и забирает
   записи, простаивавшие не меньше `PendingClaimIdle` (по умолчанию 10 минут). `NextStartId`
   результата передаётся в следующий вызов, поэтому один опрос обходит весь PEL, не проверяя одни
   и те же записи повторно. Имя consumer-а — `TransactId` вызова.
3. `XPENDING` отдаёт счётчик доставок забранных id. Если он больше
   `ConsumeSettings.MaxDeliveryAttempts`, запись передаётся в `IRedisOutboxPoisonHandler` и
   подтверждается вместо повторной доставки — это защита от «ядовитых» сообщений.
4. Остаток батча добирается `XREADGROUP … >` — записи, которые ещё никто в группе не читал
   (`deliveryCount = 1`, `Attempt = 0`).
5. Каждая запись превращается в `IOutboxContextOperations<TMessage>`: `OutboxId` — stream id,
   упакованный в `Guid`, `TaskId` выводится из той же пары, `Attempt = deliveryCount - 1`, payload
   десериализуется через core-сериализатор `IOutboxMessageSerializer` (`Sa.Outbox.Serialization`; по умолчанию — UTF-8 JSON).

`IOutboxContext.TraceId` читается из поля `x` записи: это id, который передал публикатор (или
сгенерировал outbox), он стабилен при повторных claim-ах и доставках. У записи, созданной до
появления поля, он равен `Guid.Empty`. Своего поиска по trace id в Redis нет — в отличие от трекера
PostgreSQL, провайдер не предоставляет `GetByTraceIdAsync`; после выхода записи из доставки id
доступен только обработчику «ядовитых» сообщений (`RedisOutboxPoisonMessage.TraceId`) и в теле
stream через `XRANGE`.

### Завершение: фиксация исхода

- успех (`Ok`, `Created`, `301`, …) → `XACK`;
- `Postpone`/`Retry`/`Warn`/`Pending` → команд нет: запись остаётся pending и будет забрана снова
  после `PendingClaimIdle`;
- `Error`/`Error5xx`/`MaximumAttemptsError` → poison handler, затем `XACK`.

`Postpone`/`Retry` здесь не несут срок: в stream-only модели нет таймера на запись, поэтому
гранулярность повтора — `PendingClaimIdle`.

### Продление: удержание батча

`XCLAIM <stream> <group> <consumer> 0 <id> JUSTID` для pending-записей вызова: сбрасывает idle, не
увеличивая счётчик доставок.

`DeliveryInfo.Attempt` — это счётчик доставок pending-записи минус один: `0` при первой аренде, `1`
после первого повторного захвата и т.д. Провайдер передаёт запись в poison handler, когда счётчик
доставок превысил `ConsumeSettings.MaxDeliveryAttempts`; потребительский `MaxDeliveryAttempts`
по-прежнему действует на исходы, вернувшиеся через `ReturnDelivery`, — как и в PostgreSQL-провайдере.

`OutboxId` — это stream id, упакованный в 16 байт `Guid` (8 байт миллисекунд + 8 байт
последовательности, big-endian); `TaskId` выводится из той же пары. Индекса Guid → stream id нет —
бизнес-ключ это `PayloadId`.
