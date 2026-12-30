# Маршрутизация между провайдерами

[← PlugServices: точка подключения провайдера](Readme-ru.md) · [English](Routing.md)

## Keyed-мультипровайдерность (C)

## Цель

Несколько outbox-провайдеров в одном контейнере: например, `billing` на PostgreSQL и `audit` на
PostgreSQL с другой схемой (Redis — следующий срез). Каждый провайдер имеет **своё** хранилище,
расписание, миграции/cleanup, наборы тенантов и consumer-группы.

## Зафиксированные решения

1. **Provider key = `scopeKey`.** Один провайдер = одно расписание `Sa.Schedule` = один модуль
   `Sa.Partitional.PostgreSql`. Классический `AddSaOutboxUsingPostgreSql(...)` использует
   `OutboxScope.DefaultKey` (`"outbox"`) и остаётся без изменений.
2. **Метаданные и сериализатор — общие** на контейнер: это формат сообщения, а не хранилище.
3. **Тенанты — per provider**: `WithTenants` внутри провайдерского `configureOutbox` регистрирует
   `TenantSettings` под ключом провайдера.
4. **Один тип сообщения можно публиковать в разные провайдеры** — это два независимых at-least-once
   потока; метаданные у них общие.
5. **Группа привязана к провайдеру через его `configureOutbox`** — нельзя случайно подключить
   группу к чужому хранилищу.
6. **Секции consumer-групп — общие на приложение**: по умолчанию `Outbox:DeliveryGroups:{group}`,
   префикс меняется или отключается через `IOutboxBuilder.WithDeliveryConfigurationSection`; из
   ключа провайдера он не выводится. Секции настроек уровня провайдера (polling через
   `WithPollingFromConfiguration`, опции Redis через `WithConfiguration`) передаются явно в каждой
   регистрации, поэтому каждый провайдер может указывать свой путь.
7. **Id consumer-групп могут повторяться у разных провайдеров** начиная со среза 3: реестр настроек,
   idle-состояния, delivery-job и кэш консьюмеров адресуются через `OutboxGroupKey(providerKey,
   groupId)`, а строковые перегрузки бросают ошибку неоднозначности, пока id не уникален.

## API

```csharp
services
    .AddSaOutboxUsingPostgreSql(
        "billing",                                   // provider key == scope key
        pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(x => x.ConnectionString = billingCs)))
                 .WithPollingBudget(TimeSpan.FromMinutes(1)),
        outbox => outbox
            .WithTenants((_, t) => t.WithTenantIds(1, 2))
            .WithDeliveries(d => d.AddBatchConsumerSingleton<InvoiceConsumer, Invoice>("invoices")))
    .AddSaOutboxUsingPostgreSql(
        "audit",
        pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(x => x.ConnectionString = auditCs))),
        outbox => outbox
            .WithDeliveries(d => d.AddBatchConsumerSingleton<AuditConsumer, AuditEvent>("audit_events")));
```

Публикация:

```csharp
// keyed DI
IOutboxMessagePublisher billing = sp.GetRequiredKeyedService<IOutboxMessagePublisher>("billing");

// фасад (основной UX)
sp.GetRequiredService<IOutboxPublisherResolver>().GetPublisher("billing").PublishAsync(invoice, tenantId: 1);
```

## Что ключуется

| Слой | Регистрация |
|---|---|
| `IOutboxBulkWriter`, `IOutboxDeliveryManager`, `IOutboxTenantDetector` | keyed по provider key |
| `IOutboxMessagePublisher`, `OutboxPublishSettings` | keyed (плюс unkeyed alias для default key) |
| `IOutboxProviderRegistry` | keyed на провайдера + сводный `IOutboxProviders` (список дескрипторов) |
| `IDeliveryGroupOptionsProvider`, `PgPollingSettings`, `PgOutboxSettings`, `IPgDataSource`, `SqlOutboxBuilder`, команды, загрузчик, резолвер типов | keyed на провайдера (PG) |
| `TenantSettings` | keyed на провайдера |
| `IScheduleSettings` / `IScheduler` / `IPartitionManager` | keyed по `scopeKey` — уже так |
| `IOutboxMessageMetadataProvider`, `IOutboxMessageSerializer` | общие (unkeyed) |
| `IBatchConsumer<T>` | keyed по group id (уникальность групп валидируется) |

Дефолтный провайдер (`"outbox"`) дополнительно регистрирует unkeyed alias для
`IOutboxMessagePublisher` — существующий код, инжектящий паблишер без ключа, продолжает работать.

## Маршрутизация в доставке

`OutboxConsumerSettings.ProviderKey` и `OutboxMessageFilter.ProviderKey` несут ключ провайдера.
`DeliveryBatchReader`/`DeliveryProcessor` резолвят keyed `IOutboxDeliveryManager` и `ITenantProvider` по
этому ключу через внутренний `IOutboxStorage`-роутер. Публичные сигнатуры конвейера не меняются.

## Срезы

1. **Срез 1 (реализован):** core-плумбинг + PostgreSQL. Два PG-провайдера (разные схемы) публикуют и
   доставляют независимо.
2. **Срез 2 (реализован):** Redis — keyed-настройки (`RedisOutboxSettings`, префикс стримов на
   провайдера), keyed-команды и регистрация.
3. **Срез 3 (реализован):** health на провайдера и составной ключ `(providerKey, groupId)` для
   `IBatchConsumer<T>`/менеджера/idle-состояний.

## Инварианты

- Гарантии те же и **в пределах провайдера**: at-least-once, порядок в `(tenant, part, type)`,
  DLQ/poison, lookback.
- Нет распределённых транзакций между провайдерами.
- Нет маршрутизации по нагрузке: провайдер выбирается статически.
- Single-provider приложения не меняются: default key, unkeyed alias паблишера, прежние секции.

## Тесты

- два PG-провайдера с разными схемами: публикация в каждый, независимая доставка, независимые
  миграции/cleanup; PG layout-guard ловит одинаковые таблицы;
- PostgreSQL и Redis в одном контейнере: публикация в каждый, health по обоим, привязка групп
  (`Sa.Outbox.MultiProviderTests`);
- составные ключи: одинаковый group id у двух провайдеров, композитный `Get`, ошибка неоднозначности
  строкового API;
- default-key PG/Redis работают как раньше (все существующие наборы);
- дубликат provider key — ошибка на старте; `IOutboxPublisherResolver.GetPublisher(unknown)` — понятная ошибка.

## Статус

- **Срез 1 реализован** (core + PostgreSQL).
- **Срез 2 реализован** (Redis): настройки, опции и действия `WithOutboxSettings`/`WithConfiguration`
  — на провайдера (named options), keyed `IDatabase`/`IRedisOutboxConnectionProvider`/connection
  options, keyed-команды и контракты, keyed poison handler (unkeyed-дефолт + keyed приоритет),
  keyed `IOutboxProviderRegistry`. Для не-дефолтного ключа префикс ключей автоматически получает
  суффикс `:{providerKey}`, если конфигурация не задала свой, — два провайдера на одной Redis БД не
  пересекаются. Добавлен односрочный overload `AddSaOutboxUsingRedis(cfg, outbox, key)`.
- **Срез 3, часть 1 (health) реализована**: keyed `IOutboxProviderHealth` (PG `SELECT 1`, Redis
  `PING`), агрегат `IOutboxHealth` (штампует ключ, меряет задержку, не падает на исключении).
- **Проба backlog реализована**: keyed `IOutboxBacklogProbe` (PostgreSQL: один запрос
  `SqlTrackBacklog` на группу по всем тенантам провайдера) питает gauge'и
  `outbox.backlog.messages` и `outbox.delivery.age`; провайдер без неё не публикует серии вообще.
- **Срез 3, часть 2 (составные ключи) реализована**: `OutboxGroupKey(providerKey, groupId)` для
  реестра настроек, idle-состояний, delivery-job и кеша консьюмеров; композитные overload'ы
  `IOutboxConsumerManager`; `IBatchConsumer<T>` keyed по композитному ключу со строковым алиасом для
  default key. Строковые методы работают, пока id однозначен, иначе — ошибка неоднозначности.
- **Warm-up провайдера реализован:** keyed `IOutboxProviderInitializer` (PG `SELECT 1`, Redis `PING`)
  + мемоизированный per-provider гейт, который `DeliveryJob` ждёт перед первым циклом; ошибка
  прогрева идёт в политику ошибок job'а.
- **Выключатель провайдера реализован:** `WithEnabled(false)` на `IPgOutboxConfiguration` /
  `IRedisOutboxConfiguration` — **регистрационный** выключатель: конфигуратор запоминает намерения,
  но ничего не коммитит, поэтому в контейнер не попадают ни настройки, ни соединение/`ValidateOnStart`,
  ни группы, ни расписание. `Enabled` по умолчанию `true` — существующие приложения не меняются.
- **PG-миграционная защита:** `PgMultiProviderGuard` валит старт, если два PG-провайдера указывают на
  одни таблицы (двойная доставка); раздел «Миграция 0.17 → 0.18» — в
  [PG readme](../../Sa.Outbox.PostgreSql/Upgrading-ru.md#миграция-017--018-существующие-развёртывания).

- **Тенанты — per provider**: `WithTenants` внутри провайдерского `configureOutbox` регистрирует
  keyed `TenantSettings`; настройки default-провайдера служат общим fallback'ом. Auto-detect
  резолвит keyed детектор провайдера, а детектор без ключа — это явный глобальный override.
  `IOutboxPartitionalSupport` (миграция/cleanup) тоже keyed, поэтому каждый провайдер создаёт
  партиции для своих тенантов.

Принятые ограничения: внутренние сервисы провайдера разрешаются keyed, поэтому пользовательские
расширения, зарегистрированные типом, должны использовать фабричные overload'ы; два Redis-провайдера
с одинаковым endpoint/базой/префиксом ловятся стартовым `RedisMultiProviderGuard` (непроверяемым
остаётся случай явной фабрики `IDatabase`/`IConnectionMultiplexer` — endpoint неизвестен до её
запуска).
