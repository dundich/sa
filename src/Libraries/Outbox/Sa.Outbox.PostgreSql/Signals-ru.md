# Метрики и трассировка Pg Outbox

[← Sa.Outbox.PostgreSql](Readme-ru.md) · [English](Signals.md)

В [appsettings.json](QuickConfig-ru.md) замените `Outbox.Metrics` и добавьте `Outbox.Telemetry` и корневую секцию `Otel`. Сохраните параметры подключения.

```json
{
  "Outbox": {
    "Metrics": {
      "Profile": "Production",
      "CollectionMode": "SingleInstance",
      "Tags": { "TenantId": false },
      "Backlog": { "IncludeTenantId": true, "RefreshInterval": "00:00:30" },
      "Cursors": {
        "IncludeTenantId": true, "RefreshInterval": "00:01:00",
        "IncludeMessageCount": false, "IncludeLagAge": true
      },
      "Partitions": { "RefreshInterval": "00:15:00" }
    },
    "Telemetry": { "Enabled": true, "AutoStartConsumerSpan": true }
  },
  "Otel": {
    "ServiceName": "Orders.Api",
    "OtlpEndpoint": "http://localhost:4317",
    "EnableMetrics": true, "EnableTracing": true,
    "TraceSampleRatio": 0.1, "MetricExportInterval": "00:00:15"
  }
}
```

## Подписка в приложении

В хосте с пакетом `Sa.Otel`, поддерживающим `WithOutbox` и `WithPartitions`, добавьте регистрацию перед `Build()`.

```csharp
using Sa.Otel;

builder.Services.AddSaOtel(otel => otel
    .FromConfiguration(builder.Configuration)
    .WithOutbox()
    .WithPartitions());
```

При собственных именах передайте их и подписчику, например `.WithOutbox(sourceName: "Orders.Trace", meterName: "Orders.Metrics")`. Интервал экспорта OTLP не задаёт частоту SQL-запросов.

## Стоимость наблюдения

- `Minimal` оставляет локальные события. `Production` собирает статистику без точного подсчёта сообщений. `Diagnostics` включает подсчёт и детализацию по тенантам. Явные параметры переопределяют профиль.
- `PerInstance` опрашивает БД на каждой реплике. `SingleInstance` использует advisory lock PostgreSQL и выделенное соединение лидера. `Disabled` отключает фоновый опрос.
- Ограничьте `TenantId` нужными группами метрик. Для отдельной группы доступны [курсор и отставание](Cursors-ru.md).
