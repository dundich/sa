# Outbox allocation measurements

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
