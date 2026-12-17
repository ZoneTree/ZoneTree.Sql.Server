# Native API benchmark

This benchmark measures ZoneTree.Sql.Server through its native .NET client, with the
database in memory. Each workload also runs in embedded ZoneTree.Sql, where the same
work happens in one process, so the cost of the connection stays visible. An echo
through PureGate.Socket, with the request and response sizes of a point query, shows
the transport's round trip without SQL.

**Over loopback TCP with 16 client threads, ZoneTree.Sql.Server completed 190_477
atomic transfers and 212_449 individually committed inserts per second.** With one
client thread, a point query took 10.2 µs at the median. Bulk inserts with four
workers reached 2_111_317 rows per second, 0.99 times the embedded engine's rate.

[Loopback TCP](#loopback-tcp) · [Unix socket](#unix-socket) · [Workloads](#workloads) · [Run the benchmark](#run-the-benchmark)

## Results

The host ran Ubuntu 26.10 on a 20-core Intel Core Ultra 7 265KF. The .NET 11 Release
Native AOT harness loaded 100_000 rows and measured each case for 5 seconds after a
2-second warm-up. The harness caps bulk inserts and scans at 4 workers. The
`remote/embedded` column divides server throughput by embedded throughput, and
`floor` marks the echo.

### Loopback TCP

| Workload | Threads | Engine | ops/s | rows/s | p50 µs | p99 µs | p99.9 µs | client B/op | server B/op | remote/embedded |
| --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| echo | 1 | floor | 58_544 | 58_544 | 12.8 | 188.4 | 409.6 | 529 | 529 |  |
| point | 1 | embedded | 4_318_452 | 4_318_452 | 0.2 | 0.4 | 0.8 | 44 |  |  |
| point | 1 | server | 89_367 | 89_367 | 10.2 | 13.8 | 172.0 | 962 | 89 | 0.02 |
| range | 1 | embedded | 111_654 | 5_581_121 | 8.2 | 13.3 | 16.4 | 2_265 |  |  |
| range | 1 | server | 39_246 | 1_961_793 | 23.6 | 32.8 | 376.8 | 3_309 | 2_269 | 0.35 |
| insert | 1 | embedded | 705_917 | 705_917 | 0.7 | 4.0 | 8.7 | 1_847 |  |  |
| insert | 1 | server | 86_760 | 86_760 | 10.2 | 16.4 | 163.8 | 906 | 1_521 | 0.12 |
| update | 1 | embedded | 432_607 | 432_607 | 1.8 | 4.4 | 8.2 | 1_648 |  |  |
| update | 1 | server | 73_426 | 73_426 | 11.8 | 20.5 | 188.4 | 906 | 1_840 | 0.17 |
| transfer | 1 | embedded | 336_227 | 672_453 | 2.2 | 4.6 | 8.2 | 2_579 |  |  |
| transfer | 1 | server | 68_939 | 137_878 | 12.8 | 20.5 | 196.6 | 1_203 | 2_704 | 0.21 |
| bulk | 1 | embedded | 2_409 | 2_408_994 | 327.7 | 491.5 | 1_376.3 | 476_193 |  |  |
| bulk | 1 | server | 1_197 | 1_196_543 | 720.9 | 1_114.1 | 32_505.9 | 7_237 | 752_693 | 0.50 |
| scan | 1 | embedded | 365 | 36_517_561 | 2_621.4 | 2_752.5 | 2_752.5 | 15 |  |  |
| scan | 1 | server | 141 | 14_119_809 | 6_815.7 | 10_485.8 | 12_582.9 | 7_233_788 | 937_758 | 0.39 |
| echo | 16 | floor | 350_316 | 350_316 | 31.7 | 204.8 | 344.1 | 529 | 602 |  |
| point | 16 | embedded | 20_678_974 | 20_678_974 | 0.5 | 1.0 | 1.5 | 44 |  |  |
| point | 16 | server | 311_722 | 311_722 | 34.8 | 196.6 | 442.4 | 592 | 568 | 0.02 |
| range | 16 | embedded | 860_073 | 42_993_252 | 15.4 | 21.5 | 26.6 | 2_270 |  |  |
| range | 16 | server | 163_820 | 8_188_820 | 69.6 | 311.3 | 475.1 | 2_922 | 2_809 | 0.19 |
| insert | 16 | embedded | 465_611 | 465_611 | 3.5 | 786.4 | 1_703.9 | 2_040 |  |  |
| insert | 16 | server | 212_449 | 212_449 | 49.2 | 344.1 | 557.1 | 559 | 2_234 | 0.46 |
| update | 16 | embedded | 345_018 | 345_018 | 5.1 | 1_114.1 | 1_638.4 | 1_736 |  |  |
| update | 16 | server | 198_972 | 198_972 | 53.2 | 344.1 | 557.1 | 564 | 2_309 | 0.58 |
| transfer | 16 | embedded | 249_805 | 499_610 | 6.4 | 1_441.8 | 2_883.6 | 2_657 |  |  |
| transfer | 16 | server | 190_477 | 380_954 | 57.3 | 344.1 | 622.6 | 860 | 3_175 | 0.76 |
| bulk | 4 | embedded | 2_129 | 2_129_449 | 1_572.9 | 2_359.3 | 92_274.7 | 613_685 |  |  |
| bulk | 4 | server | 2_111 | 2_111_317 | 1_638.4 | 2_490.4 | 79_691.8 | 7_187 | 637_721 | 0.99 |
| scan | 4 | embedded | 1_330 | 133_027_541 | 2_883.6 | 3_014.7 | 3_670.0 | 20 |  |  |
| scan | 4 | server | 501 | 50_139_355 | 7_864.3 | 13_631.5 | 14_680.1 | 7_237_478 | 935_840 | 0.38 |

### Unix socket

| Workload | Threads | Engine | ops/s | rows/s | p50 µs | p99 µs | p99.9 µs | client B/op | server B/op | remote/embedded |
| --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| echo | 1 | floor | 87_266 | 87_266 | 10.8 | 19.5 | 139.3 | 529 | 528 |  |
| point | 1 | embedded | 4_293_497 | 4_293_497 | 0.2 | 0.4 | 0.8 | 44 |  |  |
| point | 1 | server | 67_546 | 67_546 | 13.8 | 20.5 | 188.4 | 553 | 151 | 0.02 |
| range | 1 | embedded | 111_538 | 5_575_347 | 8.2 | 13.3 | 16.4 | 2_265 |  |  |
| range | 1 | server | 7_768 | 388_323 | 34.8 | 524.3 | 622.6 | 2_901 | 2_514 | 0.07 |
| insert | 1 | embedded | 749_428 | 749_428 | 0.7 | 4.0 | 8.7 | 1_832 |  |  |
| insert | 1 | server | 53_572 | 53_572 | 15.4 | 57.3 | 393.2 | 497 | 1_528 | 0.07 |
| update | 1 | embedded | 436_675 | 436_675 | 1.8 | 4.1 | 8.2 | 1_647 |  |  |
| update | 1 | server | 46_639 | 46_639 | 17.4 | 180.2 | 360.4 | 497 | 1_704 | 0.11 |
| transfer | 1 | embedded | 331_689 | 663_377 | 2.3 | 5.1 | 9.7 | 2_581 |  |  |
| transfer | 1 | server | 38_621 | 77_241 | 18.4 | 229.4 | 475.1 | 794 | 2_620 | 0.12 |
| bulk | 1 | embedded | 2_464 | 2_463_591 | 327.7 | 475.1 | 1_441.8 | 471_881 |  |  |
| bulk | 1 | server | 1_199 | 1_199_355 | 720.9 | 1_114.1 | 33_554.4 | 6_806 | 743_112 | 0.49 |
| scan | 1 | embedded | 363 | 36_257_262 | 2_752.5 | 2_752.5 | 2_883.6 | 19 |  |  |
| scan | 1 | server | 132 | 13_159_828 | 7_077.9 | 11_534.3 | 13_107.2 | 7_219_277 | 928_781 | 0.36 |
| echo | 16 | floor | 511_837 | 511_837 | 17.4 | 180.2 | 344.1 | 529 | 604 |  |
| point | 16 | embedded | 22_063_765 | 22_063_765 | 0.4 | 0.9 | 1.5 | 44 |  |  |
| point | 16 | server | 472_488 | 472_488 | 20.5 | 147.5 | 409.6 | 553 | 510 | 0.02 |
| range | 16 | embedded | 870_404 | 43_509_639 | 14.8 | 20.5 | 25.6 | 2_269 |  |  |
| range | 16 | server | 208_914 | 10_442_982 | 59.4 | 278.5 | 426.0 | 2_898 | 2_752 | 0.24 |
| insert | 16 | embedded | 469_903 | 469_903 | 3.3 | 917.5 | 1_769.5 | 2_045 |  |  |
| insert | 16 | server | 239_850 | 239_850 | 32.8 | 376.8 | 753.7 | 497 | 2_413 | 0.51 |
| update | 16 | embedded | 371_264 | 371_264 | 5.4 | 819.2 | 1_638.4 | 1_761 |  |  |
| update | 16 | server | 224_392 | 224_392 | 32.8 | 409.6 | 786.4 | 497 | 2_314 | 0.60 |
| transfer | 16 | embedded | 277_495 | 554_989 | 6.4 | 1_179.6 | 2_883.6 | 2_652 |  |  |
| transfer | 16 | server | 201_374 | 402_748 | 38.9 | 458.8 | 1_114.1 | 794 | 3_136 | 0.73 |
| bulk | 4 | embedded | 2_093 | 2_092_565 | 1_638.4 | 2_359.3 | 71_303.2 | 621_204 |  |  |
| bulk | 4 | server | 2_108 | 2_108_464 | 1_638.4 | 2_490.4 | 71_303.2 | 6_806 | 641_289 | 1.01 |
| scan | 4 | embedded | 1_322 | 132_228_491 | 2_883.6 | 4_063.2 | 4_194.3 | 20 |  |  |
| scan | 4 | server | 519 | 51_919_344 | 7_602.2 | 13_107.2 | 13_107.2 | 7_225_806 | 929_494 | 0.39 |

The [native API CSV](../benchmarks/reference/servers/native.csv) has the raw counts behind both tables.

## Workloads

| Workload | Operation |
| --- | --- |
| `point` | `SELECT name, score, created FROM bench WHERE id = ?1`, a random id |
| `range` | `SELECT id, name FROM bench WHERE k >= ?1 ORDER BY k LIMIT 50` |
| `insert` | Autocommit `INSERT` of one row |
| `update` | Autocommit `UPDATE` of one row by primary key |
| `transfer` | Two `UPDATE`s as an atomic batch (one round trip), retried by the server on conflict. Embedded uses `session.Execute(tx => ...)` |
| `bulk` | `BEGIN`, 1_000 `INSERT`s, `COMMIT` in one batch |
| `scan` | Every row of the table, streamed |

Each case runs in fresh processes: a server with its own copy of the data and a
client with one session per worker over a shared connection. The embedded process runs
the same work on its own copy. The echo uses PureGate.Socket with the server's codec,
a 24-byte request and a 96-byte response. ZoneTree.Sql.Server can use loopback
optimizations that the echo handler does not have.

Each case reports operations and rows per second, latency percentiles from a
log-linear histogram accurate to about 6%, and the bytes allocated per operation in
the client and server processes during the measured phase.

The harness uses all 20 cores without pinning. One-thread latency varies between
runs, because the host mixes performance and efficiency cores and idle cores can
enter deep sleep states.

## Run the benchmark

On an idle 20-core Linux x64 host with the .NET 11 SDK and the Native AOT
prerequisites (Clang and the zlib development headers), run from the repository root

```bash
python3 scripts/refresh-perf.py --suite native
```

The script builds the `ztsql-bench` harness in .NET 11 Release Native AOT and runs
both transports. It checks that every case completed with the expected rows per
operation before it updates this report, the README highlight and the CSV.
It also prints each change from the committed results. Use `--suite all` to refresh
the [server comparison](perf-query.md#run-the-benchmarks) in the same run. That section
also describes saved runs and replays.

To try other settings without changing published files, run the harness directly.

```bash
dotnet publish benchmarks/ZoneTree.Sql.Server.Benchmarks -c Release -r linux-x64 -o .tmp/ztsql-bench
.tmp/ztsql-bench/ztsql-bench run --workloads point,range --threads 1,4 --transport unix
```
