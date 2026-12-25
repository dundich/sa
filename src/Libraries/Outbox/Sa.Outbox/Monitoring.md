# Read metrics and configure delivery

[← Sa.Outbox](Readme.md) · [Русский](Monitoring-ru.md)

## Metrics

The outbox records OpenTelemetry-compatible metrics on a `System.Diagnostics.Metrics.Meter` named
`{ApplicationName}.Sa.Outbox` (`OutboxTelemetryNames.MeterName`). Register that name with your meter
provider or nothing is recorded:

```csharp
builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics
    .AddMeter("Billing.Api.Sa.Outbox")   // or AddMeter(telemetry.Names.MeterName)
    .AddOtlpExporter());
```

| Instrument | Type | Unit | Attributes | Meaning |
|---|---|---|---|---|
| `outbox.publish.messages` | Counter | `{message}` | `outbox.provider`, `outbox.part` | Messages the provider reported as inserted, per chunk |
| `outbox.deliver.messages` | Counter | `{message}` | `outbox.provider`, `outbox.consumer_group`, `outbox.outcome` | Confirmed deliveries by final status |
| `outbox.deliver.unconfirmed` | Counter | `{message}` | `outbox.provider`, `outbox.consumer_group` | Messages left unconfirmed when returning a batch |
| `outbox.deliver.duration` | Histogram | `s` | `outbox.provider`, `outbox.consumer_group` | Time one non-empty pass spends from the rent call to its persisted statuses |
| `outbox.deliver.inflight` | UpDownCounter | — | `outbox.provider`, `outbox.consumer_group` | Messages in active handlers |
| `outbox.backlog.messages` | ObservableGauge | `{message}` | `outbox.provider`, `outbox.consumer_group` | Tasks the delivery loop would rent on its next poll |
| `outbox.delivery.age` | ObservableGauge | `s` | `outbox.provider`, `outbox.consumer_group` | Age of the oldest rentable task, from the message's creation |

The handler adds the batch size to `outbox.deliver.inflight` on entry and subtracts
the same count on exit. Exceptions in listeners for `outbox.deliver.batch.size`
or `outbox.deliver.attempts` leave these updates balanced.

For regular batches the counter advances only after the whole batch is confirmed. PostgreSQL handles malformed payloads individually before invoking the consumer. Each confirmed transition to status 508 increments `dead` once. A lost lease or a failed poison handler leaves the counter unchanged.

When Redis entries exceed `MaxDeliveryAttempts`, `dead` increases by the number of entries acknowledged by `XACK`. Handler failures and duplicate acknowledgements do not increase the counter.

`outbox.outcome` is a bounded set — `ok` (`Ok`..298), `aborted` (299, a consumer that deliberately
gave up on the message), `postponed` (103), `retry` (`Retry` and 4xx), `dead` (5xx, including
`MaximumAttemptsError`), `skipped` (`MovedPermanently`/301 and anything outside those ranges) — so a
consumer's error text never becomes a tag. Tenant, message and trace ids stay in traces and logs; they
are not metric attributes.

`outbox.provider` on a metric is the outbox **provider key** — the scope key the provider was
registered under, `outbox` by default — because that is what tells two providers of the same kind
apart. The `outbox.store` span uses the same attribute name for the provider **name** from its
descriptor (`PostgreSql`); the two differ on purpose, since the name cannot distinguish two PostgreSQL
providers.

The two gauges exist only for providers that register `IOutboxBacklogProbe` (PostgreSQL does). A
provider without one publishes no series at all, so "cannot tell" never looks like an empty queue. The
sample is refreshed at most once every 30 seconds, and the first scrape after startup can still be
empty — the callback must be synchronous, so the refresh runs in the background.

Baseline alerts: `outbox.delivery.age` above your SLA for five minutes, any `dead` increment, a
sustained retry ratio (for example retry over 20% for ten minutes), a backlog that grows monotonically
for fifteen minutes, and `outbox.publish.messages` at zero while the application is handling traffic.

## Configuration

Consumer registration, consumption and publication settings, serialization, multi-tenancy and
runtime management — in a separate document: [Configuration/Readme.md](Configuration/Readme.md).
