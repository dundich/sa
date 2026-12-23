# Run handlers

[← Configuration](Readme.md) · [Русский](Handlers-ru.md)

Inside `WithDeliveries(groups => { ... })`, choose a message type and a group ID. Import `Sa.Outbox.Delivery` to use the delegate overloads. The examples below are alternatives for the same group.

## Inject a service

Register `IEmailSender` in your application. The first parameter receives the payload and the last receives the cancellation token. You can request up to four services between them.

```csharp
groups.AddConsumer<OrderCreated>("email")
    .WithMaxBatchSize(16)
    .WithMaxDeliveryAttempts(5)
    .Run<IEmailSender>(async (order, sender, ct) =>
    {
        await sender.SendAsync(order.Id, ct);
    });
```

The default is one message with no batching window. Here Outbox fetches up to 16 messages and calls the handler sequentially. Each call has its own DI scope and, when tracing is enabled, its own trace context. Outbox saves outcomes together.

Successful completion acknowledges the message. An ordinary exception schedules a delayed retry while attempts remain. Other messages continue. Forward `ct` and allow for redelivery after shutdown.

## Infer service types

Give all parameters explicit types to let the compiler infer the type arguments to `Run`. Use `Configure` for additional settings. Settings apply in call order after provider configuration.

```csharp
groups.AddConsumer<OrderCreated>("email")
    .Configure((_, options) => options.WithLockDuration(TimeSpan.FromMinutes(2)))
    .Run(static async (OrderCreated order, IEmailSender sender, CancellationToken ct) =>
    {
        await sender.SendAsync(order.Id, ct);
    });
```

The handler returns a `ValueTask`. For a service returning `Task`, use `async` and `await` as shown. A service returning `ValueTask` can return its result directly.

## Defer a message or stop retries

Use `RunWithContext` for decisions based on the tenant, attempt count or payload. The second argument is an `IDeliveryContext`. It can be followed by up to four injected services. Without services the signature is `(order, ctx, ct)`.

```csharp
groups.AddConsumer<OrderCreated>("email")
    .RunWithContext<IEmailSender>(async (order, ctx, sender, ct) =>
    {
        if (string.IsNullOrWhiteSpace(order.Id))
        {
            ctx.Aborted("Missing order ID");
            return;
        }

        await sender.SendAsync(order.Id, ct);
    });
```

| Action | Outcome |
|---|---|
| Complete successfully | Automatic acknowledgement |
| `ctx.Postpone(TimeSpan.FromMinutes(5))` | Defer without consuming an attempt |
| `ctx.Retry(TimeSpan.FromSeconds(30))` | Retry and count the attempt |
| `ctx.Warn(ex)` | Recoverable failure subject to the attempt limit |
| `ctx.Fail(ex)` | Permanent failure without a retry |
| `ctx.Aborted("reason")` | Intentionally skip the message |

Return after selecting an outcome. A later ordinary exception preserves that decision. Host cancellation interrupts delivery, so the outcome might not be persisted.

Read `TenantId`, `OutboxId`, `PayloadId`, `TraceId` and `Attempt` (the number of prior attempts) during the invocation only. For batches use `Run` and each item's context.

## One call per batch

```csharp
groups.AddBatchConsumer<OrderCreated>("email")
    .WithMaxBatchSize(64)
    .Run<IEmailBatchSender>((messages, sender, ct) =>
        sender.SendBatchAsync(messages, ct));
```

Here `SendBatchAsync` accepts `ReadOnlyMemory<IOutboxContextOperations<OrderCreated>>` and a cancellation token and returns `ValueTask`. One scope serves the batch. The service can set [per-message outcomes](../Delivery.md) and [start individual spans](Tracing.md). Never retain the memory or contexts after returning. Use `IBatchConsumer<T>` if you also need settings and the selection filter.

## Lifetime and registration errors

- Without service parameters the handler runs without a new scope. With services Outbox creates one scope per invocation and disposes it after completion, including failure or cancellation.
- A group shares its delegate. Avoid capturing mutable state across concurrent calls or capturing scoped services.
- Call `Run` or `RunWithContext` exactly once before leaving `WithDeliveries`. The built-in .NET container checks service registrations when group settings are built. It resolves instances during delivery.
