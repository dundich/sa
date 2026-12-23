# Как выбрать хранилище

[← Sa.Outbox](Readme-ru.md) · [English](Providers.md)

## Доступные провайдеры

| Задача | Провайдер | Что учесть |
|---|---|---|
| Проверить обработчик локально | [В памяти](InMemory/Readme-ru.md) | Очередь исчезает при перезапуске процесса. |
| Сохранить событие вместе с изменением данных | [PostgreSQL](../Sa.Outbox.PostgreSql/Readme-ru.md) | Передайте обеим операциям одну транзакцию. |
| Читать события из Redis Streams | [Redis](../Sa.Outbox.Redis/Readme-ru.md) | Проверьте срок хранения и неподтверждённые записи медленных групп. |

Ядро не зависит от провайдера: один и тот же `AddSaOutbox`, регистрация тенантов/метаданных и
объявления consumer-ов работают поверх любого пакета. Различаются только хранилище и механика доставки.

### Что общего

- Один контракт: `IOutboxMessagePublisher`, `IBatchConsumer<TMessage>`, `OutboxConsumerSettings`,
  `IOutboxContextOperations<TMessage>` и коды статусов.
- Порядок — в пределах `(tenant, part, тип payload)`, не глобальный.
- Доставка at-least-once; consumer-ы должны быть идемпотентны.
- Изоляция тенантов и окно lookback на группу.
- Identity payload — простое имя типа (`typeof(TMessage).Name`), поэтому два типа из разных
  namespace с одинаковым простым именем делят канал/stream.
- Ядро владеет батчингом, job-ом доставки, `LockRenewer`/`ExtendDelivery` и трактовкой статусов;
  провайдер реализует `IOutboxBulkWriter`, `IOutboxDeliveryManager` и `IOutboxTenantDetector`
  и регистрирует их через `AddOutboxProvider` с дескриптором (имя + возможности).
- Единая стратегия сериализации: `IOutboxMessageSerializer` и JSON-fallback живут в ядре, поэтому
  один и тот же сериализатор используют все провайдеры (см. *Сериализация* выше).
- Единый генератор идентификаторов: `Sa.Outbox.IdGen.IOutboxIdGenerator` (по умолчанию UUID v7;
  в 0.22 перенесён сюда из `Sa.Outbox.PostgreSql.IdGen`) регистрируется ядром и используется
  дважды — публикатор вызывает его, чтобы проставить trace id, когда вызывающий передал `Guid.Empty`,
  а провайдер — для identity сообщения в хранилище (в PostgreSQL это `msg_id`). Это два отдельных
  вызова, поэтому значения различаются; зарегистрируйте свой генератор в любом месте контейнера
  (дефолтный добавляется только если регистрации нет, а более поздняя регистрация всё равно
  выигрывает), чтобы изменить оба, но сохраняйте уникальность и временной порядок.
- У постоянных (permanent) исходов есть терминальный путь и подключаемый обработчик
  (`IPgOutboxPoisonHandler` / `IRedisOutboxPoisonHandler`).

### Кратко о различиях

| Аспект | `Sa.Outbox.PostgreSql` | `Sa.Outbox.Redis` |
|---|---|---|
| Хранилище | таблицы `outbox__msg$`, `outbox` (очередь задач), `outbox__log$`, `outbox__error$`, `outbox__type$`, `outbox__offset$` (имена выводятся из базового, по умолчанию `outbox`) | streams `stream:{tenant}:{part}:{type}` + PEL + set `tenants` |
| Захват | `SELECT … FOR UPDATE SKIP LOCKED` по очереди задач с `task_lock_expires_on` | `XAUTOCLAIM` по idle-времени (`PendingClaimIdle`) |
| Часы повтора | `task_lock_expires_on` / `BatchingWindow` | только idle-время в PEL |
| Задержка `Postpone`/`Retry` | учитывается (`task_lock_expires_on = now + delay`) | **игнорируется**; повтор после `PendingClaimIdle` |
| Лимит попыток провайдера | только consumer-level (`MaxDeliveryAttempts` в courier); задача, застрявшая в `Processing`, может быть арендована повторно | счётчик доставок `XPENDING`, ограничен `RedisOutboxConsumeSettings.MaxDeliveryAttempts` |
| Сохранение статусов | каждый статус пишется в очередь задач (`outbox`) / `outbox__log$` | только `XACK` / оставить pending / poison |
| Политика «яда» | дедуплицированный `__error$` + опциональный `IPgOutboxPoisonHandler` (`Default` оставляет `__error$`, `Handled` пропускает) | `IRedisOutboxPoisonHandler` (по умолчанию drop + `XACK`); DLQ нет |
| Retention | очистка и миграция партиций (`CleanupSettings`) | встроенный `XTRIM MINID` по безопасной границе, по умолчанию выключен |
| Транзакция публикации | может входить в `PgTransaction` вызывающего | контекста публикации нет (`NotSupportedException`) |
| Схема/миграции | миграции фоновыми job-ами | схемы нет; ключи появляются при первой публикации |
| Журнал доставок | `outbox__log$` | нет; запись stream живёт до retention |
| Старт группы | `__offset$` на `(group, tenant)` | курсор группы (`RedisOutboxConsumeSettings.StartFrom` только при создании) |
| Кластер / HA | репликация/HA PostgreSQL | команды в один ключ, безопасно для Redis Cluster |
| Когда выбирать | транзакционная согласованность и аудит | высокий throughput, append-only лог, простая эксплуатация |

> Провайдеры намеренно **не** взаимозаменяемы на уровне хранилища: смена пакета не переносит
> pending-сообщения. Перед переключением старый провайдер нужно опустошить (drain).

### In-memory провайдер (`Sa.Outbox.InMemory`)

Reference-реализация точки подключения и замена хранилища для разработки и тестов: сообщения лежат
в словаре внутри процесса, поэтому не нужны ни инфраструктура, ни конфигурация. Регистрируется через
`AddSaOutboxUsingInMemory(...)`.

У провайдера свой readme — поведение, семантика отмены и ретраев, и ограничения, которые не пускают
его в production: [`InMemory/Readme-ru.md`](InMemory/Readme-ru.md).

> In-memory провайдер **не** предназначен для production. Он нужен, чтобы прогонять пайплайн без
> базы и чтобы у автора провайдера был пример на несколько сотен строк вместо нескольких тысяч.

## Зависимости

- **Sa.Schedule** — планировщик фоновых заданий
- Базовые классы из **Sa** (LockRenewer, MurmurHash3, Retry, расширения)
