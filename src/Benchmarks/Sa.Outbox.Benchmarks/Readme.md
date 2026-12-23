# Outbox allocation measurements

[← Sa.Outbox](../../Libraries/Outbox/Sa.Outbox/Readme.md)

Run a Release build and execute the benchmark without concurrent builds or integration tests.

```bash
dotnet run --project src/Benchmarks/Sa.Outbox.Benchmarks -c Release
DOTNET_TieredCompilation=0 dotnet run --project src/Benchmarks/Sa.Outbox.Benchmarks -c Release --no-build
```

The second invocation disables tier transitions for a separate, fully optimized JIT comparison.
Use the same runtime configuration for both revisions. Default tiering can include temporary
boxing costs while generic interface calls are being optimized.

The benchmark uses a synchronous `NullBulkWriter`. It measures the publisher and delivery
objects without database I/O or serialization. Allocation totals come from
`GC.GetTotalAllocatedBytes` and are divided by messages processed. Values are rounded to one
decimal place, so `0.0` means below that reporting precision. Fixed per-call and process costs
are amortized over a batch. Timing on a shared development machine is indicative.

The publication cases cover reference payloads, large structs, `IOutboxPublishable` structs,
single-tenant grouping, explicit trace ids and an ambient W3C Activity. The latter two cases
exercise the 0.23 publication options and automatic HTTP-style trace inheritance.

## Local 0.23 comparison

.NET 10.0.15, workstation GC, eight logical cores, `DOTNET_TieredCompilation=0`.
Two sequential comparisons used opposite execution orders. The baseline was built from
the commit preceding the API refactor in an isolated checkout. Times below are ranges
across two runs in nanoseconds per message. All listed scenarios reported 0.0 B/message.

| Scenario | Before, ns/message | After, ns/message |
|---|---:|---:|
| `publish/batch/ref` | 1333–1365 | 1210–1215 |
| `publish/single/ref` | 1475–1516 | 1415–1504 |
| `publish/single/explicit-trace` | — | 286–351 |
| `publish/single/ambient-trace` | — | 488–495 |
| `publish/batch/large-struct` | 1476–2017 | 1590–1770 |
| `publish/batch/struct-publishable` | 1318–1329 | 1237–1281 |
| `publish/batch/struct-publishable/tenant` | 1217–1265 | 1318–1466 |

The tenant-grouped struct case was slower in both runs. These short measurements cannot
establish an overall speed improvement. Unchanged delivery scenarios also showed timing
variation. The allocation result applies to this optimized, synchronous writer setup.
Default tiered execution showed transient allocations in the struct case during optimization.
Provider serialization, network I/O and allocations from asynchronous completion are outside
these measurements.

## Follow-up with span propagation

Two further runs used the same runtime and GC settings. The single-tenant struct array took
1130–1175 ns/message immediately before the array traversal change and 1130–1184 ns/message
afterward. Both reported 0.0 B/message. The earlier slowdown did not reproduce consistently.

| Scenario | ns/message | B/message |
|---|---:|---:|
| Eight tenants in one batch | 1150–1233 | 19.3 |
| Telemetry disabled | 1450–1582 | 0.0 |
| Listener recording publish and store spans | 2560–3276 | 1336.0 |
| Async writer with one Task.Yield and telemetry disabled | 4094–5135 | 535.5–536.0 |

The listener records all spans without an exporter. The async case includes scheduling
and continuation costs. Neither case includes network or serialization work.
