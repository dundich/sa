# Метрики и настройка доставки

[← Sa.Outbox](Readme-ru.md) · [English](Monitoring.md)

## Метрики

Outbox пишет метрики, совместимые с OpenTelemetry, в `System.Diagnostics.Metrics.Meter` с именем
`{ApplicationName}.Sa.Outbox` (`OutboxTelemetryNames.MeterName`). Это имя нужно передать провайдеру
метрик — иначе ничего не записывается:

```csharp
builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics
    .AddMeter("Billing.Api.Sa.Outbox")   // или AddMeter(telemetry.Names.MeterName)
    .AddOtlpExporter());
```

| Инструмент | Тип | Единица | Атрибуты | Смысл |
|---|---|---|---|---|
| `outbox.publish.messages` | Counter | `{message}` | `outbox.provider`, `outbox.part` | Сколько сообщений провайдер реально записал, по чанкам |
| `outbox.deliver.messages` | Counter | `{message}` | `outbox.provider`, `outbox.consumer_group`, `outbox.outcome` | Подтверждённые доставки по итоговому статусу |
| `outbox.deliver.unconfirmed` | Counter | `{message}` | `outbox.provider`, `outbox.consumer_group` | Число сообщений без подтверждения при возврате пакета |
| `outbox.deliver.duration` | Histogram | `s` | `outbox.provider`, `outbox.consumer_group` | Время непустого прохода от вызова аренды до записи статусов |
| `outbox.deliver.inflight` | UpDownCounter | — | `outbox.provider`, `outbox.consumer_group` | Число сообщений в активных обработчиках |
| `outbox.backlog.messages` | ObservableGauge | `{message}` | `outbox.provider`, `outbox.consumer_group` | Задачи, которые цикл доставки арендует на следующем опросе |
| `outbox.delivery.age` | ObservableGauge | `s` | `outbox.provider`, `outbox.consumer_group` | Возраст самой старой арендуемой задачи от создания сообщения |

При входе в обработчик `outbox.deliver.inflight` увеличивается на размер пакета,
при выходе уменьшается на ту же величину. Исключения подписчиков гистограмм
`outbox.deliver.batch.size` и `outbox.deliver.attempts` не нарушают этот баланс.

Для обычных сообщений счётчик обновляется после подтверждения всей партии. В PostgreSQL повреждённые сообщения обрабатываются по одному до вызова консьюмера. Каждый подтверждённый переход в статус 508 увеличивает `dead` на единицу. При потере аренды или сбое обработчика повреждённых сообщений счётчик не меняется.

В Redis при превышении `MaxDeliveryAttempts` счётчик `dead` увеличивается на число записей, подтверждённых командой `XACK`. Отказ обработчика и повторное подтверждение одной записи не увеличивают счётчик.

`outbox.outcome` — ограниченный набор: `ok` (`Ok`..298), `aborted` (299 — консьюмер намеренно
отказался от обработки сообщения), `postponed` (103), `retry` (`Retry` и 4xx), `dead` (5xx, включая
`MaximumAttemptsError`), `skipped` (`MovedPermanently`/301 и всё вне этих диапазонов), — поэтому текст
ошибки консьюмера в теги не попадает. Тенант, id сообщения и trace id остаются в трейсах и логах.

`outbox.provider` в метрике — это **ключ провайдера** (scope key, под которым провайдер
зарегистрирован; по умолчанию `outbox`), потому что именно он различает двух провайдеров одного вида.
В спане `outbox.store` тот же атрибут несёт **имя** провайдера из его дескриптора (`PostgreSql`);
расхождение намеренное, поскольку имя не отличает один PostgreSQL-провайдер от другого.

Два gauge есть только у провайдера, который регистрирует `IOutboxBacklogProbe` (PostgreSQL
регистрирует). Без пробы серий нет вообще, поэтому «провайдер не умеет» не выглядит как пустая
очередь. Снимок обновляется не чаще раза в 30 секунд, и первый скрейп после старта может быть
пустым: callback gauge синхронный, поэтому обновление идёт в фоне.

Базовые алерты: `outbox.delivery.age` выше SLA пять минут, любой прирост `dead`, устойчивая доля
`retry` (например выше 20% десять минут), монотонный рост backlog пятнадцать минут и
`outbox.publish.messages` на нуле при живом трафике приложения.

## Конфигурация

Регистрация консьюмеров, настройки потребления и публикации, сериализация, мультитенантность и
runtime-управление — в отдельном документе: [Configuration/Readme-ru.md](Configuration/Readme-ru.md).
