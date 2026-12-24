# Имена таблиц и колонок

[← Конфигурация](Readme-ru.md) · [English](Tables.md)

## PgOutboxTableSettings

### Топ-уровневые свойства

| Свойство | Тип | По умолчанию | Описание |
|---|---|---|---|
| `DatabaseSchemaName` | `string` | `"public"` | Схема, в которой живут все шесть outbox-таблиц. Авто-наследуется из `Search Path` соединения до пользовательской настройки; задайте явно, чтобы переопределить |
| `TaskQueue` | `TaskQueueTable` | `new()` | Активная очередь задач (read-write, `SKIP LOCKED`) — имя таблицы = базовое имя |
| `Message` | `MessageTable` | `new()` | Исходные сообщения (read-only, цель bulk BINARY COPY) |
| `Delivery` | `DeliveryTable` | `new()` | История доставок (read-only) |
| `Error` | `ErrorTable` | `new()` | Перманентные ошибки доставки |
| `Type` | `TypeTable` | `new()` | Реестр типов сообщений (type id ↔ имя); **нет свойства `FillFactor`** |
| `Offset` | `OffsetTable` | `new()` | Offsets по группам консьюмеров (advisory-лок); **нет свойства `FillFactor`** |

Публичный static-вложенный класс `Defaults` хранит две константы имён: `DatabaseSchemaName = "public"` и `DatabaseTableName = "outbox"` (базовое имя таблицы, от которого выводятся все шесть имён).

### Таблицы

| Свойство настроек | Класс | Имя таблицы по умолчанию | Суффикс | `FillFactor` по умолчанию | Роль |
|---|---|---|---|---|---|
| `TaskQueue` | `TaskQueueTable` | `outbox` | — | `65` | Активная очередь задач, read-write (`SKIP LOCKED`); 35% свободного места оставляет запас под in-place-обновления |
| `Message` | `MessageTable` | `outbox__msg$` | `__msg$` | `100` | Исходные сообщения, append-only (BINARY COPY), не обновляются никогда |
| `Delivery` | `DeliveryTable` | `outbox__log$` | `__log$` | `100` | История доставок, read-only |
| `Error` | `ErrorTable` | `outbox__error$` | `__error$` | `100` | Перманентные ошибки, read-only |
| `Type` | `TypeTable` | `outbox__type$` | `__type$` | — (нет свойства) | Реестр типов; создаётся вспомогательным SQL `SqlCreateTypeTable` (обычный `CREATE TABLE IF NOT EXISTS`, fill factor по умолчанию PostgreSQL) |
| `Offset` | `OffsetTable` | `outbox__offset$` | `__offset$` | — (нет свойства) | Offsets по группе консьюмеров + тенанту; создаётся вспомогательным SQL `SqlCreateOffsetTable` |

Все сеттеры `FillFactor` валидируют значение: `ArgumentOutOfRangeException` вне диапазона `1..100` (ограничение PostgreSQL).

### Колонки

Каждая таблица содержит get-only объект `Fields` с одним string-свойством на колонку; каждое свойство по умолчанию равно соответствующей константе `OutboxFieldDefaults`. Метод `Fields.All()` возвращает точные определения колонок PostgreSQL, используемые при создании таблицы.

#### Таблица сообщений (`__msg$`) — 10 колонок

| Свойство | Имя по умолчанию | Определение колонки | Описание |
|---|---|---|---|
| `MsgSeq` | `msg_seq` | `BIGSERIAL NOT NULL` | Порядок вставки, назначаемый базой (C2) — курсор потребления живёт на этой колонке, никогда на v7-идентификаторе |
| `MsgId` | `msg_id` | `UUID NOT NULL` | Id сообщения — UUID v7, генерируется приложением; sort-ключ партиционирования |
| `TenantId` | `tenant_id` | `INT NOT NULL DEFAULT 0` | Id тенанта; первый ключ партиционирования |
| `MsgPart` | `msg_part` | `TEXT NOT NULL` | Часть (part) сообщения; второй ключ партиционирования |
| `MsgPayloadId` | `msg_payload_id` | `TEXT NOT NULL DEFAULT ''` | Опциональный payload id, передаваемый публикатором |
| `MsgPayloadType` | `msg_payload_type` | `BIGINT NOT NULL DEFAULT 0` | Хэш типа payload (murmurHash3), совпадает с реестром `__type$` |
| `MsgPayload` | `msg_payload` | `BYTEA NOT NULL` | Сериализованный payload сообщения |
| `MsgPayloadSize` | `msg_payload_size` | `INT NOT NULL DEFAULT 0` | Размер payload в байтах |
| `MsgTraceId` | `msg_trace_id` | `UUID NOT NULL DEFAULT '{Guid.Empty}'` | Trace id, переданный вызывающим кодом или сгенерированный; непустой в каждой строке, которую пишет эта версия; `GetByTraceIdAsync` отвечает по нему сканом в окне tenant + даты — отдельного индекса у колонки нет |
| `MsgSpanId` | `msg_span_id` | `BIGINT NOT NULL DEFAULT 0` | Родительский SpanId |
| `MsgTraceFlags` | `msg_trace_flags` | `SMALLINT NOT NULL DEFAULT 0` | Флаги W3C |
| `MsgCreatedAt` | `msg_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время создания (unix-секунды); timestamp-колонка партиционирования |

И `msg_id`, и сгенерированный `msg_trace_id` берутся из `Sa.Outbox.IdGen.IOutboxIdGenerator`
(по умолчанию UUID v7; замените его DI-регистрацией в любом месте контейнера — дефолтный
добавляется только если регистрации нет). Публикатор вызывает его один раз на сообщение для
trace id, затем провайдер вызывает его ещё раз при записи строки, поэтому два `UUID` — **разные**
значения с одинаковым префиксом времени.

#### Таблица очереди задач (`outbox`) — 18 колонок

| Свойство | Имя по умолчанию | Определение колонки | Описание |
|---|---|---|---|
| `TaskId` | `task_id` | `BIGSERIAL NOT NULL` | Surrogate id задачи |
| `ConsumerGroup` | `consumer_group` | `TEXT NOT NULL` | Группа консьюмеров; второй ключ партиционирования |
| `TaskLockExpiresOn` | `task_lock_expires_on` | `BIGINT NOT NULL DEFAULT 0` | TTL блокировки (unix-секунды) — конкуренты на `SKIP LOCKED` пропускают строки, у которых лок ещё действует |
| `TaskTransactId` | `task_transact_id` | `TEXT NOT NULL DEFAULT ''` | Id транзакции / корреляции воркера, обрабатывающего задачу |
| `MsgSeq` | `msg_seq` | `BIGINT NOT NULL DEFAULT 0` | Исходный `msg_seq` (денормализован) — загружается вместе с задачей и возвращается `SqlLoadConsumerGroup` как новый курсор |
| `MsgId` | `msg_id` | `UUID NOT NULL` | Ссылка на исходное сообщение (v7 UUID) |
| `MsgPart` | `msg_part` | `TEXT NOT NULL` | Часть сообщения (денормализована) |
| `TenantId` | `tenant_id` | `INT NOT NULL DEFAULT 0` | Id тенанта; первый ключ партиционирования |
| `MsgPayloadId` | `msg_payload_id` | `TEXT NOT NULL DEFAULT ''` | Payload id (денормализован) |
| `MsgPayloadType` | `msg_payload_type` | `BIGINT NOT NULL DEFAULT 0` | Хэш типа (денормализован) |
| `MsgCreatedAt` | `msg_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время создания сообщения (денормализовано) |
| `DeliveryId` | `delivery_id` | `BIGINT NOT NULL DEFAULT 0` | Id записи доставки в `__log$` |
| `DeliveryAttempt` | `delivery_attempt` | `INT NOT NULL DEFAULT 0` | Счётчик попыток доставки |
| `DeliveryStatusCode` | `delivery_status_code` | `INT NOT NULL DEFAULT 0` | Код статуса доставки; `0` = `DeliveryStatusCode.Pending` |
| `DeliveryStatusMessage` | `delivery_status_message` | `TEXT NOT NULL DEFAULT ''` | Текстовый статус / сообщение об ошибке |
| `DeliveryCreatedAt` | `delivery_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время завершения или переноса доставки (unix-секунды) |
| `ErrorId` | `error_id` | `BIGINT NOT NULL DEFAULT 0` | Ссылка на запись `__error$` для перманентных сбоев |
| `TaskCreatedAt` | `task_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время создания задачи; timestamp-колонка партиционирования |

#### Таблица доставки (`__log$`) — 12 колонок

| Свойство | Имя по умолчанию | Определение колонки | Описание |
|---|---|---|---|
| `DeliveryId` | `delivery_id` | `BIGSERIAL NOT NULL` | Id записи доставки |
| `DeliveryStatusCode` | `delivery_status_code` | `INT NOT NULL DEFAULT 0` | Итоговый статус доставки; `0` = `Pending` |
| `DeliveryStatusMessage` | `delivery_status_message` | `TEXT NOT NULL DEFAULT ''` | Сообщение статуса / об ошибке |
| `MsgPayloadId` | `msg_payload_id` | `TEXT NOT NULL DEFAULT ''` | Payload id |
| `TenantId` | `tenant_id` | `INT NOT NULL DEFAULT 0` | Тенант; первый ключ партиционирования |
| `ConsumerGroup` | `consumer_group` | `TEXT NOT NULL` | Группа консьюмеров; второй ключ партиционирования |
| `TaskId` | `task_id` | `BIGINT NOT NULL DEFAULT 0` | Id исходной задачи |
| `TaskCreatedAt` | `task_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время создания задачи |
| `TaskTransactId` | `task_transact_id` | `TEXT NOT NULL DEFAULT ''` | Id транзакции воркера |
| `TaskLockExpiresOn` | `task_lock_expires_on` | `BIGINT NOT NULL DEFAULT 0` | TTL блокировки на момент доставки |
| `ErrorId` | `error_id` | `BIGINT NOT NULL DEFAULT 0` | Ссылка на `__error$`, если доставка завершилась перманентной ошибкой |
| `DeliveryCreatedAt` | `delivery_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время создания доставки; timestamp-колонка партиционирования |

#### Таблица ошибок (`__error$`) — 4 колонки

| Свойство | Имя по умолчанию | Определение колонки | Описание |
|---|---|---|---|
| `ErrorId` | `error_id` | `BIGINT NOT NULL` | Id записи об ошибке |
| `ErrorType` | `error_type` | `TEXT NOT NULL` | Имя типа ошибки |
| `ErrorMessage` | `error_message` | `TEXT NOT NULL DEFAULT ''` | Сообщение об ошибке |
| `ErrorCreatedAt` | `error_created_at` | `BIGINT NOT NULL DEFAULT 0` | Время создания; timestamp-колонка партиционирования |

#### Таблица типов (`__type$`) — 2 колонки

| Свойство | Имя по умолчанию | Определение колонки | Описание |
|---|---|---|---|
| `TypeId` | `type_id` | `BIGINT NOT NULL` | Хэш типа (murmurHash3) — первичный ключ |
| `TypeName` | `type_name` | `TEXT NOT NULL` | Полное имя типа |

#### Таблица offsets (`__offset$`) — 5 колонок

| Свойство | Имя по умолчанию | Определение колонки | Описание |
|---|---|---|---|
| `ConsumerGroup` | `consumer_group` | `TEXT` (nullable) | Id группы консьюмеров — часть первичного ключа |
| `TenantId` | `tenant_id` | `INT NOT NULL DEFAULT 0` | Тенант — часть первичного ключа |
| `GroupOffset` | `group_offset` | `UUID NOT NULL DEFAULT '{Guid.Empty}'` | Легаси-курсор (UUID v7) — остаётся для бесшовной раскатки, этой версией не читается, удаляется отдельным версией-контрактом |
| `GroupOffsetSeq` | `group_offset_seq` | `BIGINT NOT NULL DEFAULT 0` | Живой курсор (C2) — последний потреблённый `msg_seq`; читается и продвигается только через эту колонку |
| `GroupUpdatedAt` | `group_updated_at` | `TIMESTAMP WITH TIME ZONE DEFAULT NOW()` | Время последнего обновления offset |

### Fluent-методы (`PgOutboxTableSettingsExtensions`)

| Метод | Эффект |
|---|---|
| `GetQualifiedMsgTableName()` / `GetQualifiedDeliveryTableName()` / `GetQualifiedTypeTableName()` / `GetQualifiedOffsetTableName()` / `GetQualifiedErrorTableName()` / `GetQualifiedTaskTableName()` | Возвращают `"{DatabaseSchemaName}.\"{table}\""` для соответствующей таблицы — ровно тот формат, который используется во всех генерируемых SQL |
| `UseBaseTableName(string baseTableName)` | Переименовывает **все шесть** таблиц от одного базового имени: очередь задач = `base`, сообщения = `base__msg$`, доставка = `base__log$`, типы = `base__type$`, offsets = `base__offset$`, ошибки = `base__error$`. Бросает `ArgumentException` на null/whitespace |
| `UseBaseTableName(string schemaName, string baseTableName)` | То же, плюс устанавливает `DatabaseSchemaName = schemaName`. Бросает `ArgumentException` на null/whitespace схемы |
| `WithSchema(string schemaName)` | Устанавливает только `DatabaseSchemaName`. Бросает `ArgumentNullException` на null/whitespace |
| `WithMsgTableName(string tableName)` | Переименовывает только таблицу сообщений |
| `WithDeliveryTableName(string tableName)` | Переименовывает только таблицу доставки |
| `WithTypeTableName(string tableName)` | Переименовывает только таблицу типов |
| `WithOffsetTableName(string tableName)` | Переименовывает только таблицу offsets |
| `WithErrorTableName(string tableName)` | Переименовывает только таблицу ошибок |

Все перегрузки `With*TableName` бросают `ArgumentNullException` на null/whitespace. Обратите внимание: fluent-метода для переименования **только** очереди задач нет — используйте `UseBaseTableName(...)` (устанавливает имя очереди = базовое имя) либо задайте свойство `TaskQueue.TableName` напрямую.

### Пример

```csharp
settings.TableSettings
    .UseBaseTableName("outbox")        // outbox, outbox__msg$, outbox__log$, outbox__type$, outbox__offset$, outbox__error$
    .WithSchema("my_outbox");

// fill factor по таблицам
settings.TableSettings.TaskQueue.FillFactor = 65;   // read-write — оставляем свободное место под обновления
settings.TableSettings.Message.FillFactor = 100;    // append-only

// переименование отдельных колонок
settings.TableSettings.Message.Fields =
{
    MsgId = "id",
    MsgPayload = "payload_bytes"
};
```

## Миграция повторной доставки

После полной инициализации базового режима в отдельной схеме семь таблиц без учёта дочерних разделов. Шесть принадлежат Outbox (Message, TaskQueue, Delivery, Error, Type и Offset). Служебная таблица `__sa_partitions` общая для всех деревьев RANGE в схеме. Каталог `__sa_outbox_routes` создаётся только при строгой защите либо TrackLosses. Настройка хранения Lost сама по себе его не включает.

До обновления остановите старые экземпляры и выполните миграцию. Повторы используют последовательность `__sa_replay_id` от −1 вниз до −4611686018427387903. Старый генератор начинал от −9223372036854775807 и двигался вверх. Проверьте, что старые значения не достигли нового диапазона. Не сбрасывайте последовательности. Старый журнал можно сохранить для аудита, библиотека больше его не использует.
