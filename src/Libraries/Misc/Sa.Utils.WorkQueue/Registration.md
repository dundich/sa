# Register a processor and bind options

[← Sa.Utils.WorkQueue](Readme.md) · [Русский](Registration-ru.md)

## Quick Start

### 1️⃣ Implement your task processor

```csharp
public sealed class OrderWork(ILogger<OrderWork> logger) : ISaWork<OrderInput>
{
    public async Task Execute(OrderInput input, CancellationToken ct)
    {
        logger.LogInformation("Processing order {OrderId}", input.OrderId);
        await ProcessOrderAsync(input, ct); // Your business logic
    }
}
```

### 2️⃣ Register with DI

```csharp
builder.Services.AddSaWorkQueue<OrderInput>(
    configure: b => b
        .UseProcessor<OrderWork>()
        .WithReaderCancellationOrder(SaReaderCancellationOrder.RoundRobin)
        .WithStatusCallback((input, result) =>
        {
            // logger.LogDebug("Order {Id} → {Status}", input.OrderId, result.Status);
        })
        .FromConfiguration("WorkQueue"));
```

The serializable half (capacity, concurrency, strategies, timeouts) can live in
`appsettings` — see [Configuration from appsettings](#configuration-from-appsettings-microsoftextensionsoptions).
The callback may also need services from the container — use the builder's `Configure`
escape hatch:

```csharp
b.Configure((sp, opts) =>
{
    var log = sp.GetRequiredService<ILogger<OrderWork>>();
    return opts.WithStatusCallback((input, result) =>
        log.LogInformation("Order {Id} → {Status}", input.OrderId, result.Status));
})
```

### 3️⃣ Use via injection

```csharp
public class OrderService(ISaWorkChannel<OrderInput> queue)
{
    // false only in Skip mode, when the buffer was full and the item was dropped
    public async Task<bool> SubmitAsync(OrderInput order, CancellationToken ct)
        => await queue.EnqueueAsync(order, ct);

    public async Task WaitForCompletionAsync(CancellationToken ct)
        => await queue.WaitForIdleAsync(cancellationToken: ct);

    public bool IsIdle() => queue.IsIdle();
    public int Pending => queue.QueueTasks;
}
```

## Configuration

All parameters are immutable record fields with fluent `With*` methods on `SaWorkQueueOptions<TInput>`:

```csharp
SaWorkQueueOptions<TInput>.Create(processor)
    .WithConcurrencyLimit(int)                    // Concurrency limit (default: CPU count)
    .WithQueueCapacity(int)                       // Channel capacity (default: equals MaxConcurrency)
    .WithMaxConcurrency(int)                      // Absolute ceiling of readers (default: CPU count)
    .WithSingleWriter(bool)                       // Optimisation for single-writer scenarios
    .WithReaderCancellationOrder(enum)             // Lifo | Fifo | RoundRobin | Random
    .WithReaderCancelMode(enum)                   // Hard | Soft — in-flight work on reader removal
    .WithEnqueueStrategy(enum)                    // Wait | Skip | Throw — behaviour when the buffer is full
    .WithMaxPendingWriters(1024)
    .WithProducerCancellation(enum)               // Observe | Detached — keep or drop the producer's token after acceptance
    .WithStatusCallback(Action<TInput, SaWorkResult>)
    .WithHandleItemFaulted(Func<TInput, Exception, SaExecutionErrorStrategy>)
    .WithItemDisplayName(Func<TInput, string>)    // Custom display name for logging
    .WithShutdownTimeout(TimeSpan)                 // Max wait for readers on shutdown/dispose (default: 30s)
    .WithTimeProvider(TimeProvider)                // Clock for every bounded wait (default: System; tests only)
```

`WithTimeProvider` exists so that `ShutdownTimeout` can be exercised without sleeping
through it — every wait in the queue is measured on this clock, so pointing it at a
controllable one makes a 30-second timeout expire instantly. It governs waits only, never
the processors, so a clock that jumps cannot corrupt a queue's state. Leave it alone in
production code.

### Creating options

```csharp
// Via ISaWork<TInput> implementation
var opts = SaWorkQueueOptions<OrderInput>.Create(new OrderWork(logger));

// Via delegate (no class needed)
var opts = SaWorkQueueOptions<OrderInput>.Create(async (input, ct) => {
    await ProcessAsync(input, ct);
});
```

## Configuration from appsettings (Microsoft.Extensions.Options)

The serializable half of the queue lives in `SaWorkQueueSettings` and goes through the
standard options pipeline — bind a section with `.FromConfiguration(...)`:

```json
{
  "WorkQueue": {
    "ConcurrencyLimit": 4,
    "QueueCapacity": 100,
    "MaxConcurrency": 16,
    "SingleWriter": false,
    "EnqueueStrategy": "Wait",
    "ProducerCancellation": "Detached",
    "MaxPendingWriters": 1024,
    "ReaderCancelMode": "Hard",
    "ReaderCancellationOrder": "RoundRobin",
    "ShutdownTimeout": "00:00:30"
  }
}
```

```csharp
builder.Services.AddSaWorkQueue<OrderInput>(
    b => b
        .UseProcessor<OrderWork>()
        .FromConfiguration("WorkQueue"));
```

The same delegate also owns the settings pipeline — `.Options(...)` hands you the
standard `OptionsBuilder<SaWorkQueueSettings>`, so there is one configuration channel
for everything:

```csharp
builder.Services.AddSaWorkQueue<OrderInput>(
    b => b
        .UseProcessor<OrderWork>()
        .WithQueueCapacity(64)                      // code default — config wins over it
        .FromConfiguration("WorkQueue")             // section binding — wins over code
        .Options(o => o                             // escape hatch — beats config
            .Configure(x => x.ConcurrencyLimit = 4)
            .Validate(x => x.QueueCapacity > 0, "QueueCapacity must be positive")));
```

Details worth knowing:

- **One named options instance per item type** (`typeof(TInput).FullName`), so queues of
  different item types in one container bind from different sections and never see each
  other's values.
- **Precedence.** The pipeline runs: builder `With*` code defaults → `BindConfiguration`
  → the builder's `Options(...)` actions → validation. The binder only overwrites keys the
  section contains, so **configuration wins over code** and everything the section does
  not mention keeps its code value; a `Configure` inside `Options(...)` (and the builder's
  queue-level `Configure`, which runs at resolve) beats configuration.
- **Validation.** `SaWorkQueueSettingsValidator` (`IValidateOptions`, AOT-safe) checks the
  same rules the queue constructor enforces — `QueueCapacity` ≥ 1, `ConcurrencyLimit` ≥ 0,
  `MaxConcurrency` ≥ 0, positive `ShutdownTimeout` — and `ValidateOnStart()` turns a bad
  section into an `OptionsValidationException` at host start rather than deep in a run.
- **Snapshot.** Settings are read once, when the queue is created; reloading configuration
  does not touch a running queue. `ConcurrencyLimit` remains mutable at runtime through the
  queue property.
