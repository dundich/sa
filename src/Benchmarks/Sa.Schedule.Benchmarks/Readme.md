# Sa.Schedule iteration allocations

[← Sa.Schedule](../../Libraries/Misc/Sa.Schedule/Readme.md)

Run from the repository root with the .NET 10 and 11 SDKs.

```bash
dotnet build src/Benchmarks/Sa.Schedule.Benchmarks -c Release
DOTNET_TieredCompilation=0 dotnet src/artifacts/bin/Sa.Schedule.Benchmarks/release/Sa.Schedule.Benchmarks.dll
```

The executable uses the real scheduler and Microsoft DI with one slot. There is no timer, interceptor, snapshot history or application I/O. Each scenario warms up for 20,000 iterations. The meter samples `GC.GetTotalAllocatedBytes(true)` and `Stopwatch` at the same point in two executions. This includes continuations on other threads and, for `PerIteration`, one complete scope lifecycle per measured iteration. Provider construction, startup, the initial scope and shutdown fall outside the interval.

## Reference run

Median bytes allocated per iteration over five pairs of Release runs on Linux x64, .NET 10.0.15, 8 logical processors, workstation GC, tiered compilation disabled. The baseline uses the scheduler at `1f3de84` with the same jobs and meter. To run against that API, omit `WithScopeLifetime` and pass the lifetime token as the sole positional argument to `StartAsync`.

| Job | Iterations per run | Before | PerRun | PerIteration |
| --- | ---: | ---: | ---: | ---: |
| Completed task | 300,000 | 0 | 0 | 368 |
| Completed task with a scoped `IDisposable` | 300,000 | 0 | 0 | 488 |
| One `Task.Yield()` | 50,000 | 240 | 240 | 608 |

`PerRun` reuses a job and its scoped dependencies within each slot. Choose `PerIteration` when each execution needs fresh state or when resources should be released before waiting for the next execution. Actual job dependencies, interceptors, asynchronous disposal and history can add allocations.

The counter covers the process, so unrelated runtime work can introduce small variations. The executable also prints elapsed nanoseconds per iteration. Thread scheduling varied substantially across these runs, especially for `Task.Yield()`. Use repeated runs on a quiet machine for latency comparisons.
