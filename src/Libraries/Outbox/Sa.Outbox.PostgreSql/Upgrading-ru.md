# Обновление API и схемы базы

[← Sa.Outbox.PostgreSql](Readme-ru.md) · [English](Upgrading.md)

## Миграция на 0.23

Переход на 0.23 поддерживается только для баз, изначально созданных на 0.22. В таких базах TaskQueue уже содержит номера исходных сообщений. Миграция не восстанавливает нулевые значения `msg_seq` у старых задач.

**По умолчанию ручной SQL не нужен.** При `MigrationSettings.AsBackgroundJob = true`
публикация и доставка ждут успешной первой миграции своего провайдера. Если планировщик
ещё не запущен, первая операция сама запускает миграцию. Для этого нужны права на изменение
схемы. При ошибке операция завершается без записи или получения сообщений. Следующая
попытка может повторить миграцию. Дальнейшие миграции партиций идут по расписанию.

При `AsBackgroundJob = false` приложение отвечает за готовность схемы до начала работы.
Для ручного обновления с 0.22 подставьте имя корневой таблицы и настроенные имена колонок.
Старые строки получат нули и сохранят привязку по TraceId.

```sql
ALTER TABLE <message_table>
  ADD COLUMN IF NOT EXISTS msg_span_id BIGINT NOT NULL DEFAULT 0,
  ADD COLUMN IF NOT EXISTS msg_trace_flags SMALLINT NOT NULL DEFAULT 0;
```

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

## Миграция на 0.22

### Новая колонка: `msg_trace_id`

0.22 добавляет в таблицу сообщений колонку `msg_trace_id`. Существующая БД получает её из
post-хука Partitional (`SqlAddTraceIdColumnToMsgTable`), который выполняется на проходе миграции.
Индекс у колонки сознательно не создаётся: поиск по trace ограничен tenant + дневным окном и
сканирует отсечённые листья, как и неиндексированные поиски по payload id (см. правило про
индексы в `__msg$` в [Bulk/Readme-ru.md](Bulk/Readme-ru.md)).

В версии 0.23 публикация и доставка при автоматической миграции дожидаются обновления схемы.
Если поиск по TraceId нужен до первой операции, дождитесь миграции через
`IPartitionMigrationService.WaitMigrationAsync` и проверьте результат. При отключённой
автоматической миграции выполните `MigrateAsync` до начала работы.

Старые (0.21) бинарники против обновлённой схемы безопасны: список колонок `COPY` новую колонку не
упоминает, а строки, записанные ими, сохраняют значение по умолчанию `'{Guid.Empty}'` — поэтому
`GetByTraceIdAsync` и отвергает пустой `Guid`.

### Автоматический перевод курсоров (БД до `msg_seq`)

У БД, созданной до появления курсора `msg_seq`, у каждой группы `__offset$.group_offset_seq = 0`, а
реальная позиция лежит в legacy-колонке `group_offset` (UUID). Post-хук миграции
(`SqlTranslateLegacyCursors`) переводит её тем же проходом, который добавляет колонку: живой курсор
становится равен `min(msg_seq среди сообщений выше legacy-id) - 1`; если выше legacy-id нет ни одного
сообщения (группа была на вершине), он становится `max(msg_seq)` по тенанту. Руками ничего запускать
не нужно.

Шаг данных защищён условием `group_offset_seq = 0 AND group_offset <> empty`, поэтому проход только
по схеме на свежей или уже обновлённой БД не находит строк. Группа, у которой перевод законно равен
`0` — её legacy-курсор ниже самого первого сообщения, что бывает у неначавшей потребление группы,
инициализированной полом, — продолжает совпадать с условием, и оператор выполняется снова на каждом
проходе миграции, пока группа не продвинет курсор. Повторный проход — это скан партиций сообщений
тенанта: ограниченный retention, но не бесплатный.

Перевод консервативный — сообщение с бо́льшим `msg_id`, но меньшим `msg_seq` остаётся выше границы и
будет доставлено, поэтому цена — возможные дубликаты, но не пропуск (at-least-once). Если важен точный
исторический порядок, перенумеруйте `msg_seq` по `msg_id` отдельной одноразовой операцией; для
курсора это не требуется.

Две операционные заметки:

- `group_offset` этой версией только читается. Поэтому `group_offset_seq = 0`, выставленный вручную
  для перечитывания группы, будет отменён следующим проходом миграции, пока legacy-колонка хранит
  старую позицию.
- На большом legacy-тенанте шаг — это по одному скану партиций сообщений тенанта на каждую строку
  `(group, tenant)` внутри дедлайна прогона миграции (`RunTimeout`, по умолчанию 10 с на весь прогон).
  Если он не укладывается, прогон отменяется и повторяется; пока шаг не завершится, начавшая
  потребление группа стартует с `0` и перечитывает историю — то самое поведение до 0.22, которого шаг
  должен избегать. Для такой БД выполните проход миграции с отключённой доставкой
  (`MigrationSettings.AsBackgroundJob = false`) до того, как новые бинарники начнут обслуживать трафик.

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

**Схема БД не меняется.** Таблицы, колонки, партиции, `__offset$` и курсор `msg_seq` те же;
`OutboxRentToken` живёт только в памяти. Миграция данных не требуется.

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
