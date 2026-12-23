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
