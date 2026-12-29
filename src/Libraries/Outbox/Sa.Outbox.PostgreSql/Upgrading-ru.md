# Обновление API и схемы базы

[← Sa.Outbox.PostgreSql](Readme-ru.md) · [English](Upgrading.md)

## Переход на 0.23

**Для 0.23 нужна пустая схема PostgreSQL Outbox.** Провайдер не обновляет таблицы 0.22 на месте и не переносит сообщения, задачи или курсоры.

Остановите публикацию в 0.22 и завершите обработку оставшихся задач до переключения. Для 0.23 укажите новую схему через `WithSchema`. Не запускайте обе версии на одних таблицах.

При первом запуске `MigrateAsync` создаёт таблицы в конечном виде. Повторные запуски готовят партиции и регистрируют настроенные подписки. Они не восстанавливают удалённые колонки и не преобразуют старые таблицы.

В Message и TaskQueue нет `msg_id`. Обычные задачи и ручные повторы получают положительные `task_id` в общей очереди. У повтора `parent_task_id` указывает на непосредственного родителя, у первичной задачи он равен `NULL`.

Единственный индекс сообщений создаёт первичный ключ `(msg_seq, tenant_id, msg_part, msg_created_at)`. Он обслуживает выборку по курсору и соединение с очередью задач. PostgreSQL присваивает `msg_seq` при COPY. Сохраняйте CACHE 1 и не сбрасывайте последовательность.

В результатах поиска и в `PgOutboxPoisonMessage` используйте `long MsgSeq`. Передавайте его вместе с tenant ID в `GetBySequenceAsync`, `GetPayloadAsync` и `RequeueBySequenceAsync`. Для трассировки остаётся отдельный Guid `TraceId`.

Общий `IOutboxContext.OutboxId` остаётся Guid. Первые восемь байт содержат хеш ключа провайдера и полного имени таблицы, последние восемь кодируют номер сообщения в порядке big-endian. Смена ключа или имени таблицы меняет Guid. В разных базах с одинаковыми ключами и именами таблиц возможны совпадения.

**По умолчанию ручной SQL не нужен.** При `MigrationSettings.AsBackgroundJob = true`
публикация и доставка ждут успешной первой миграции своего провайдера. Если планировщик
ещё не запущен, первая операция сама запускает миграцию. Для этого нужны права на изменение
схемы. При ошибке операция завершается без записи или получения сообщений. Следующая
попытка может повторить миграцию. Дальнейшие миграции партиций идут по расписанию.

При `AsBackgroundJob = false` приложение отвечает за готовность схемы до начала работы.

Публикация использует `IOutboxMessagePublisher.PublishAsync` для одного сообщения и
`PublishBatchAsync` для коллекции. Оба метода принимают `OutboxPublishOptions` и возвращают
`ValueTask<ulong>` с количеством принятых сообщений. Во внешней транзакции это количество
ещё не подтверждает commit. Группировка по tenant доступна через extensions.

```csharp
await publisher.PublishAsync(message, tenantId: 1, cancellationToken: ct);
await publisher.PublishBatchAsync(messages, tenantId: 1,
    options: new(TraceId: traceId), cancellationToken: ct);
```

`PublishSingle`, `Publish`, `PublishSingleWithTrace` и `IOutboxMessagePublisherWithTrace`
удалены. `AddMetadataWithTraceId` заменён на `AddMetadata` с необязательным `getTraceId`.
В PostgreSQL транзакция передаётся через `PgOutboxPublishOptions.InTransaction(tx, traceId)`.
Redis отклоняет ненулевой `Context` до записи.

Приоритет TraceId — параметры вызова, metadata, активная W3C Activity, UUID v7.
`Guid.Empty` означает отсутствие переопределения. ASP.NET Core Activity наследуется автоматически,
в том числе при отключённой телеметрии Outbox. TraceId может объединять несколько сообщений.
Явный TraceId задаёт корреляцию сообщения и не меняет Activity HTTP-запроса.

## История изменений API в 0.22

### Что поменялось в коде

| Было | Стало |
|---|---|
| Именованный провайдер с ключом в конце | Передайте ключ первым аргументом в `AddSaOutboxUsingPostgreSql("orders", pg, outbox)`. Для провайдера по умолчанию опустите ключ. Пересоберите приложение. |
| Повторный вызов регистрации с тем же ключом | Второй активный провайдер вызывает `InvalidOperationException`. Для дополнительных настроек используйте `ConfigureSaOutboxPostgreSql`. |
| `Sa.Outbox.PostgreSql.Serialization.IOutboxMessageSerializer` | Используйте `Sa.Outbox.Serialization.IOutboxMessageSerializer`. Для общего сериализатора вызовите `AddSaOutbox(b => b.WithMessageSerializer<MySerializer>())`. |
| Получение сериализатора PostgreSQL без ключа | Вызовите `sp.GetRequiredKeyedService<IOutboxMessageSerializer>(OutboxScope.DefaultKey)` или передайте ключ провайдера. Проверьте формат уже сохранённых сообщений для остальных провайдеров. |
| Прежние transaction extensions | Передайте `PgOutboxPublishOptions.InTransaction(tx, traceId)` в параметр `options` метода `PublishAsync` или `PublishBatchAsync`. |
| `Commands.ErrorInfo`, `Services.LoadGroupResult`, `SqlBuilder.Setup` | Внутренние типы. Для чтения статусов используйте `IPgOutboxMessageTracker`. |
| `Sa.Outbox.PostgreSql.IdGen.IOutboxIdGenerator` | перенесён в `Sa.Outbox.IdGen.IOutboxIdGenerator`; обновите `using` и DI-регистрацию (сигнатура интерфейса не изменилась) |
| ошибка провайдера из `PublishBatchAsync` приходила своим исключением (`PostgresException`, `InvalidOperationException` guard-а БД) | оборачивается в `Sa.Outbox.Exceptions.OutboxPublishException`; исходная — `InnerException`, а `Sent`/`Items` описывают упавший чанк |

- **Свой генератор id**: реализуйте `Sa.Outbox.IdGen.IOutboxIdGenerator` и зарегистрируйте его в
  любом месте контейнера. Ядро добавляет дефолтный только если регистрации нет; регистрация после
  `AddSaOutbox` тоже выигрывает.
- **Обработка ошибок публикации**: разворачивайте `InnerException` там, где раньше ловился
  провайдерский тип. На пути с транзакцией `Sent` считает принятые сообщения, а не закоммиченные —
  откатывается вся транзакция.

## Миграция 0.17 → 0.18 (существующие развёртывания)

**Только для исторического перехода 0.17 → 0.18.** Схема 0.23 описана в начале документа.

### Что поменялось в коде

| Было | Стало |
|---|---|
| `IOutboxBulkWriter`: 4 перегрузки, абстрактна legacy | один абстрактный `InsertBulk(batch, context, ct)`; legacy-перегрузки и `OutboxMessage<T>` удалены |
| `OutboxDeliveryMessage<T>(OutboxId, OutboxMessage<T>, DeliveryInfo)` | плоская запись `(OutboxId, PayloadId, Payload, PartInfo, DeliveryInfo, RentToken)` |
| `IOutboxPlugin` (закомментирован) | `AddOutboxProvider(descriptor, builder)` |
| — | `IOutboxProviderRegistry`, `IOutboxPublisherResolver`, `IOutboxHealth` |

- **Свой writer** (если был): реализуйте `InsertBulk(batch, context, ct)` и зарегистрируйте через
  `AddOutboxProvider(...).WithBulkWriter(sp => new MyWriter(...))`.
- **Свой консьюмер** продолжает работать: строковые ключи и строковые методы
  `IOutboxConsumerManager` сохранены.
- Штатные пакеты PG/Redis уже переведены на новые контракты — приложение, которое пользуется
  только `AddSaOutbox`/`AddSaOutboxUsingPostgreSql` и `IOutboxMessagePublisher`, правок не требует.

### Регистрация

- Default provider key остаётся `"outbox"`; для него сохранены unkeyed-алиасы:
  `IOutboxMessagePublisher`, `IOutboxProviderRegistry`, `PgOutboxSettings` (+ компоненты),
  `PgPollingSettings`, `IDatabase` (Redis), три storage-контракта. Старый код, резолвящий их без
  ключа, продолжает работать.
- Новый односрочный overload: `AddSaOutboxUsingPostgreSql(cfg, outbox)`, `scopeKey` пишется один раз.
- `WithOutboxSettings`/`WithPolling` — теперь действия **своего** провайдера; одна и та же
  регистрация не влияет на второй провайдер.

### Если добавляете второй PG-провайдер

1. Дайте ему **свою схему** (или свои имена таблиц): `WithOutboxSettings((_, s) => s.TableSettings.WithSchema("billing"))`.
2. Стартовая проверка `PgMultiProviderGuard` падает, если два провайдера указывают на одни и те же
   таблицы (иначе каждое сообщение доставлялось бы дважды), и на одном `(host, port, database)` с
   одинаковой схемой/таблицами.
3. Миграция партиций второго провайдера — его собственный job (создаст листья в своей схеме).
4. Consumer-группы с одинаковыми id у разных провайдеров теперь допустимы: менеджер и консьюмеры
   адресуются `(providerKey, groupId)`; строковые методы бросают ошибку неоднозначности.

### Если переводите существующий outbox на не-дефолтный key

- PG хранилище не меняется: те же схема/таблицы/курсоры, поэтому накопленные сообщения и offset'ы
  читаются как раньше.
- Data source становится keyed (`AddSaPostgreSqlDataSource(key, ...)`); заимствованный unkeyed
  `NpgsqlDataSource` по-прежнему находится через `PgDataSourceResolver`.
- Расписание и partitional-модуль переезжают под новый scope key.

### Откат

0.18 не пишет новую схему, поэтому откат на 0.17 безопасен. Единственный след — таблицы второго
провайдера, если он успел создать партиции; они просто останутся неиспользуемыми.

> Redis: перевод существующего провайдера на не-дефолтный ключ меняет префикс стримов
> (`sa:outbox` → `sa:outbox:{key}`). Задайте префикс явно через `WithOutboxSettings`, чтобы сохранить
> старые ключи.
