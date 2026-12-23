# Configure publishing and serialization

[← Configuration](Readme.md) · [Русский](Publishing-ru.md)

## PublishBatchAsync Settings

`WithPublishSettings` customizes `OutboxPublishSettings` (currently `MaxBatchSize`, default 256) for one outbox
scope:

```csharp
builder.Services.AddSaOutbox(builder => builder
    .WithPublishSettings((_, settings) => settings.WithMaxBatchSize(1024)),
    scopeKey: "billing");
```

The record is immutable, so the delegate receives the current instance and returns the next one. That
is the contract: an `Action<OutboxPublishSettings>` could only mutate a copy nobody used, which made
every call a silent no-op. **Migration:** rewrite an `Action`-shaped call as
`(_, settings) => settings.WithMaxBatchSize(n)`; a statement-body lambda must return the settings.

The delegate is keyed by the outbox scope, so each provider keeps its own publish settings; the
default provider also exposes them unkeyed. Several calls for one scope compose in registration
order — each receives the previous result — while a repeated `AddSaOutbox` for the same scope
replaces the callbacks it recorded before instead of applying them twice.

### Publication failures

A storage failure surfaces as `Sa.Outbox.Exceptions.OutboxPublishException`. It exposes `Sent` (how
many messages were **accepted** before the failing chunk) and `Items` (the payload id and trace id of
each message in that chunk). A retry keeps the same trace id only when the caller supplied it; an id
the outbox generated is reported for correlation and idempotency but cannot be fed back through
`PublishBatchAsync`. `Sent` and `Items` are best effort, not an exact ledger: chunks before the failing one stay
accepted, and a provider that writes before its own bookkeeping — Redis appends the stream entries
before updating the tenant set — may already have stored part of the reported chunk. Retrying is
therefore at-least-once and must be idempotent on the payload id. Publishing inside a caller-supplied
transaction changes what `Sent` means: nothing is committed until that transaction commits, so the
earlier chunks roll back with it. Cancellation, argument errors and an unsupported publish context are
not wrapped and reach the caller unchanged; every other exception, including an unexpected provider
failure, is treated as a storage failure so the failing chunk is never lost. The tenant-grouping
overloads (`PublishBatchAsync(messages, getTenantId)` and the `IOutboxPublishable` one) publish one tenant at a
time, but a failure in a later group still reports everything the earlier groups accepted in `Sent`.

## Serialization

`IOutboxMessageSerializer` lives in the core (`Sa.Outbox.Serialization`) and is the **single**
serialization strategy: a provider stores what it writes and reads what it produced, so the
serializer is registered once and applies to publishing and delivery, whichever provider is used.

The core registers `JsonOutboxMessageSerializer` (UTF-8 JSON, reflection-based) as a fallback. A
provider with no serializer of its own uses it; to replace it, register the serializer either at the
core level — one call for every provider — or through a provider's `WithMessageSerializer(...)`:

```csharp
builder.Services
    .AddSaOutbox(builder => builder
        .WithMessageSerializer<MyJsonSerializer>()   // or an instance / a factory
    )
    .AddSaOutboxUsingPostgreSql(cfg => cfg.WithDataSource(...));
```

```csharp
// Override for this PostgreSQL provider only.
builder.Services.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithMessageSerializer(MyJsonSerializer.Instance));
```

Implement `Sa.Outbox.Serialization.IOutboxMessageSerializer`. Core configuration sets the shared serializer. PostgreSQL overrides it only for the configured provider key, including the default key.

`OutboxPayloadCodec` is the matching byte bridge for providers that store a payload as a
self-contained array (Redis streams): it serializes through a pooled stream and returns an
exact-size array.

For Native AOT, supply a source-generated `JsonSerializerContext`-based serializer (or another
non-reflection format) and deploy the same serializer on the publishing and consuming side before
the first message is written.
