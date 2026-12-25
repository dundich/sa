# Sa.Utils.WorkQueue

[Русский](Readme-ru.md)

High-performance async task queue for .NET with bounded capacity, dynamic concurrency scaling, and a type-safe API.

## Installation

```bash
dotnet add package Sa.Utils.WorkQueue
```

## Wait for an individual result

```csharp
using Sa.Utils.WorkQueue;

await using var queue = new SaWorkChannel<int, int>(
    (value, ct) => Task.FromResult(checked(value * value)),
    new SaWorkQueueSettings
    {
        MaxConcurrency = 4,
        ConcurrencyLimit = 2,
        QueueCapacity = 16,
        MaxPendingWriters = 8
    });

using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(30));
int square = await queue.ExecuteAsync(7, TimeSpan.FromSeconds(2), caller.Token);
Console.WriteLine(square); // 49
```

The two-second budget covers admission and waiting for a reader. Once execution starts,
only the caller and the pool can request cancellation. An exception from the processor
affects that call alone. See [result and shutdown contracts](Reference.md#result-queue).

## Process one item

```csharp
using Sa.Utils.WorkQueue;

var options = SaWorkQueueOptions.Create<int>((item, ct) =>
{
    Console.WriteLine(item);
    return Task.CompletedTask;
}).WithMaxConcurrency(2).WithConcurrencyLimit(2).WithQueueCapacity(16);

await using var queue = new SaWorkChannel<int>(options);
await queue.EnqueueAsync(42, CancellationToken.None);
await queue.WaitForIdleAsync();
await queue.ShutdownAsync();
```

The console prints `42`. Enqueueing only confirms admission. `WaitForIdleAsync` waits for processing to finish.

## Which limit should I change?

| Goal | Setting |
|---|---|
| Limit simultaneous work | `ConcurrencyLimit`, bounded by `MaxConcurrency`. Zero pauses readers. |
| Bound buffered items | `QueueCapacity`. A larger buffer absorbs bursts but keeps more payloads alive. |
| Limit waiting producers | `MaxPendingWriters` (default 1024). This counts waiting writes separately from buffered items. |

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Misc/Sa.Utils.WorkQueue)

- [Register a processor and bind options](Registration.md)
- [Scale workers and pause the queue](Concurrency.md)
- [Handle a full queue and failed work](Backpressure.md)
- [Queue API, memory and shutdown](Reference.md)
