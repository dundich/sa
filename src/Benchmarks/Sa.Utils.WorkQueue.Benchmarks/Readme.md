# WorkQueue stress test

[← Sa.Utils.WorkQueue](../../Libraries/Misc/Sa.Utils.WorkQueue/Readme.md)

Run from the repository root in a separate process.

```bash
timeout 150s dotnet run --project src/Benchmarks/Sa.Utils.WorkQueue.Benchmarks -c Release -- --stress
```

This mode caps the process ThreadPool at two workers. It checks 200 pause/resume cycles
with 128 asynchronous items each and races a write against shutdown and disposal 200 times.
A count mismatch, an enabled queue after shutdown or a timeout fails the run. The external
timeout also covers a stalled ThreadPool that cannot schedule its own timeout continuation.
Allocations are process-wide bytes per pause/resume cycle, including the test handler.

## Cost of returning a result

```bash
dotnet run --project src/Benchmarks/Sa.Utils.WorkQueue.Benchmarks -c Release -- --results
```

Compare ordinary enqueue and per-call results with one reader, the same reference input,
a synchronous processor and 50 batches of 1024 requests after warmup. Each batch waits
for idle. The result case also awaits each task and reuses a task array. The processor
returns a cached integer task. The token cases use a shared cancellable token.
The timeout case adds a 30-second start deadline to each call.
B/op includes allocations across all threads, including cancellation and scheduling.
It measures allocation traffic, not retained memory or individual request latency.

The `batch` rows measure `ExecuteManyAsync` with the same inputs and include the returned
array. The `result` rows measure separate `ExecuteAsync` calls using a reusable task array.
