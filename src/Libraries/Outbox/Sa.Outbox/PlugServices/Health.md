# Check health, backlog and initialization

[← PlugServices: the provider plug point](Readme.md) · [Русский](Health-ru.md)

## Per-provider health (slice 3, part 1)

The core does not depend on `Microsoft.Extensions.Diagnostics.HealthChecks`: the contract is
transport-agnostic and the mapping is one line on the application side.

```csharp
public sealed record OutboxProviderHealthReport(
    string ProviderKey, bool Healthy, string? Reason = null, TimeSpan Latency = default);

public interface IOutboxProviderHealth
{
    ValueTask<OutboxProviderHealthReport> CheckAsync(CancellationToken cancellationToken = default);
}

public interface IOutboxHealth
{
    ValueTask<IReadOnlyList<OutboxProviderHealthReport>> CheckAsync(CancellationToken cancellationToken = default);
}
```

- A provider registers `IOutboxProviderHealth` **keyed**: PostgreSQL runs `SELECT 1` on its data
  source, Redis runs `PING`. A provider without a check is reported healthy (`Reason = null`) so
  adding one does not silently turn readiness red.
- `IOutboxHealth` (unkeyed singleton) walks every registered provider key, stamps `ProviderKey`,
  measures the latency, and turns a throwing check into `Healthy = false` with the error text — one
  broken check does not fail the aggregate.
- Endpoint example:

```csharp
app.MapGet("/health/outbox", async (IOutboxHealth health, CancellationToken ct) =>
{
    IReadOnlyList<OutboxProviderHealthReport> reports = await health.CheckAsync(ct);
    return reports.All(r => r.Healthy)
        ? Results.Ok(reports)
        : Results.Problem(string.Join("; ", reports.Where(r => !r.Healthy).Select(r => $"{r.ProviderKey}: {r.Reason}")));
});
```

## Backlog probe

`IOutboxBacklogProbe` is the optional keyed hook behind the `outbox.backlog.messages` and
`outbox.delivery.age` gauges (see the [metrics section](../Monitoring.md#metrics)):

```csharp
public sealed record OutboxBacklogTarget(
    string ConsumerGroup, TimeSpan LookbackInterval, TimeSpan BatchingWindow);

public sealed record OutboxBacklogEntry(string ConsumerGroup, long ReadyCount, TimeSpan OldestAge);

public interface IOutboxBacklogProbe
{
    ValueTask<IReadOnlyList<OutboxBacklogEntry>> GetBacklogAsync(
        IReadOnlyCollection<OutboxBacklogTarget> targets,
        CancellationToken cancellationToken = default);
}
```

- Registered **keyed** by provider key, next to `IOutboxProviderHealth`. A provider without one
  publishes no gauge series at all, so "this provider cannot tell" never looks like an empty queue.
- The core calls it from the metrics refresh loop — at most once per 30 seconds, never from the
  delivery path — reuses the answer for every scrape in between, and keeps the last good sample when
  the probe throws (one warning per outage, then debug).
- **One entry per requested group, including zero-count groups.** An empty result is reserved for
  "nothing to report" and must not be used for "empty queue": the difference is an absent series.
- The predicates must mirror the rent query — that is why the group's `LookbackInterval` and
  `BatchingWindow` travel in the target — or the gauge reports work the delivery loop will never rent.
- PostgreSQL implements it with one `SqlTrackBacklog` statement per group, aggregated over the
  provider's tenants: `SqlLockAndSelect`'s five rentable statuses and its two-sided window, without the
  part/payload-type predicates (a group is bound to one message type).

## Provider warm-up (init/lifecycle)

Provider services are lazy, so "the host started" does not mean "the storage is ready".
`IOutboxProviderInitializer` is an optional keyed hook that runs **before the first delivery cycle**:

```csharp
public interface IOutboxProviderInitializer
{
    ValueTask InitializeAsync();
}
```

- The core keeps `OutboxProviderInitialization`: one `Task` per provider key, shared by every group
  of that provider. After success it is an instant no-op; after a failure the entry is removed and
  the next tick retries the warm-up.
- `DeliveryJob` awaits the gate before `ProcessMessages`; a warm-up failure goes through the job's
  usual error policy (`ThenCloseApplication`) instead of surfacing on a random tick.
- The wait observes the caller's `CancellationToken` (shutdown does not wait for a connection); the
  hook itself takes no token, because the warm-up is shared by every group of the provider and must
  not be cancelled by one caller's token. The provider's own command timeouts bound it.
- Registration order of the provider and the core does not matter — the gate is lazy, not a hosted
  service.
- Implementations: PG runs `SELECT 1` on its data source; Redis runs `PING`. A provider without an
  initializer is valid (its first command already opens the connection lazily).

## Disabling a provider

Both provider configurators expose `WithEnabled(bool enabled = true)`. It is evaluated when the
registration is applied, not per delivery cycle, so it is a *deployment* switch rather than a runtime
flag:

```csharp
services.AddSaOutboxUsingPostgreSql(pg => pg
    .WithEnabled(configuration.GetValue("Outbox:PostgreSql:Enabled", true))
    .WithDataSource(...));
```

A disabled provider applies nothing: no settings, no keyed data source or Redis connection (so an
absent server cannot fail startup validation), no serializer/poison overrides — and `Setup` returns
before registering the core, the consumer groups and the `Sa.Schedule` jobs of that scope. The
disabled key therefore never reaches `IOutboxProviderRegistry`, so the startup scope-key check does
not complain either. Other providers keep working; `Enabled` is `true` by default.

In the split registration form (`AddSaOutbox` + `AddSaOutboxUsing...`) the core still registers the
consumer groups of that scope, so a disabled provider makes the startup scope-key check fail and name
them. Skip `AddSaOutbox` for that scope too, or use the one-call form, which `Setup` short-circuits
before registering the core.
