# Профиль опроса очереди

[← Конфигурация](Readme-ru.md) · [English](Polling.md)

Начните с `Balanced`. Для меньшей задержки выберите `Responsive` и проверьте нагрузку на БД. Для очереди, которая почти всегда пуста, попробуйте `Quiet`. Сравните время от публикации до начала обработки до и после изменения.

## PgPollingSettings

Провайдерские **дефолты опроса** для всех consumer-групп, которые их не переопределяют. Регистрируются методами `WithPolling` / `WithPollingProfile` / `WithPollingBudget` (см. `IPgOutboxConfiguration`); без такого вызова сервис `PgPollingSettings` в контейнере отсутствует и провайдер работает как раньше.

Реактивности здесь нет: это чистая настройка периодического опроса. Худший случай для простаивающей группы считается как

```
BatchingWindow + IdleMaxInterval + время дренажа
```

поэтому бюджет задержки разбивается с запасом: `BatchingWindow (3 с) + reserve + IdleMaxInterval`, где `reserve = max(5 с, 20% бюджета)`.

### Готовые профили (`WithPollingProfile`)

| Профиль | `Interval` | `IdleMaxInterval` | `InitialDelay` | `MaxProcessingIterations` | Худший случай |
|---|---|---|---|---|---|
| `Quiet` | 30 с | 45 с | 5 с | −1 | ~48 с |
| `Balanced` (по умолчанию) | 10 с | 30 с | 5 с | −1 | ~33 с |
| `Responsive` | 3 с | 15 с | 3 с | −1 | ~18 с |

### Бюджетирование (`WithPollingBudget`)

Бюджет — это верхняя граница времени «опубликовали → начали обрабатывать» для **простаивающей** группы. Он раскладывается на три части:

```
бюджет   = BatchingWindow (3 с) + reserve + IdleMaxInterval
reserve  = max(5 с, 20% бюджета)          // запас на дренаж, много тенантов и джиттер backoff-а
Interval = max(1 с, IdleMaxInterval / 3)  // пока есть работа — опрос втрое чаще
```

| Бюджет | `Interval` | `IdleMaxInterval` | `InitialDelay` | Худший случай |
|---|---|---|---|---|
| 30 с | 7 с | 21 с | 5 с | ~24 с |
| 60 с | 15 с | 45 с | 5 с | ~48 с |
| 120 с | 31 с | 93 с | 5 с | ~96 с |

`MaxProcessingIterations` всегда становится `-1`: всплеск дренируется в том же цикле, а не ждёт следующего тика. Бюджет меньше `BatchingWindow + reserve` (то есть ≤ 8 с при окне по умолчанию) отклоняется на этапе валидации. Сам `BatchingWindow` бюджет не меняет — окно остаётся тем, что задано в группе или в `OutboxDefaults`.

#### Пример: бюджет 1 минута и одно исключение

```csharp
services
    .AddSaOutbox(b => b.WithDeliveries(d => d
        .AddBatchConsumerSingleton<OrderConsumer, OrderCreated>("orders")            // дефолты бюджета
        .AddBatchConsumerSingleton<AuditConsumer, AuditEvent>("audit", (_, cs) => cs // исключение: SLA важнее
            .WithInterval(TimeSpan.FromSeconds(2))
            .WithFixedInterval())))
    .AddSaOutboxUsingPostgreSql(cfg => cfg
        .WithDataSource(...)
        .WithPollingBudget(TimeSpan.FromMinutes(1)));
```

Итоговые настройки групп — секция конфигурации и callback применяются после бюджета и перекрывают его:

| Группа | `Interval` | `IdleMaxInterval` | `InitialDelay` | `MaxProcessingIterations` | Источник |
|---|---|---|---|---|---|
| `orders` | 15 с | 45 с | 5 с | −1 | `WithPollingBudget(1 мин)` |
| `audit` | 2 с | 0 (фиксированный) | 5 с | −1 | callback перекрыл `Interval` и `IdleMaxInterval` |

Тот же результат для `audit` можно задать и конфигурацией, без callback'а:

```jsonc
{
  "DeliveryGroups": {
    "audit": { "Interval": "00:00:02", "IdleMaxInterval": "00:00:00" }
  }
}
```

> Бюджет — это **дефолт, а не жёсткий предел**: если группа переопределила `Interval` / `IdleMaxInterval`, её худший случай считается по её значениям.

### Ручная настройка (`WithPolling`)

```csharp
.WithPolling((_, polling) => polling
    .UseProfile(PgPollingProfile.Balanced)
    .WithPerTenantParallelism(4)                      // много тенантов у одной группы
    .WithBatchingWindow(TimeSpan.FromSeconds(1)))     // осознанно: влияет и на ретраи Warn
```

### Что намеренно не трогается

- `BatchingWindow` — `null` по умолчанию: окно служит ещё и паузой для `Warn` без явной postpone, поэтому менять его «заодно» нельзя.
- `LockDuration` / `LockRenewal` / `LookbackInterval` / `MaxBatchSize` / `MaxDeliveryAttempts` — решения уровня группы, у них свои дефолты.
- `PerTenantMaxDegreeOfParallelism` — задаётся только явно (`WithPerTenantParallelism`).
- `Paused` / `AsSingleton` — не настройки опроса (см. `PgOutboxDeliveryOptions`).

Все значения валидируются при первом резолве `PgPollingSettings`: `Interval > 0`, `IdleMaxInterval ≥ Interval` (когда включён), `InitialDelay ≥ 0`, `MaxProcessingIterations ≥ -1`.
