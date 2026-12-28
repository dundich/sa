# PostgreSQL retirement benchmark

The recorded plans below predate the sequence-only message identity. To measure the current schema, run in the repository root with .NET 10, Docker and restored packages. Explicit tests create disposable PostgreSQL databases.

```bash
export DOTNET_PROCESSOR_COUNT=3
for test in LiveCleanupTests.Continuous LiveCleanupTests.Losses CleanupScaleTests.Million; do
  dotnet run --no-restore --project src/Tests/Sa.Outbox.PostgreSqlTests -f net10.0 -- -method "*$test" -explicit only -showLiveOutput
done
```

## Four scenarios under concurrent commits

PostgreSQL 15.19 Debian x86-64, work_mem 4 MB, shared_buffers 128 MB. Shared Linux host with 15.48 GiB RAM and substantial disk contention. Three runs per configuration. Each run inserts 1,000,000 original messages with 64-byte payloads, creates 1,000,000 tasks for one group in the next day's partition and settles them. In each round the default pair runs before the strict pair. Every scenario gets a separate fresh seed. Four clients then exercise two tenants with one publication and one confirmation loop per tenant. Confirmation uses a prebuilt pool of 100,000 current tasks per tenant. Each transaction inserts one message or writes one delivery and updates one task. Timings include COMMIT and exclude the 1 ms pause. Load uses direct PostgreSQL commands, excluding application serialization, COPY batching and consumer time. Maintenance runs the actual keyed CleanAsync with a 240 s client command timeout. The synthetic current date is in 2090. Positive fixture IDs isolate the confirmation pool. No requeue operations are timed.

1. Baseline without unfinished-task index or coordination trigger.
2. Default ARCHIVE by age, no completion check.
3. Protection configured, no cleanup.
4. Concurrent protected ARCHIVE of the old Message leaf. No task trigger or extra active-task index in any mode.

The two managers use ArchiveAfter(TimeSpan.Zero) and the same archive schema. Modes 1 and 3 issue identical fresh SQL with maintenance idle. Their difference measures run-to-run variance. An independent provider test traces Npgsql commands with protection off and on (publish/rent/confirm 2/4/1 on both warm paths).

Observation starts after 500 ms. All windows last at least 4 s. Modes 2 and 4 include the entire cleanup through return. For short cleanup windows the OVERLAP rows count transactions intersecting the actual CleanAsync call. Each client must commit a new transaction started after the observation window before the test stops. Count includes transactions overlapping the observation interval. Each loop must still commit after cleanup. The test verifies the old active range is empty, the archive exists and the new message count equals all committed publications. Client lock timings cover the final candidate lock statement and time after acquisition until commit. Preflight gate installation has separate locks. Lock timeout applies per acquisition. A separate preliminary series under concurrent test load had one blocked attempt in the second run. It is excluded from these measurements.

Per tenant and operation, n is summed over runs, rate and percentiles are medians of per-run values, maximum is the worst individual observation in ms. Δ compares median throughput against mode 1 for mode 2, and mode 3 for mode 4. All raw observations follow. Differences include disk variance, cache state, checkpoints and unequal sample lengths. They cannot establish a sub-percent overhead bound.

| Tenant | Command | Mode | n | tx/s (range) | Δ | p95 | p99 | max |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | publish | 1 | 3735 | 306.2 (289.5–338.0) | — | 4.213 | 6.623 | 21.184 |
| 1 | publish | 2 | 3978 | 329.0 (322.7–342.9) | +7.4% | 3.670 | 5.830 | 281.082 |
| 1 | publish | 3 | 4135 | 332.5 (327.7–373.6) | — | 3.880 | 5.504 | 36.749 |
| 1 | publish | 4 | 9767 | 326.7 (323.5–523.3) | -1.7% | 3.979 | 6.539 | 183.678 |
| 1 | confirm | 1 | 3189 | 254.7 (247.7–294.8) | — | 5.379 | 8.116 | 97.910 |
| 1 | confirm | 2 | 3470 | 286.1 (286.0–295.5) | +12.3% | 4.782 | 6.928 | 11.244 |
| 1 | confirm | 3 | 3473 | 274.5 (272.0–321.8) | — | 4.935 | 6.999 | 47.024 |
| 1 | confirm | 4 | 8692 | 288.0 (284.4–478.0) | +4.9% | 4.720 | 7.240 | 224.538 |
| 2 | publish | 1 | 3740 | 304.7 (292.7–337.5) | — | 4.134 | 6.596 | 23.059 |
| 2 | publish | 2 | 4114 | 342.1 (331.2–355.2) | +12.3% | 3.834 | 5.356 | 11.777 |
| 2 | publish | 3 | 4115 | 331.8 (327.5–369.6) | — | 3.856 | 5.308 | 37.874 |
| 2 | publish | 4 | 9867 | 329.7 (326.6–529.9) | -0.6% | 4.013 | 6.417 | 136.664 |
| 2 | confirm | 1 | 3194 | 251.5 (249.2–297.8) | — | 5.405 | 7.508 | 73.642 |
| 2 | confirm | 2 | 3479 | 287.5 (285.3–297.0) | +14.3% | 4.595 | 6.049 | 18.774 |
| 2 | confirm | 3 | 3489 | 276.5 (274.5–321.3) | — | 4.851 | 6.616 | 47.063 |
| 2 | confirm | 4 | 8699 | 288.9 (283.6–479.7) | +4.5% | 4.728 | 6.976 | 154.515 |

### Bulk seed cost

Elapsed seconds per million rows, median (min–max). All modes seed before cleanup begins. Δ here is control-to-treatment variation, not simultaneous DDL overhead. For concurrent impact see the transaction rates above.

| Phase | Mode | Seconds | Δ |
|---|---:|---:|---:|
| publish | 1 | 13.744 (13.452–15.780) | — |
| publish | 2 | 11.590 (10.888–14.408) | -15.7% |
| publish | 3 | 10.560 (9.020–12.730) | — |
| publish | 4 | 9.579 (9.260–10.975) | -9.3% |
| form | 1 | 6.529 (6.028–7.724) | — |
| form | 2 | 6.628 (5.942–6.751) | +1.5% |
| form | 3 | 5.130 (5.060–5.453) | — |
| form | 4 | 6.475 (4.403–9.846) | +26.2% |
| finish | 1 | 9.047 (8.230–9.961) | — |
| finish | 2 | 8.743 (8.168–8.801) | -3.4% |
| finish | 3 | 7.537 (7.304–8.677) | — |
| finish | 4 | 7.936 (7.551–8.361) | +5.3% |

### Earlier series with the partial index

Before switching to the watched-period protocol, successful commits in mode 4 held the leaf lock for 818.012, 6860.627 and 1224.456 ms. The candidate lock waits were 0.606, 0.480 and 0.286 ms. Earlier successful attempts took 4.848, 13.781 and 5.990 s. The old run did not measure subphases, so attributing those stalls to a single SQL statement is not possible. It used the same fixture with synthetic negative task IDs and a nullable predecessor field. The intermediate series without the index but still with a TaskQueue trigger held locks for 23.628, 1516.684 and 115.288 ms. Of those periods, final guards took 12.336, 1312.814 and 27.997 ms and DDL took 8.918, 198.936 and 84.446 ms. The new comparison uses the descending replay sequence and no TaskQueue trigger. The strict run protects settled primary task rows using FOR SHARE NOWAIT before taking the exclusive parent (ONLY) and Message leaf locks. Evidence is the elapsed time of this step, not exclusive lock hold time. The earliest row lock can last up to evidence + wait + held. The other locks include advisory group locks, catalog SHARE and cursor FOR SHARE within the final guard. There is no retirement ledger or cursor history. A preliminary default run with history enabled spent 13,410 ms on the observer and 17,032 ms holding the leaf lock under severe disk pressure. It is not a matched baseline. An earlier fixed 200 ms post-run check was insufficient to observe a new commit from every client, so the final series waits for positive evidence from all four clients, up to 30 s. Identity includes catalog and bounds verification. Guard includes the final fence and proof disposal. DDL includes collision handling and schema operations. Commit includes the server round trip.

### Cleanup timings, ms

Median (min–max), successful operations. Total is CleanAsync duration. Held covers acquisition of the exclusive Message leaf lock through return from CommitAsync. Preflight estimate is total minus evidence, wait and held. This residual includes discovery and housekeeping. Lock measurements use client elapsed time, not server wait events.

| Mode | Total | Residual | Evidence | Wait | Held | Identity | Guard | DDL | Commit |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 2 | 184.152 (170.286–2450.432) | 166.859 (162.452–2166.022) | 0.001 (0.001–0.006) | 0.675 (0.656–1.333) | 16.617 (7.177–283.071) | 13.974 (5.012–188.571) | 0.006 (0.004–4.011) | 2.438 (1.965–85.218) | 0.201 (0.194–5.271) |
| 4 | 8746.838 (5499.485–12459.065) | 6296.300 (3971.622–8397.736) | 2410.524 (1517.683–4002.212) | 0.741 (0.384–1.129) | 38.885 (9.439–58.733) | 5.343 (3.820–5.667) | 18.290 (3.710–50.840) | 1.782 (1.628–13.337) | 0.768 (0.281–1.590) |

### Attempts and final lock timings (ms)

```text
LOCK partition.cleanup.lock.evidence 0.006
LOCK partition.cleanup.lock.wait 1.333
LOCK partition.cleanup.lock.held 283.071
LOCK partition.cleanup.lock.identity 188.571
LOCK partition.cleanup.lock.guard 4.011
LOCK partition.cleanup.lock.ddl 85.218
LOCK partition.cleanup.lock.commit 5.271
RETIRE 0 mode=2 attempts=1 duration=2450.432 archived=1 blocked=0 skipped=0 failed=0
LOCK partition.cleanup.lock.evidence 4002.212
LOCK partition.cleanup.lock.wait 0.384
LOCK partition.cleanup.lock.held 58.733
LOCK partition.cleanup.lock.identity 5.343
LOCK partition.cleanup.lock.guard 50.840
LOCK partition.cleanup.lock.ddl 1.782
LOCK partition.cleanup.lock.commit 0.768
RETIRE 0 mode=4 attempts=1 duration=12459.065 archived=1 blocked=0 skipped=0 failed=0
LOCK partition.cleanup.lock.evidence 0.001
LOCK partition.cleanup.lock.wait 0.656
LOCK partition.cleanup.lock.held 7.177
LOCK partition.cleanup.lock.identity 5.012
LOCK partition.cleanup.lock.guard 0.006
LOCK partition.cleanup.lock.ddl 1.965
LOCK partition.cleanup.lock.commit 0.194
RETIRE 1 mode=2 attempts=1 duration=170.286 archived=1 blocked=0 skipped=0 failed=0
LOCK partition.cleanup.lock.evidence 2410.524
LOCK partition.cleanup.lock.wait 1.129
LOCK partition.cleanup.lock.held 38.885
LOCK partition.cleanup.lock.identity 5.667
LOCK partition.cleanup.lock.guard 18.290
LOCK partition.cleanup.lock.ddl 13.337
LOCK partition.cleanup.lock.commit 1.590
RETIRE 1 mode=4 attempts=1 duration=8746.838 archived=1 blocked=0 skipped=0 failed=0
LOCK partition.cleanup.lock.evidence 0.001
LOCK partition.cleanup.lock.wait 0.675
LOCK partition.cleanup.lock.held 16.617
LOCK partition.cleanup.lock.identity 13.974
LOCK partition.cleanup.lock.guard 0.004
LOCK partition.cleanup.lock.ddl 2.438
LOCK partition.cleanup.lock.commit 0.201
RETIRE 2 mode=2 attempts=1 duration=184.152 archived=1 blocked=0 skipped=0 failed=0
LOCK partition.cleanup.lock.evidence 1517.683
LOCK partition.cleanup.lock.wait 0.741
LOCK partition.cleanup.lock.held 9.439
LOCK partition.cleanup.lock.identity 3.820
LOCK partition.cleanup.lock.guard 3.710
LOCK partition.cleanup.lock.ddl 1.628
LOCK partition.cleanup.lock.commit 0.281
RETIRE 2 mode=4 attempts=1 duration=5499.485 archived=1 blocked=0 skipped=0 failed=0
```

<details><summary>Commit and seed samples in milliseconds</summary>

```text
SEED 1704067200 1 publish=13744.405 form=7724.407 finish=9960.967
LIVE 0 1 1 publish n=1158 ms=4000.302 p95=5.215 p99=6.986 max=21.184 errors=0 timeouts=0
LIVE 0 1 1 confirm n=1019 ms=4000.302 p95=5.678 p99=8.559 max=23.108 errors=0 timeouts=0
LIVE 0 1 2 publish n=1171 ms=4000.302 p95=5.008 p99=7.939 max=23.059 errors=0 timeouts=0
LIVE 0 1 2 confirm n=1006 ms=4000.302 p95=5.848 p99=8.730 max=10.955 errors=0 timeouts=0
SEED 1704067200 2 publish=14407.967 form=6628.093 finish=8800.569
OVERLAP 0 2 1 publish n=732
LIVE 0 2 1 publish n=1291 ms=4000.640 p95=3.558 p99=4.853 max=281.082 errors=0 timeouts=0
OVERLAP 0 2 1 confirm n=710
LIVE 0 2 1 confirm n=1182 ms=4000.640 p95=4.434 p99=5.661 max=10.459 errors=0 timeouts=0
OVERLAP 0 2 2 publish n=861
LIVE 0 2 2 publish n=1421 ms=4000.640 p95=3.517 p99=4.759 max=11.777 errors=0 timeouts=0
OVERLAP 0 2 2 confirm n=717
LIVE 0 2 2 confirm n=1188 ms=4000.640 p95=4.364 p99=5.725 max=15.789 errors=0 timeouts=0
SEED 1704153600 3 publish=9020.078 form=5130.056 finish=7537.135
LIVE 0 3 1 publish n=1311 ms=4000.436 p95=3.916 p99=5.284 max=36.749 errors=0 timeouts=0
LIVE 0 3 1 confirm n=1088 ms=4000.436 p95=4.935 p99=6.391 max=36.823 errors=0 timeouts=0
LIVE 0 3 2 publish n=1310 ms=4000.436 p95=3.856 p99=5.174 max=37.874 errors=0 timeouts=0
LIVE 0 3 2 confirm n=1098 ms=4000.436 p95=4.851 p99=6.248 max=36.799 errors=0 timeouts=0
SEED 1704153600 4 publish=9578.852 form=4403.389 finish=7935.926
OVERLAP 0 4 1 publish n=4031
LIVE 0 4 1 publish n=4031 ms=12459.249 p95=4.349 p99=6.556 max=58.267 errors=0 timeouts=0
OVERLAP 0 4 1 confirm n=3544
LIVE 0 4 1 confirm n=3544 ms=12459.249 p95=4.989 p99=7.697 max=13.761 errors=0 timeouts=0
OVERLAP 0 4 2 publish n=4069
LIVE 0 4 2 publish n=4069 ms=12459.249 p95=4.408 p99=6.908 max=14.325 errors=0 timeouts=0
OVERLAP 0 4 2 confirm n=3534
LIVE 0 4 2 confirm n=3534 ms=12459.249 p95=5.228 p99=7.308 max=49.501 errors=0 timeouts=0
SEED 1704240000 1 publish=15779.531 form=6028.129 finish=8229.976
LIVE 1 1 1 publish n=1225 ms=4000.718 p95=4.213 p99=5.755 max=17.477 errors=0 timeouts=0
LIVE 1 1 1 confirm n=991 ms=4000.718 p95=5.379 p99=6.980 max=97.910 errors=0 timeouts=0
LIVE 1 1 2 publish n=1219 ms=4000.718 p95=4.134 p99=5.703 max=11.158 errors=0 timeouts=0
LIVE 1 1 2 confirm n=997 ms=4000.718 p95=5.405 p99=7.326 max=73.642 errors=0 timeouts=0
SEED 1704240000 2 publish=10888.272 form=5942.269 finish=8743.165
OVERLAP 1 2 1 publish n=52
LIVE 1 2 1 publish n=1371 ms=3998.806 p95=3.670 p99=5.830 max=7.833 errors=0 timeouts=0
OVERLAP 1 2 1 confirm n=45
LIVE 1 2 1 confirm n=1144 ms=3998.806 p95=4.782 p99=6.928 max=11.244 errors=0 timeouts=0
OVERLAP 1 2 2 publish n=53
LIVE 1 2 2 publish n=1368 ms=3998.806 p95=3.834 p99=5.356 max=10.857 errors=0 timeouts=0
OVERLAP 1 2 2 confirm n=44
LIVE 1 2 2 confirm n=1141 ms=3998.806 p95=4.595 p99=6.049 max=18.774 errors=0 timeouts=0
SEED 1704326400 3 publish=10559.548 form=5453.221 finish=8676.565
LIVE 1 3 1 publish n=1330 ms=3999.481 p95=3.880 p99=5.576 max=9.974 errors=0 timeouts=0
LIVE 1 3 1 confirm n=1098 ms=3999.481 p95=4.937 p99=6.999 max=47.024 errors=0 timeouts=0
LIVE 1 3 2 publish n=1327 ms=3999.481 p95=3.936 p99=5.683 max=8.488 errors=0 timeouts=0
LIVE 1 3 2 confirm n=1106 ms=3999.481 p95=4.872 p99=7.120 max=47.063 errors=0 timeouts=0
SEED 1704326400 4 publish=10975.323 form=6474.824 finish=8360.762
OVERLAP 1 4 1 publish n=2858
LIVE 1 4 1 publish n=2858 ms=8746.943 p95=3.979 p99=6.539 max=183.678 errors=0 timeouts=0
OVERLAP 1 4 1 confirm n=2519
LIVE 1 4 1 confirm n=2519 ms=8746.943 p95=4.720 p99=7.240 max=224.538 errors=0 timeouts=0
OVERLAP 1 4 2 publish n=2884
LIVE 1 4 2 publish n=2884 ms=8746.943 p95=4.013 p99=6.417 max=136.664 errors=0 timeouts=0
OVERLAP 1 4 2 confirm n=2527
LIVE 1 4 2 confirm n=2527 ms=8746.943 p95=4.728 p99=6.976 max=154.515 errors=0 timeouts=0
SEED 1704412800 1 publish=13451.639 form=6529.204 finish=9047.012
LIVE 2 1 1 publish n=1352 ms=3999.811 p95=3.988 p99=6.623 max=14.362 errors=0 timeouts=0
LIVE 2 1 1 confirm n=1179 ms=3999.811 p95=4.801 p99=8.116 max=14.605 errors=0 timeouts=0
LIVE 2 1 2 publish n=1350 ms=3999.811 p95=4.024 p99=6.596 max=14.731 errors=0 timeouts=0
LIVE 2 1 2 confirm n=1191 ms=3999.811 p95=4.750 p99=7.508 max=14.422 errors=0 timeouts=0
SEED 1704412800 2 publish=11589.964 form=6750.963 finish=8168.055
OVERLAP 2 2 1 publish n=57
LIVE 2 2 1 publish n=1316 ms=4000.430 p95=3.946 p99=6.289 max=17.321 errors=0 timeouts=0
OVERLAP 2 2 1 confirm n=54
LIVE 2 2 1 confirm n=1144 ms=4000.430 p95=4.832 p99=7.180 max=10.563 errors=0 timeouts=0
OVERLAP 2 2 2 publish n=64
LIVE 2 2 2 publish n=1325 ms=4000.430 p95=3.976 p99=6.046 max=8.707 errors=0 timeouts=0
OVERLAP 2 2 2 confirm n=57
LIVE 2 2 2 confirm n=1150 ms=4000.430 p95=4.671 p99=7.529 max=9.800 errors=0 timeouts=0
SEED 1704499200 3 publish=12729.725 form=5060.430 finish=7303.618
LIVE 2 3 1 publish n=1494 ms=3999.323 p95=3.607 p99=5.504 max=10.633 errors=0 timeouts=0
LIVE 2 3 1 confirm n=1287 ms=3999.323 p95=4.376 p99=7.032 max=11.740 errors=0 timeouts=0
LIVE 2 3 2 publish n=1478 ms=3999.323 p95=3.596 p99=5.308 max=10.848 errors=0 timeouts=0
LIVE 2 3 2 confirm n=1285 ms=3999.323 p95=4.346 p99=6.616 max=10.154 errors=0 timeouts=0
SEED 1704499200 4 publish=9260.097 form=9845.708 finish=7551.216
OVERLAP 2 4 1 publish n=2878
LIVE 2 4 1 publish n=2878 ms=5499.541 p95=1.237 p99=1.784 max=8.815 errors=0 timeouts=0
OVERLAP 2 4 1 confirm n=2629
LIVE 2 4 1 confirm n=2629 ms=5499.541 p95=1.455 p99=2.050 max=21.663 errors=0 timeouts=0
OVERLAP 2 4 2 publish n=2914
LIVE 2 4 2 publish n=2914 ms=5499.541 p95=1.244 p99=1.756 max=2.569 errors=0 timeouts=0
OVERLAP 2 4 2 confirm n=2638
LIVE 2 4 2 confirm n=2638 ms=5499.541 p95=1.433 p99=1.997 max=17.443 errors=0 timeouts=0
```

</details>

## Isolated proof and index cost

Separate synthetic test with one million messages, two groups, two million tasks, no live writers. The extra partial index is used for the write control only and dropped before proof timings. The standalone DROP is rolled back. This separate run calls the strict proof code directly. Cached proof includes an active primary scan. The lock sample for the standalone DDL uses the test's explicit table locks, not the live closing protocol. Earlier wide index size was 82,501,632 bytes. Index size before vacuum depends on dead entries and the number of distinct timestamps.

| Measurement | Median ms | Range ms |
|---|---:|---:|
| publish | 3911.461 | 3911.461–3911.461 |
| insert-False | 3113.292 | 3105.011–3273.681 |
| finish-False | 4893.526 | 4103.267–4914.228 |
| insert-True | 7857.524 | 6982.311–8590.257 |
| finish-True | 6855.623 | 5499.102–7127.822 |
| baseline-ddl | 1.699 | 1.499–2.021 |
| complete | 5203.820 | 5119.154–5575.150 |
| cached | 615.835 | 586.890–624.701 |
| standalone-lock | 0.576 | 0.389–1.746 |
| ddl | 1.308 | 1.068–4.391 |
| unfinished_task | 2.639 | 2.569–119.269 |
| missing_route_or_offset | 787.327 | 747.654–954.648 |
| missing_task | 3687.027 | 3687.027–3687.027 |

```text
MEASURE environment 91.952 ms PostgreSQL 15.19 (Debian 15.19-1.pgdg13+2) on x86_64-pc-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit work_mem=4MB shared_buffers=128MB
MEASURE publish 3911.461 ms
MEASURE insert-False 3105.011 ms
MEASURE finish-False 4103.267 ms
MEASURE insert-True 6982.311 ms
MEASURE finish-True 5499.102 ms
MEASURE index-bytes 2.252 ms 19529728
MEASURE insert-True 7857.524 ms
MEASURE finish-True 7127.822 ms
MEASURE index-bytes 3.241 ms 19529728
MEASURE insert-False 3113.292 ms
MEASURE finish-False 4893.526 ms
MEASURE insert-False 3273.681 ms
MEASURE finish-False 4914.228 ms
MEASURE insert-True 8590.257 ms
MEASURE finish-True 6855.623 ms
MEASURE index-bytes 2.085 ms 19529728
MEASURE baseline-ddl 1.499 ms
MEASURE complete 5575.150 lock 0.000
MEASURE cached 624.701 lock 1.746
MEASURE ddl 4.391
MEASURE unfinished_task 119.269 lock 0.000
MEASURE missing_route_or_offset 787.327 lock 0.000
MEASURE baseline-ddl 2.021 ms
MEASURE complete 5119.154 lock 0.000
MEASURE cached 586.890 lock 0.576
MEASURE ddl 1.308
MEASURE unfinished_task 2.569 lock 0.000
MEASURE missing_route_or_offset 954.648 lock 0.000
MEASURE baseline-ddl 1.699 ms
MEASURE complete 5203.820 lock 0.000
MEASURE cached 615.835 lock 0.389
MEASURE ddl 1.068
MEASURE unfinished_task 2.639 lock 0.000
MEASURE missing_route_or_offset 747.654 lock 0.000
MEASURE missing_task 3687.027 lock 0.000
```

## EXPLAIN (ANALYZE, BUFFERS)

Active tasks, group offsets and missing completions.

```text
Result  (cost=311.80..311.81 rows=1 width=1) (actual time=610.454..610.456 rows=1 loops=1)
  Buffers: shared hit=16166 read=40977
  InitPlan 1 (returns $0)
    ->  Seq Scan on task_later t  (cost=0.00..124721.60 rows=400 width=0) (actual time=610.451..610.451 rows=0 loops=1)
          Filter: ((task_id > 0) AND (msg_created_at >= '1704067200'::bigint) AND (msg_created_at < '1704153600'::bigint) AND (tenant_id = 1) AND (msg_part = 'events'::text) AND ((delivery_status_code <> ALL ('{200,201,202,203,204}'::integer[])) OR (delivery_id <= 0) OR (msg_seq <= 0)))
          Rows Removed by Filter: 2000000
          Buffers: shared hit=16166 read=40977
Planning:
  Buffers: shared hit=64 read=1
Planning Time: 0.477 ms
Execution Time: 610.489 ms
Result  (cost=27525.11..27525.12 rows=1 width=1) (actual time=120.783..124.722 rows=1 loops=1)
  Buffers: shared hit=52 read=19199 written=67
  InitPlan 1 (returns $1)
    ->  Nested Loop Left Join  (cost=27522.72..27525.11 rows=1 width=0) (actual time=120.781..124.719 rows=0 loops=1)
          Join Filter: (bench_leaf.msg_payload_type = ty.type_id)
          Filter: (((min(bench_leaf.msg_seq)) <= 0) OR (r.grp IS NULL) OR (o.group_offset_seq IS NULL) OR (o.group_offset_seq < (max(bench_leaf.msg_seq))))
          Rows Removed by Filter: 2
          Buffers: shared hit=52 read=19199 written=67
          ->  Finalize GroupAggregate  (cost=27522.71..27522.97 rows=1 width=24) (actual time=120.735..124.669 rows=1 loops=1)
                Group Key: bench_leaf.msg_payload_type
                Buffers: shared hit=48 read=19199 written=67
                ->  Gather Merge  (cost=27522.71..27522.95 rows=2 width=24) (actual time=120.729..124.662 rows=3 loops=1)
                      Workers Planned: 2
                      Workers Launched: 2
                      Buffers: shared hit=48 read=19199 written=67
                      ->  Sort  (cost=26522.69..26522.69 rows=1 width=24) (actual time=117.137..117.138 rows=1 loops=3)
                            Sort Key: bench_leaf.msg_payload_type
                            Sort Method: quicksort  Memory: 25kB
                            Buffers: shared hit=48 read=19199 written=67
                            Worker 0:  Sort Method: quicksort  Memory: 25kB
                            Worker 1:  Sort Method: quicksort  Memory: 25kB
                            ->  Partial HashAggregate  (cost=26522.67..26522.68 rows=1 width=24) (actual time=117.091..117.092 rows=1 loops=3)
                                  Group Key: bench_leaf.msg_payload_type
                                  Batches: 1  Memory Usage: 24kB
                                  Buffers: shared hit=32 read=19199 written=67
                                  Worker 0:  Batches: 1  Memory Usage: 24kB
                                  Worker 1:  Batches: 1  Memory Usage: 24kB
                                  ->  Parallel Seq Scan on bench_leaf  (cost=0.00..23397.67 rows=416667 width=16) (actual time=0.037..48.713 rows=333333 loops=3)
                                        Buffers: shared hit=32 read=19199 written=67
          ->  Nested Loop Left Join  (cost=0.01..2.10 rows=1 width=48) (actual time=0.034..0.043 rows=2 loops=1)
                Join Filter: (o.consumer_group = r.grp)
                Rows Removed by Join Filter: 2
                Buffers: shared hit=4
                ->  Nested Loop  (cost=0.01..1.05 rows=1 width=40) (actual time=0.027..0.032 rows=2 loops=1)
                      Join Filter: (r.typ = ty.type_name)
                      Buffers: shared hit=2
                      ->  Function Scan on r  (cost=0.01..0.03 rows=1 width=64) (actual time=0.017..0.018 rows=2 loops=1)
                            Filter: (part = 'events'::text)
                      ->  Seq Scan on "bench__type$" ty  (cost=0.00..1.01 rows=1 width=14) (actual time=0.004..0.004 rows=1 loops=2)
                            Buffers: shared hit=2
                ->  Seq Scan on "bench__offset$" o  (cost=0.00..1.02 rows=2 width=11) (actual time=0.003..0.003 rows=2 loops=2)
                      Filter: (tenant_id = 1)
                      Buffers: shared hit=2
Planning:
  Buffers: shared hit=73 read=1 written=1
Planning Time: 0.316 ms
Execution Time: 124.778 ms
Result  (cost=722113.32..722113.33 rows=1 width=1) (actual time=8242.217..8242.223 rows=1 loops=1)
  Buffers: shared hit=16240 read=79369, temp read=56767 written=56877
  InitPlan 1 (returns $0)
    ->  SetOp Except  (cost=722113.24..759633.18 rows=500000 width=76) (actual time=5704.487..5704.492 rows=0 loops=1)
          Buffers: shared hit=16240 read=79369, temp read=56767 written=56877
          ->  Sort  (cost=722113.24..728366.56 rows=2501329 width=76) (actual time=4095.241..5092.280 rows=4000000 loops=1)
                Sort Key: "*SELECT* 1".msg_seq, "*SELECT* 1".msg_id, "*SELECT* 1".msg_created_at, "*SELECT* 1".msg_payload_type, "*SELECT* 1".grp
                Sort Method: external merge  Disk: 227088kB
                Buffers: shared hit=16240 read=79369, temp read=56767 written=56877
                ->  Append  (cost=0.01..234001.71 rows=2501329 width=76) (actual time=0.081..2298.383 rows=4000000 loops=1)
                      Buffers: shared hit=16240 read=79369
                      ->  Subquery Scan on "*SELECT* 1"  (cost=0.01..46732.06 rows=500000 width=76) (actual time=0.080..866.057 rows=2000000 loops=1)
                            Buffers: shared hit=258 read=38206
                            ->  Nested Loop  (cost=0.01..41732.06 rows=500000 width=72) (actual time=0.077..652.481 rows=2000000 loops=1)
                                  Join Filter: (ty.type_id = m.msg_payload_type)
                                  Buffers: shared hit=258 read=38206
                                  ->  Nested Loop  (cost=0.01..1.05 rows=1 width=40) (actual time=0.052..0.078 rows=2 loops=1)
                                        Join Filter: (r.typ = ty.type_name)
                                        Buffers: shared hit=2
                                        ->  Function Scan on r  (cost=0.01..0.03 rows=1 width=64) (actual time=0.032..0.042 rows=2 loops=1)
                                              Filter: (part = 'events'::text)
                                        ->  Seq Scan on "bench__type$" ty  (cost=0.00..1.01 rows=1 width=14) (actual time=0.007..0.008 rows=1 loops=2)
                                              Buffers: shared hit=2
                                  ->  Seq Scan on bench_leaf m  (cost=0.00..29231.00 rows=1000000 width=40) (actual time=0.014..193.864 rows=1000000 loops=2)
                                        Buffers: shared hit=256 read=38206
                      ->  Subquery Scan on "*SELECT* 2"  (cost=0.00..174763.01 rows=2001329 width=47) (actual time=111.335..1105.762 rows=2000000 loops=1)
                            Buffers: shared hit=15982 read=41163
                            ->  Append  (cost=0.00..154749.72 rows=2001329 width=43) (actual time=111.327..890.887 rows=2000000 loops=1)
                                  Buffers: shared hit=15982 read=41163
                                  ->  Seq Scan on task_later bench  (cost=0.00..124721.60 rows=2001328 width=43) (actual time=111.323..730.105 rows=2000000 loops=1)
                                        Filter: ((task_id > 0) AND (msg_created_at >= '1704067200'::bigint) AND (msg_created_at < '1704153600'::bigint) AND (delivery_id > 0) AND (msg_seq > 0) AND (tenant_id = 1) AND (msg_part = 'events'::text) AND (delivery_status_code = ANY ('{200,201,202,203,204}'::integer[])))
                                        Buffers: shared hit=15980 read=41163
                                  ->  Index Scan using __sa_outbox_receipts_pkey on __sa_outbox_receipts  (cost=0.15..8.19 rows=1 width=72) (actual time=0.085..0.086 rows=0 loops=1)
                                        Index Cond: ((root = (('"public"."bench__msg$"'::text)::regclass)::oid) AND (tenant = 1) AND (part = 'events'::text) AND (created >= '1704067200'::bigint) AND (created < '1704153600'::bigint))
                                        Filter: (origin = (('public.bench_leaf'::text)::regclass)::oid)
                                        Buffers: shared hit=2
Planning:
  Buffers: shared hit=71 read=4 written=1
Planning Time: 1.013 ms
JIT:
  Functions: 30
  Options: Inlining true, Optimization true, Expressions true, Deforming true
  Timing: Generation 5.186 ms, Inlining 1932.040 ms, Optimization 451.637 ms, Emission 154.218 ms, Total 2543.081 ms
Execution Time: 8732.211 ms
```

## TrackLosses

Two repetitions in opposite order on the same host. One million original messages and one million tasks per seed. The two sources are archived in sequence, TaskQueue first. A four-second idle-maintenance control with new confirmation IDs precedes each archive. The lagged seed leaves 2,000 messages beyond the offset with no tasks and 1,000 incomplete tasks below the offset. The summary assertions check each source independently. The table reports successful attempts. Mode 17 needed three and six attempts respectively. All other cases completed in one. Summed call durations were 541.940 and 901.459 ms in mode 17, or at least 741.940 and 1401.459 ms including the configured 100 ms pauses. These lower bounds exclude scheduling and logging. The active journal used 32,768 bytes including indexes for four summaries. Both lagged runs recorded exactly 1,000 task losses and 2,000 messages without tasks. All 16 archives committed while all four clients were running. No client errors or timeouts occurred. Evidence includes shared locking and aggregation. Wait covers the final ACCESS EXCLUSIVE lock command for ONLY the immediate parent and the leaf. Held ends after COMMIT. Parent acquisition can start before the wait measurement ends.

| Mode | Source | Tracking | Lag | Total ms (range) | Δ vs off | Evidence ms | Wait ms | Held ms | DDL ms | Commit ms |
|---|---|---|---|---|---:|---|---|---|---|---|
| 10 | TaskQueue | False | False | 1280.846 (854.299–1707.393) | — | 0.013 (0.000–0.025) | 1.453 (0.841–2.064) | 212.089 (182.890–241.287) | 80.242 (6.421–154.063) | 0.895 (0.576–1.215) |
| 11 | Message | False | False | 249.209 (245.255–253.164) | — | 0.001 (0.001–0.001) | 0.780 (0.620–0.940) | 18.828 (12.988–24.667) | 5.002 (4.864–5.141) | 0.330 (0.268–0.391) |
| 12 | TaskQueue | True | False | 2336.712 (1654.433–3018.991) | +82.4% | 1194.325 (1113.520–1275.131) | 1.663 (1.093–2.234) | 58.879 (22.490–95.268) | 50.623 (11.626–89.619) | 1.339 (0.391–2.287) |
| 13 | Message | True | False | 374.707 (356.354–393.060) | +50.4% | 156.256 (119.384–193.127) | 0.422 (0.367–0.477) | 8.474 (6.564–10.384) | 2.295 (1.577–3.014) | 0.528 (0.154–0.903) |
| 14 | TaskQueue | False | True | 111.046 (107.215–114.877) | — | 0.001 (0.000–0.001) | 0.867 (0.548–1.186) | 12.396 (9.685–15.107) | 3.177 (2.458–3.896) | 0.893 (0.759–1.027) |
| 15 | Message | False | True | 115.560 (113.517–117.603) | — | 0.000 (0.000–0.000) | 1.264 (1.042–1.485) | 11.552 (11.274–11.829) | 3.186 (2.052–4.319) | 0.189 (0.171–0.206) |
| 16 | TaskQueue | True | True | 782.844 (732.967–832.722) | +605.0% | 617.179 (557.684–676.674) | 0.617 (0.553–0.681) | 13.384 (9.821–16.946) | 3.359 (2.953–3.766) | 2.191 (0.689–3.692) |
| 17 | Message | True | True | 251.778 (236.760–266.795) | +117.9% | 84.734 (79.034–90.434) | 0.925 (0.423–1.427) | 13.486 (13.268–13.704) | 2.702 (1.584–3.820) | 1.156 (1.107–1.205) |

Latency in ms. Throughput change compares with each matching control. Per-run observations, control latencies, retries, committed summary counts and journal bytes follow.

| Mode | Tenant | Operation | Control tx/s | tx/s | Δ | p95 | p99 | max |
|---|---|---|---:|---:|---:|---:|---:|---:|
| 10 | 1 | publish | 306.78 | 313.73 | +2.3% | 3.741 | 5.854 | 445.986 |
| 10 | 1 | confirm | 262.78 | 253.24 | -3.6% | 4.865 | 7.102 | 430.738 |
| 10 | 2 | publish | 304.03 | 316.86 | +4.2% | 3.734 | 5.338 | 454.017 |
| 10 | 2 | confirm | 263.90 | 272.36 | +3.2% | 4.579 | 7.080 | 418.736 |
| 11 | 1 | publish | 349.85 | 325.55 | -6.9% | 4.146 | 5.803 | 27.487 |
| 11 | 1 | confirm | 303.73 | 280.42 | -7.7% | 5.032 | 7.097 | 17.085 |
| 11 | 2 | publish | 350.10 | 327.17 | -6.5% | 4.022 | 6.139 | 14.078 |
| 11 | 2 | confirm | 302.73 | 279.04 | -7.8% | 5.127 | 7.487 | 15.395 |
| 12 | 1 | publish | 305.49 | 348.54 | +14.1% | 3.742 | 5.682 | 42.556 |
| 12 | 1 | confirm | 261.37 | 298.16 | +14.1% | 4.520 | 7.001 | 95.093 |
| 12 | 2 | publish | 304.99 | 351.66 | +15.3% | 3.575 | 5.380 | 10.493 |
| 12 | 2 | confirm | 260.37 | 302.03 | +16.0% | 4.508 | 6.857 | 40.781 |
| 13 | 1 | publish | 352.33 | 339.61 | -3.6% | 3.877 | 6.434 | 17.422 |
| 13 | 1 | confirm | 300.34 | 292.61 | -2.6% | 4.697 | 7.800 | 15.838 |
| 13 | 2 | publish | 351.58 | 338.23 | -3.8% | 4.024 | 6.062 | 10.887 |
| 13 | 2 | confirm | 301.21 | 292.36 | -2.9% | 4.765 | 7.268 | 12.057 |
| 14 | 1 | publish | 317.51 | 326.01 | +2.7% | 4.091 | 6.576 | 10.939 |
| 14 | 1 | confirm | 257.26 | 284.89 | +10.7% | 4.812 | 7.924 | 15.549 |
| 14 | 2 | publish | 315.88 | 324.76 | +2.8% | 4.141 | 6.336 | 11.460 |
| 14 | 2 | confirm | 257.38 | 287.76 | +11.8% | 4.720 | 7.167 | 16.438 |
| 15 | 1 | publish | 349.32 | 332.18 | -4.9% | 3.835 | 6.252 | 18.635 |
| 15 | 1 | confirm | 303.45 | 290.67 | -4.2% | 4.649 | 7.139 | 17.446 |
| 15 | 2 | publish | 347.94 | 330.18 | -5.1% | 4.008 | 6.412 | 43.231 |
| 15 | 2 | confirm | 303.95 | 289.92 | -4.6% | 4.635 | 6.979 | 21.340 |
| 16 | 1 | publish | 276.75 | 283.93 | +2.6% | 4.624 | 6.501 | 418.721 |
| 16 | 1 | confirm | 242.75 | 257.30 | +6.0% | 5.447 | 7.365 | 299.433 |
| 16 | 2 | publish | 275.12 | 286.18 | +4.0% | 4.772 | 7.299 | 343.014 |
| 16 | 2 | confirm | 244.25 | 257.55 | +5.4% | 5.308 | 7.628 | 351.857 |
| 17 | 1 | publish | 328.87 | 320.59 | -2.5% | 4.009 | 6.391 | 293.565 |
| 17 | 1 | confirm | 283.99 | 288.58 | +1.6% | 4.607 | 6.891 | 226.846 |
| 17 | 2 | publish | 328.62 | 321.97 | -2.0% | 3.931 | 5.885 | 283.590 |
| 17 | 2 | confirm | 285.74 | 289.08 | +1.2% | 4.630 | 6.633 | 240.584 |

<details><summary>TrackLosses samples</summary>

~~~text
SEED 1704067200 10 publish=11964.123 form=7429.280 finish=10301.978
LIVE 0 30 1 publish n=1168 ms=3999.747 p95=4.761 p99=6.694 max=19.129 errors=0 timeouts=0
LIVE 0 30 1 confirm n=1030 ms=3999.747 p95=5.401 p99=7.257 max=17.955 errors=0 timeouts=0
LIVE 0 30 2 publish n=1169 ms=3999.747 p95=4.911 p99=6.676 max=20.086 errors=0 timeouts=0
LIVE 0 30 2 confirm n=1039 ms=3999.747 p95=5.275 p99=7.526 max=17.872 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 0.025
LOCK partition.cleanup.lock.wait 2.064
LOCK partition.cleanup.lock.held 182.890
LOCK partition.cleanup.lock.identity 166.297
LOCK partition.cleanup.lock.guard 8.957
LOCK partition.cleanup.lock.ddl 6.421
LOCK partition.cleanup.lock.commit 1.215
RETIRE 0 mode=10 attempts=1 duration=1707.393 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 0 10 1 publish n=555
LIVE 0 10 1 publish n=1104 ms=4000.314 p95=4.194 p99=7.287 max=445.986 errors=0 timeouts=0
OVERLAP 0 10 1 confirm n=427
LIVE 0 10 1 confirm n=904 ms=4000.314 p95=5.900 p99=8.780 max=430.738 errors=0 timeouts=0
OVERLAP 0 10 2 publish n=568
LIVE 0 10 2 publish n=1132 ms=4000.314 p95=4.117 p99=6.473 max=454.017 errors=0 timeouts=0
OVERLAP 0 10 2 confirm n=482
LIVE 0 10 2 confirm n=965 ms=4000.314 p95=5.282 p99=8.911 max=418.736 errors=0 timeouts=0
LIVE 0 31 1 publish n=1327 ms=4001.220 p95=3.584 p99=5.067 max=23.527 errors=0 timeouts=0
LIVE 0 31 1 confirm n=1135 ms=4001.220 p95=4.346 p99=5.717 max=9.914 errors=0 timeouts=0
LIVE 0 31 2 publish n=1321 ms=4001.220 p95=3.538 p99=5.194 max=38.748 errors=0 timeouts=0
LIVE 0 31 2 confirm n=1126 ms=4001.220 p95=4.486 p99=5.780 max=9.758 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 0.001
LOCK partition.cleanup.lock.wait 0.620
LOCK partition.cleanup.lock.held 12.988
LOCK partition.cleanup.lock.identity 7.841
LOCK partition.cleanup.lock.guard 0.014
LOCK partition.cleanup.lock.ddl 4.864
LOCK partition.cleanup.lock.commit 0.268
RETIRE 0 mode=11 attempts=1 duration=245.255 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 0 11 1 publish n=54
LIVE 0 11 1 publish n=1252 ms=3999.090 p95=4.866 p99=7.120 max=15.167 errors=0 timeouts=0
OVERLAP 0 11 1 confirm n=48
LIVE 0 11 1 confirm n=1084 ms=3999.090 p95=6.011 p99=8.982 max=17.085 errors=0 timeouts=0
OVERLAP 0 11 2 publish n=58
LIVE 0 11 2 publish n=1259 ms=3999.090 p95=4.663 p99=7.423 max=14.078 errors=0 timeouts=0
OVERLAP 0 11 2 confirm n=48
LIVE 0 11 2 confirm n=1082 ms=3999.090 p95=6.074 p99=9.624 max=15.395 errors=0 timeouts=0
LOSSES 0 mode=10 tasks=0 messages=0 rows=0
SEED 1704153600 12 publish=12199.324 form=7464.989 finish=9146.685
LIVE 0 32 1 publish n=1033 ms=4000.278 p95=4.879 p99=6.640 max=573.043 errors=0 timeouts=0
LIVE 0 32 1 confirm n=880 ms=4000.278 p95=6.396 p99=9.163 max=499.773 errors=0 timeouts=0
LIVE 0 32 2 publish n=1035 ms=4000.278 p95=5.034 p99=6.933 max=552.213 errors=0 timeouts=0
LIVE 0 32 2 confirm n=880 ms=4000.278 p95=6.579 p99=9.158 max=500.721 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 1113.520
LOCK partition.cleanup.lock.wait 2.234
LOCK partition.cleanup.lock.held 22.490
LOCK partition.cleanup.lock.identity 8.139
LOCK partition.cleanup.lock.guard 0.439
LOCK partition.cleanup.lock.ddl 11.626
LOCK partition.cleanup.lock.commit 2.287
RETIRE 0 mode=12 attempts=1 duration=3018.991 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 0 12 1 publish n=969
LIVE 0 12 1 publish n=1301 ms=3999.293 p95=4.338 p99=6.766 max=42.556 errors=0 timeouts=0
OVERLAP 0 12 1 confirm n=827
LIVE 0 12 1 confirm n=1110 ms=3999.293 p95=5.337 p99=7.999 max=40.313 errors=0 timeouts=0
OVERLAP 0 12 2 publish n=974
LIVE 0 12 2 publish n=1321 ms=3999.293 p95=4.112 p99=6.036 max=10.493 errors=0 timeouts=0
OVERLAP 0 12 2 confirm n=828
LIVE 0 12 2 confirm n=1112 ms=3999.293 p95=5.267 p99=7.737 max=40.781 errors=0 timeouts=0
LIVE 0 33 1 publish n=1430 ms=4000.440 p95=3.320 p99=4.628 max=7.548 errors=0 timeouts=0
LIVE 0 33 1 confirm n=1213 ms=4000.440 p95=3.934 p99=5.658 max=7.948 errors=0 timeouts=0
LIVE 0 33 2 publish n=1423 ms=4000.440 p95=3.356 p99=4.542 max=8.263 errors=0 timeouts=0
LIVE 0 33 2 confirm n=1224 ms=4000.440 p95=3.808 p99=5.108 max=7.174 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 119.384
LOCK partition.cleanup.lock.wait 0.367
LOCK partition.cleanup.lock.held 6.564
LOCK partition.cleanup.lock.identity 4.732
LOCK partition.cleanup.lock.guard 0.101
LOCK partition.cleanup.lock.ddl 1.577
LOCK partition.cleanup.lock.commit 0.154
RETIRE 0 mode=13 attempts=1 duration=393.060 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 0 13 1 publish n=118
LIVE 0 13 1 publish n=1348 ms=4000.316 p95=3.782 p99=5.890 max=17.422 errors=0 timeouts=0
OVERLAP 0 13 1 confirm n=107
LIVE 0 13 1 confirm n=1151 ms=4000.316 p95=4.531 p99=6.854 max=9.395 errors=0 timeouts=0
OVERLAP 0 13 2 publish n=120
LIVE 0 13 2 publish n=1355 ms=4000.316 p95=3.943 p99=5.625 max=8.014 errors=0 timeouts=0
OVERLAP 0 13 2 confirm n=105
LIVE 0 13 2 confirm n=1152 ms=4000.316 p95=4.740 p99=6.652 max=8.439 errors=0 timeouts=0
LOSSES 0 mode=12 tasks=0 messages=0 rows=0
SEED 1704240000 14 publish=12616.772 form=6267.889 finish=9670.568
LIVE 0 34 1 publish n=1287 ms=3999.919 p95=4.687 p99=7.619 max=10.444 errors=0 timeouts=0
LIVE 0 34 1 confirm n=1099 ms=3999.919 p95=6.196 p99=9.740 max=14.144 errors=0 timeouts=0
LIVE 0 34 2 publish n=1287 ms=3999.919 p95=4.651 p99=7.395 max=11.152 errors=0 timeouts=0
LIVE 0 34 2 confirm n=1105 ms=3999.919 p95=5.832 p99=8.195 max=10.425 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 0.001
LOCK partition.cleanup.lock.wait 0.548
LOCK partition.cleanup.lock.held 15.107
LOCK partition.cleanup.lock.identity 10.437
LOCK partition.cleanup.lock.guard 0.015
LOCK partition.cleanup.lock.ddl 3.896
LOCK partition.cleanup.lock.commit 0.759
RETIRE 0 mode=14 attempts=1 duration=107.215 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 0 14 1 publish n=41
LIVE 0 14 1 publish n=1294 ms=3999.605 p95=3.916 p99=5.846 max=10.939 errors=0 timeouts=0
OVERLAP 0 14 1 confirm n=33
LIVE 0 14 1 confirm n=1110 ms=3999.605 p95=4.799 p99=8.172 max=15.549 errors=0 timeouts=0
OVERLAP 0 14 2 publish n=39
LIVE 0 14 2 publish n=1287 ms=3999.605 p95=4.007 p99=6.431 max=10.541 errors=0 timeouts=0
OVERLAP 0 14 2 confirm n=36
LIVE 0 14 2 confirm n=1120 ms=3999.605 p95=4.636 p99=7.501 max=16.438 errors=0 timeouts=0
LIVE 0 35 1 publish n=1409 ms=4000.043 p95=3.607 p99=5.055 max=10.748 errors=0 timeouts=0
LIVE 0 35 1 confirm n=1225 ms=4000.043 p95=4.004 p99=5.874 max=11.350 errors=0 timeouts=0
LIVE 0 35 2 publish n=1406 ms=4000.043 p95=3.352 p99=4.598 max=11.142 errors=0 timeouts=0
LIVE 0 35 2 confirm n=1238 ms=4000.043 p95=3.952 p99=5.761 max=10.770 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 0.000
LOCK partition.cleanup.lock.wait 1.485
LOCK partition.cleanup.lock.held 11.829
LOCK partition.cleanup.lock.identity 9.600
LOCK partition.cleanup.lock.guard 0.005
LOCK partition.cleanup.lock.ddl 2.052
LOCK partition.cleanup.lock.commit 0.171
RETIRE 0 mode=15 attempts=1 duration=113.517 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 0 15 1 publish n=32
LIVE 0 15 1 publish n=1284 ms=3999.098 p95=3.992 p99=6.490 max=18.635 errors=0 timeouts=0
OVERLAP 0 15 1 confirm n=33
LIVE 0 15 1 confirm n=1134 ms=3999.098 p95=4.784 p99=6.781 max=17.446 errors=0 timeouts=0
OVERLAP 0 15 2 publish n=36
LIVE 0 15 2 publish n=1280 ms=3999.098 p95=4.119 p99=7.106 max=16.376 errors=0 timeouts=0
OVERLAP 0 15 2 confirm n=31
LIVE 0 15 2 confirm n=1130 ms=3999.098 p95=4.771 p99=6.779 max=21.340 errors=0 timeouts=0
LOSSES 0 mode=14 tasks=0 messages=0 rows=0
SEED 1704326400 16 publish=12785.876 form=6292.432 finish=9813.949
LIVE 0 36 1 publish n=1365 ms=3999.247 p95=3.877 p99=5.880 max=11.164 errors=0 timeouts=0
LIVE 0 36 1 confirm n=1181 ms=3999.247 p95=4.797 p99=7.440 max=8.576 errors=0 timeouts=0
LIVE 0 36 2 publish n=1355 ms=3999.247 p95=4.041 p99=5.864 max=12.396 errors=0 timeouts=0
LIVE 0 36 2 confirm n=1190 ms=3999.247 p95=4.504 p99=6.741 max=11.023 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 557.684
LOCK partition.cleanup.lock.wait 0.681
LOCK partition.cleanup.lock.held 9.821
LOCK partition.cleanup.lock.identity 6.173
LOCK partition.cleanup.lock.guard 0.006
LOCK partition.cleanup.lock.ddl 2.953
LOCK partition.cleanup.lock.commit 0.689
RETIRE 0 mode=16 attempts=1 duration=732.967 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 0 16 1 publish n=255
LIVE 0 16 1 publish n=1207 ms=3999.579 p95=4.723 p99=6.765 max=67.406 errors=0 timeouts=0
OVERLAP 0 16 1 confirm n=230
LIVE 0 16 1 confirm n=1101 ms=3999.579 p95=5.264 p99=7.486 max=16.308 errors=0 timeouts=0
OVERLAP 0 16 2 publish n=259
LIVE 0 16 2 publish n=1218 ms=3999.579 p95=4.577 p99=7.408 max=80.445 errors=0 timeouts=0
OVERLAP 0 16 2 confirm n=235
LIVE 0 16 2 confirm n=1107 ms=3999.579 p95=5.197 p99=7.987 max=18.628 errors=0 timeouts=0
LIVE 0 37 1 publish n=1247 ms=3999.845 p95=4.092 p99=7.395 max=16.142 errors=0 timeouts=0
LIVE 0 37 1 confirm n=1070 ms=3999.845 p95=5.181 p99=7.833 max=15.589 errors=0 timeouts=0
LIVE 0 37 2 publish n=1244 ms=3999.845 p95=4.464 p99=6.957 max=17.041 errors=0 timeouts=0
LIVE 0 37 2 confirm n=1085 ms=3999.845 p95=5.100 p99=7.789 max=16.183 errors=0 timeouts=0
RETIRE 0 mode=17 attempts=1 duration=118.736 archived=0 blocked=1 skipped=0 failed=0
RETIRE 0 mode=17 attempts=2 duration=156.409 archived=0 blocked=1 skipped=0 failed=0
LOCK partition.cleanup.lock.evidence 90.434
LOCK partition.cleanup.lock.wait 0.423
LOCK partition.cleanup.lock.held 13.704
LOCK partition.cleanup.lock.identity 8.669
LOCK partition.cleanup.lock.guard 0.010
LOCK partition.cleanup.lock.ddl 3.820
LOCK partition.cleanup.lock.commit 1.205
RETIRE 0 mode=17 attempts=3 duration=266.795 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 0 17 1 publish n=258
LIVE 0 17 1 publish n=1318 ms=3999.209 p95=3.654 p99=6.096 max=293.565 errors=0 timeouts=0
OVERLAP 0 17 1 confirm n=227
LIVE 0 17 1 confirm n=1152 ms=3999.209 p95=4.479 p99=6.635 max=226.846 errors=0 timeouts=0
OVERLAP 0 17 2 publish n=261
LIVE 0 17 2 publish n=1322 ms=3999.209 p95=3.712 p99=5.660 max=283.590 errors=0 timeouts=0
OVERLAP 0 17 2 confirm n=230
LIVE 0 17 2 confirm n=1147 ms=3999.209 p95=4.566 p99=6.697 max=240.584 errors=0 timeouts=0
LOSSES 0 mode=16 tasks=1000 messages=2000 rows=2
SEED 1704412800 16 publish=12893.733 form=6487.446 finish=10950.212
LIVE 1 36 1 publish n=849 ms=4001.260 p95=7.003 p99=9.702 max=18.730 errors=0 timeouts=0
LIVE 1 36 1 confirm n=761 ms=4001.260 p95=7.447 p99=11.282 max=14.819 errors=0 timeouts=0
LIVE 1 36 2 publish n=846 ms=4001.260 p95=6.922 p99=9.494 max=13.651 errors=0 timeouts=0
LIVE 1 36 2 confirm n=764 ms=4001.260 p95=6.991 p99=10.523 max=15.719 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 676.674
LOCK partition.cleanup.lock.wait 0.553
LOCK partition.cleanup.lock.held 16.946
LOCK partition.cleanup.lock.identity 9.478
LOCK partition.cleanup.lock.guard 0.011
LOCK partition.cleanup.lock.ddl 3.766
LOCK partition.cleanup.lock.commit 3.692
RETIRE 1 mode=16 attempts=1 duration=832.722 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 1 16 1 publish n=195
LIVE 1 16 1 publish n=1064 ms=3998.840 p95=4.526 p99=6.237 max=418.721 errors=0 timeouts=0
OVERLAP 1 16 1 confirm n=177
LIVE 1 16 1 confirm n=957 ms=3998.840 p95=5.630 p99=7.244 max=299.433 errors=0 timeouts=0
OVERLAP 1 16 2 publish n=196
LIVE 1 16 2 publish n=1071 ms=3998.840 p95=4.967 p99=7.189 max=343.014 errors=0 timeouts=0
OVERLAP 1 16 2 confirm n=177
LIVE 1 16 2 confirm n=953 ms=3998.840 p95=5.418 p99=7.269 max=351.857 errors=0 timeouts=0
LIVE 1 37 1 publish n=1384 ms=4000.289 p95=3.396 p99=4.722 max=116.760 errors=0 timeouts=0
LIVE 1 37 1 confirm n=1202 ms=4000.289 p95=3.815 p99=5.644 max=150.267 errors=0 timeouts=0
LIVE 1 37 2 publish n=1385 ms=4000.289 p95=3.446 p99=5.339 max=83.167 errors=0 timeouts=0
LIVE 1 37 2 confirm n=1201 ms=4000.289 p95=3.975 p99=5.380 max=140.210 errors=0 timeouts=0
RETIRE 1 mode=17 attempts=1 duration=135.920 archived=0 blocked=1 skipped=0 failed=0
RETIRE 1 mode=17 attempts=2 duration=135.297 archived=0 blocked=1 skipped=0 failed=0
RETIRE 1 mode=17 attempts=3 duration=127.194 archived=0 blocked=1 skipped=0 failed=0
RETIRE 1 mode=17 attempts=4 duration=142.584 archived=0 blocked=1 skipped=0 failed=0
RETIRE 1 mode=17 attempts=5 duration=123.704 archived=0 blocked=1 skipped=0 failed=0
LOCK partition.cleanup.lock.evidence 79.034
LOCK partition.cleanup.lock.wait 1.427
LOCK partition.cleanup.lock.held 13.268
LOCK partition.cleanup.lock.identity 10.469
LOCK partition.cleanup.lock.guard 0.109
LOCK partition.cleanup.lock.ddl 1.584
LOCK partition.cleanup.lock.commit 1.107
RETIRE 1 mode=17 attempts=6 duration=236.760 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 1 17 1 publish n=378
LIVE 1 17 1 publish n=1246 ms=3998.481 p95=4.364 p99=6.686 max=179.973 errors=0 timeouts=0
OVERLAP 1 17 1 confirm n=346
LIVE 1 17 1 confirm n=1156 ms=3998.481 p95=4.734 p99=7.147 max=10.267 errors=0 timeouts=0
OVERLAP 1 17 2 publish n=387
LIVE 1 17 2 publish n=1253 ms=3998.481 p95=4.151 p99=6.110 max=161.570 errors=0 timeouts=0
OVERLAP 1 17 2 confirm n=350
LIVE 1 17 2 confirm n=1165 ms=3998.481 p95=4.695 p99=6.568 max=11.016 errors=0 timeouts=0
LOSSES 1 mode=16 tasks=1000 messages=2000 rows=4
SEED 1704499200 14 publish=14466.438 form=7213.808 finish=9486.309
LIVE 1 34 1 publish n=1253 ms=3999.869 p95=4.632 p99=7.917 max=16.496 errors=0 timeouts=0
LIVE 1 34 1 confirm n=959 ms=3999.869 p95=5.463 p99=9.892 max=836.131 errors=0 timeouts=0
LIVE 1 34 2 publish n=1240 ms=3999.869 p95=4.414 p99=8.594 max=253.516 errors=0 timeouts=0
LIVE 1 34 2 confirm n=954 ms=3999.869 p95=5.466 p99=9.903 max=559.528 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 0.000
LOCK partition.cleanup.lock.wait 1.186
LOCK partition.cleanup.lock.held 9.685
LOCK partition.cleanup.lock.identity 6.192
LOCK partition.cleanup.lock.guard 0.008
LOCK partition.cleanup.lock.ddl 2.458
LOCK partition.cleanup.lock.commit 1.027
RETIRE 1 mode=14 attempts=1 duration=114.877 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 1 14 1 publish n=36
LIVE 1 14 1 publish n=1314 ms=4000.066 p95=4.266 p99=7.306 max=10.392 errors=0 timeouts=0
OVERLAP 1 14 1 confirm n=31
LIVE 1 14 1 confirm n=1169 ms=4000.066 p95=4.826 p99=7.676 max=13.184 errors=0 timeouts=0
OVERLAP 1 14 2 publish n=36
LIVE 1 14 2 publish n=1311 ms=4000.066 p95=4.276 p99=6.241 max=11.460 errors=0 timeouts=0
OVERLAP 1 14 2 confirm n=34
LIVE 1 14 2 confirm n=1182 ms=4000.066 p95=4.803 p99=6.832 max=11.640 errors=0 timeouts=0
LIVE 1 35 1 publish n=1386 ms=4001.308 p95=3.680 p99=5.915 max=7.535 errors=0 timeouts=0
LIVE 1 35 1 confirm n=1203 ms=4001.308 p95=4.489 p99=6.244 max=9.794 errors=0 timeouts=0
LIVE 1 35 2 publish n=1378 ms=4001.308 p95=3.819 p99=5.605 max=10.146 errors=0 timeouts=0
LIVE 1 35 2 confirm n=1194 ms=4001.308 p95=4.336 p99=6.520 max=8.786 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 0.000
LOCK partition.cleanup.lock.wait 1.042
LOCK partition.cleanup.lock.held 11.274
LOCK partition.cleanup.lock.identity 6.739
LOCK partition.cleanup.lock.guard 0.011
LOCK partition.cleanup.lock.ddl 4.319
LOCK partition.cleanup.lock.commit 0.206
RETIRE 1 mode=15 attempts=1 duration=117.603 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 1 15 1 publish n=40
LIVE 1 15 1 publish n=1373 ms=3999.640 p95=3.678 p99=6.013 max=15.388 errors=0 timeouts=0
OVERLAP 1 15 1 confirm n=38
LIVE 1 15 1 confirm n=1191 ms=3999.640 p95=4.515 p99=7.498 max=11.035 errors=0 timeouts=0
OVERLAP 1 15 2 publish n=42
LIVE 1 15 2 publish n=1361 ms=3999.640 p95=3.897 p99=5.718 max=43.231 errors=0 timeouts=0
OVERLAP 1 15 2 confirm n=36
LIVE 1 15 2 confirm n=1189 ms=3999.640 p95=4.498 p99=7.179 max=13.465 errors=0 timeouts=0
LOSSES 1 mode=14 tasks=0 messages=0 rows=4
SEED 1704585600 12 publish=13043.765 form=7036.034 finish=11298.371
LIVE 1 32 1 publish n=1411 ms=4000.047 p95=3.328 p99=4.886 max=8.054 errors=0 timeouts=0
LIVE 1 32 1 confirm n=1211 ms=4000.047 p95=4.057 p99=5.736 max=7.665 errors=0 timeouts=0
LIVE 1 32 2 publish n=1405 ms=4000.047 p95=3.328 p99=4.869 max=7.288 errors=0 timeouts=0
LIVE 1 32 2 confirm n=1203 ms=4000.047 p95=4.224 p99=5.738 max=7.445 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 1275.131
LOCK partition.cleanup.lock.wait 1.093
LOCK partition.cleanup.lock.held 95.268
LOCK partition.cleanup.lock.identity 5.228
LOCK partition.cleanup.lock.guard 0.030
LOCK partition.cleanup.lock.ddl 89.619
LOCK partition.cleanup.lock.commit 0.391
RETIRE 1 mode=12 attempts=1 duration=1654.433 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 1 12 1 publish n=636
LIVE 1 12 1 publish n=1487 ms=3999.783 p95=3.147 p99=4.598 max=8.289 errors=0 timeouts=0
OVERLAP 1 12 1 confirm n=535
LIVE 1 12 1 confirm n=1275 ms=3999.783 p95=3.703 p99=6.003 max=95.093 errors=0 timeouts=0
OVERLAP 1 12 2 publish n=642
LIVE 1 12 2 publish n=1492 ms=3999.783 p95=3.037 p99=4.724 max=8.375 errors=0 timeouts=0
OVERLAP 1 12 2 confirm n=567
LIVE 1 12 2 confirm n=1304 ms=3999.783 p95=3.749 p99=5.976 max=13.104 errors=0 timeouts=0
LIVE 1 33 1 publish n=1389 ms=4000.523 p95=3.654 p99=5.544 max=7.457 errors=0 timeouts=0
LIVE 1 33 1 confirm n=1190 ms=4000.523 p95=4.339 p99=6.494 max=8.478 errors=0 timeouts=0
LIVE 1 33 2 publish n=1390 ms=4000.523 p95=3.637 p99=5.536 max=9.003 errors=0 timeouts=0
LIVE 1 33 2 confirm n=1186 ms=4000.523 p95=4.444 p99=7.015 max=8.815 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 193.127
LOCK partition.cleanup.lock.wait 0.477
LOCK partition.cleanup.lock.held 10.384
LOCK partition.cleanup.lock.identity 6.441
LOCK partition.cleanup.lock.guard 0.026
LOCK partition.cleanup.lock.ddl 3.014
LOCK partition.cleanup.lock.commit 0.903
RETIRE 1 mode=13 attempts=1 duration=356.354 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 1 13 1 publish n=130
LIVE 1 13 1 publish n=1369 ms=4000.143 p95=3.971 p99=6.978 max=12.570 errors=0 timeouts=0
OVERLAP 1 13 1 confirm n=118
LIVE 1 13 1 confirm n=1190 ms=4000.143 p95=4.864 p99=8.745 max=15.838 errors=0 timeouts=0
OVERLAP 1 13 2 publish n=131
LIVE 1 13 2 publish n=1351 ms=4000.143 p95=4.106 p99=6.499 max=10.887 errors=0 timeouts=0
OVERLAP 1 13 2 confirm n=115
LIVE 1 13 2 confirm n=1187 ms=4000.143 p95=4.790 p99=7.885 max=12.057 errors=0 timeouts=0
LOSSES 1 mode=12 tasks=0 messages=0 rows=4
SEED 1704672000 10 publish=15820.331 form=13021.310 finish=10815.399
LIVE 1 30 1 publish n=1286 ms=3999.486 p95=4.261 p99=6.228 max=9.233 errors=0 timeouts=0
LIVE 1 30 1 confirm n=1072 ms=3999.486 p95=5.713 p99=8.169 max=9.324 errors=0 timeouts=0
LIVE 1 30 2 publish n=1263 ms=3999.486 p95=4.328 p99=6.238 max=8.056 errors=0 timeouts=0
LIVE 1 30 2 confirm n=1072 ms=3999.486 p95=5.625 p99=8.502 max=14.261 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 0.000
LOCK partition.cleanup.lock.wait 0.841
LOCK partition.cleanup.lock.held 241.287
LOCK partition.cleanup.lock.identity 86.640
LOCK partition.cleanup.lock.guard 0.009
LOCK partition.cleanup.lock.ddl 154.063
LOCK partition.cleanup.lock.commit 0.576
RETIRE 1 mode=10 attempts=1 duration=854.299 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 1 10 1 publish n=311
LIVE 1 10 1 publish n=1406 ms=4000.139 p95=3.288 p99=4.422 max=6.933 errors=0 timeouts=0
OVERLAP 1 10 1 confirm n=179
LIVE 1 10 1 confirm n=1122 ms=4000.139 p95=3.830 p99=5.424 max=245.210 errors=0 timeouts=0
OVERLAP 1 10 2 publish n=311
LIVE 1 10 2 publish n=1403 ms=4000.139 p95=3.350 p99=4.202 max=6.477 errors=0 timeouts=0
OVERLAP 1 10 2 confirm n=267
LIVE 1 10 2 confirm n=1214 ms=4000.139 p95=3.875 p99=5.250 max=11.180 errors=0 timeouts=0
LIVE 1 31 1 publish n=1472 ms=3999.368 p95=2.926 p99=4.111 max=12.176 errors=0 timeouts=0
LIVE 1 31 1 confirm n=1295 ms=3999.368 p95=3.500 p99=4.634 max=5.703 errors=0 timeouts=0
LIVE 1 31 2 publish n=1480 ms=3999.368 p95=2.928 p99=3.795 max=6.423 errors=0 timeouts=0
LIVE 1 31 2 confirm n=1296 ms=3999.368 p95=3.535 p99=4.583 max=6.326 errors=0 timeouts=0
LOCK partition.cleanup.lock.evidence 0.001
LOCK partition.cleanup.lock.wait 0.940
LOCK partition.cleanup.lock.held 24.667
LOCK partition.cleanup.lock.identity 19.066
LOCK partition.cleanup.lock.guard 0.068
LOCK partition.cleanup.lock.ddl 5.141
LOCK partition.cleanup.lock.commit 0.391
RETIRE 1 mode=11 attempts=1 duration=253.164 archived=1 blocked=0 skipped=0 failed=0
OVERLAP 1 11 1 publish n=69
LIVE 1 11 1 publish n=1352 ms=3999.714 p95=3.427 p99=4.485 max=27.487 errors=0 timeouts=0
OVERLAP 1 11 1 confirm n=65
LIVE 1 11 1 confirm n=1159 ms=3999.714 p95=4.053 p99=5.212 max=8.160 errors=0 timeouts=0
OVERLAP 1 11 2 publish n=81
LIVE 1 11 2 publish n=1358 ms=3999.714 p95=3.381 p99=4.856 max=7.479 errors=0 timeouts=0
OVERLAP 1 11 2 confirm n=68
LIVE 1 11 2 confirm n=1150 ms=3999.714 p95=4.179 p99=5.349 max=7.991 errors=0 timeouts=0
LOSSES 1 mode=10 tasks=0 messages=0 rows=4
LOSS_BYTES 32768
~~~

</details>
