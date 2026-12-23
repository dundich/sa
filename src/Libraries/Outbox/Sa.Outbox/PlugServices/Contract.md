# Implement and validate a provider

[← PlugServices: the provider plug point](Readme.md) · [Русский](Contract-ru.md)

## Public API

### Capabilities

```csharp
[Flags]
public enum OutboxProviderCapabilities
{
    None = 0,
    PublishContext  = 1 << 0,  // InsertBulk(..., context) really joins the caller's transaction
    TenantDetection = 1 << 1,  // IOutboxTenantDetector is present, CanDetect may be true
    LockExtension   = 1 << 2,  // ExtendDelivery is meaningful (lease renewal)
    Postponement    = 1 << 3,  // Postpone/Retry delays are honoured by the provider
}
```

The flags are declarative: diagnostics plus one validation rule (the `TenantDetection` capability requires a registered detector). They make known divergences explicit — Redis supports no publish context and ignores `Postpone/Retry` delays.

### Descriptor

```csharp
public sealed record OutboxProviderDescriptor(
    string Name,
    OutboxProviderCapabilities Capabilities = OutboxProviderCapabilities.None,
    string? Version = null)
{
    public bool Supports(OutboxProviderCapabilities capability);
}
```

`Version` is for logs and diagnostics; when omitted it is taken from the bulk writer's assembly.

### Registration

```csharp
// default provider key ("outbox")
public static IServiceCollection AddOutboxProvider(
    this IServiceCollection services,
    OutboxProviderDescriptor descriptor,
    Action<OutboxProviderBuilder> configure);

// explicit provider key — several providers in one container
public static IServiceCollection AddOutboxProvider(
    this IServiceCollection services,
    string providerKey,
    OutboxProviderDescriptor descriptor,
    Action<OutboxProviderBuilder> configure);

public sealed class OutboxProviderBuilder
{
    public OutboxProviderBuilder WithBulkWriter<T>()      where T : class, IOutboxBulkWriter;
    public OutboxProviderBuilder WithDeliveryManager<T>() where T : class, IOutboxDeliveryManager;
    public OutboxProviderBuilder WithTenantDetector<T>()  where T : class, IOutboxTenantDetector;
}
```

```csharp
services.AddOutboxProvider(
    new OutboxProviderDescriptor(
        "PostgreSql",
        OutboxProviderCapabilities.PublishContext
        | OutboxProviderCapabilities.TenantDetection
        | OutboxProviderCapabilities.LockExtension
        | OutboxProviderCapabilities.Postponement),
    provider => provider
        .WithBulkWriter<OutboxBulkWriter>()
        .WithDeliveryManager<OutboxDeliveryManager>()
        .WithTenantDetector<OutboxTenantDetector>());
```

Provider packages call it **before** `AddSaOutbox`; the order is not mandatory — `AddSaOutbox`
registers the same startup validator (see below), so the scope-key check runs either way.
`WithDeliveryManager` is optional: a publish-only provider omits it, which is valid while no
consumer groups exist.

### Registry

```csharp
public interface IOutboxProviderRegistry
{
    OutboxProviderDescriptor Descriptor { get; }
}
```

A singleton registered by `AddOutboxProvider`, usable by the application's health/diagnostics.

## Validation rules

| Check | When | Result |
|---|---|---|
| `Name` is not blank | `AddOutboxProvider` | `ArgumentException` |
| A bulk writer is registered (`WithBulkWriter`) | `AddOutboxProvider` | `InvalidOperationException` |
| A second provider with a **different** `Name` | `AddOutboxProvider` | `InvalidOperationException` |
| `AddOutboxProvider` repeated with the same `Name` | `AddOutboxProvider` | idempotent: the marker is replaced |
| A provider is registered under the resolved key | registry construction | `InvalidOperationException` |
| `IOutboxBulkWriter` is **registered** | registry construction | `InvalidOperationException` |
| `IOutboxDeliveryManager` is **registered** when groups exist | registry construction | `InvalidOperationException` |
| `TenantDetection` capability ⇒ detector is **registered** | registry construction | `InvalidOperationException` |
| Every consumer group names a registered provider (consistent `scopeKey`) | hosted validator | `InvalidOperationException` with the group's key and the provider list |

The registry checks look at **registrations** and never construct the provider's services
(`IServiceProviderIsService`): building a storage chain can open connections and load state, and the
registry is also read while delivery job settings are being built.

Trigger points:

1. `AddOutboxProvider` — static checks (name, writer, duplicate).
2. `OutboxProviderValidationHostedService` — registered by both `AddSaOutbox` and `AddOutboxProvider`
   (deduplicated by implementation type). It checks every consumer group's provider key, resolves the
   registry of every registered provider at host start, and logs each provider once. Because
   `AddSaOutbox` registers it, a group left without any provider fails the start even if the provider
   package was never called.
3. The delivery job settings build — when the registry is registered it is resolved and validated before the first tick, covering the case where the schedule was registered before the validator.

## Follow-ups

- **B (health/lifecycle):** implemented — the health report and the provider warm-up; the `Microsoft.Extensions.Diagnostics.HealthChecks` adapter remains an application-side mapping.
- **C (keyed):** implemented — keyed storage services, `(providerKey, groupId)` consumers/manager, and a
  startup `scopeKey` consistency check.
- In 0.23, PostgreSQL transactions use `PgOutboxPublishOptions.InTransaction`. Lease identity remains `OutboxRentToken`.

## Tests

- registration: writer/descriptor/version, missing writer, two different providers, repeated registration;
- registry: no provider, missing delivery manager with groups, publish-only without groups, `TenantDetection` without a detector;
- hosted validator: registered and starts; a group under a scope without a provider fails and names
  the group(s) and the scope; groups without any provider fail too; two providers with their own
  groups pass;
- PG/Redis: descriptor names and capability flags;
- the existing PG/Redis/core suites stay green.
