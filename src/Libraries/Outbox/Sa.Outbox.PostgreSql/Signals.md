# Pg Outbox metrics and traces

[← Sa.Outbox.PostgreSql](Readme.md) · [Русский](Signals-ru.md)

In [appsettings.json](QuickConfig.md) replace `Outbox.Metrics` and add `Outbox.Telemetry` and the top-level `Otel` section. Keep your connection settings.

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

## Subscribe in the host

With a host reference to a `Sa.Otel` version supporting `WithOutbox` and `WithPartitions`, register before `Build()`.

```csharp
using Sa.Otel;

builder.Services.AddSaOtel(otel => otel
    .FromConfiguration(builder.Configuration)
    .WithOutbox()
    .WithPartitions());
```

For custom names pass the same values to the subscriber, e.g. `.WithOutbox(sourceName: "Orders.Trace", meterName: "Orders.Metrics")`. OTLP export frequency is independent of database polling.

## Collection cost

- `Minimal` keeps local events. `Production` samples without exact message counts. `Diagnostics` adds counts and tenant tags. Explicit values override a preset.
- `PerInstance` polls on each replica. `SingleInstance` uses a PostgreSQL advisory lock and a dedicated leader connection. `Disabled` stops background polling.
- Limit tenant tags to selected instruments. Inspect [cursor lag](Cursors.md) for one consumer group.
