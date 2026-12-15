# ZoneTree.Sql.Server performance

The native API benchmark compares ZoneTree.Sql.Server with embedded ZoneTree.Sql and a
PureGate.Socket echo round trip. [plan.md](plan.md) has the targets.

## How to run

The harness is one executable, `ztsql-bench` (benchmarks/ZoneTree.Sql.Server.Benchmarks), published with Native
AOT, in Release, on .NET 11. Run both transports from the repository root.

```bash
dotnet publish benchmarks/ZoneTree.Sql.Server.Benchmarks -c Release -r linux-x64 -o publish
./publish/ztsql-bench run --threads 1,16 \
    --seconds 5 --warmup 2 --rows 100000 --transport tcp --out tcp.md
./publish/ztsql-bench run --threads 1,16 \
    --seconds 5 --warmup 2 --rows 100000 --transport unix --out unix.md
```

Each case runs in fresh processes. The client uses one session per worker over a shared connection.
The embedded engine runs the same workload on its own copy of the in-memory data.
The echo rows (labelled `floor`) use PureGate.Socket with the same codec, a 24-byte request and a
96-byte response. The SQL server can use loopback optimizations unavailable to the echo handler.
Client and server run on one machine over loopback TCP (`--transport tcp`) or a Unix socket (`--transport unix --socket <path>`).

Every case reports operations and rows per second, latency percentiles (a log-linear histogram, within about 6%),
and bytes allocated per operation in the client process and in the server process, read at the edges of the
measured phase.

| Workload | Operation |
| --- | --- |
| `point` | `SELECT name, score, created FROM bench WHERE id = ?1`, a random id |
| `range` | `SELECT id, name FROM bench WHERE k >= ?1 ORDER BY k LIMIT 50` |
| `insert` | Autocommit `INSERT` of one row |
| `update` | Autocommit `UPDATE` of one row by primary key |
| `transfer` | Two `UPDATE`s as an atomic batch (one round trip), retried by the server on conflict. Embedded uses `session.Execute(tx => ...)` |
| `bulk` | `BEGIN`, 1_000 `INSERT`s, `COMMIT` in one batch |
| `scan` | Every row of the table, streamed |

## Results

The host ran Ubuntu 26.10 on a 20-core Intel Core Ultra 7 265KF. The .NET 11 Release
Native AOT harness loaded 100_000 rows and measured each case for 5 seconds after a
2-second warm-up. The harness caps bulk inserts and scans at 4 workers. The
`remote/embedded` column divides server throughput by embedded throughput.

### Loopback TCP

| Workload | Threads | Engine | ops/s | rows/s | p50 µs | p99 µs | p99.9 µs | client B/op | server B/op | remote/embedded |
| --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| echo | 1 | floor | 67_915 | 67_915 | 12.8 | 25.6 | 254.0 | 529 | 536 |  |
| point | 1 | embedded | 2_601_478 | 2_601_478 | 0.2 | 0.7 | 1.2 | 44 |  |  |
| point | 1 | server | 88_384 | 88_384 | 10.2 | 14.3 | 180.2 | 962 | 88 | 0.03 |
| range | 1 | embedded | 70_268 | 3_512_429 | 13.8 | 21.5 | 24.6 | 2_194 |  |  |
| range | 1 | server | 31_542 | 1_576_744 | 29.7 | 73.7 | 393.2 | 3_309 | 2_199 | 0.45 |
| insert | 1 | embedded | 642_304 | 642_304 | 0.8 | 3.8 | 8.2 | 2_541 |  |  |
| insert | 1 | server | 83_677 | 83_677 | 10.2 | 17.4 | 180.2 | 906 | 2_178 | 0.13 |
| update | 1 | embedded | 387_696 | 387_696 | 2.0 | 4.1 | 6.1 | 2_838 |  |  |
| update | 1 | server | 73_215 | 73_215 | 12.3 | 18.4 | 196.6 | 906 | 2_865 | 0.19 |
| transfer | 1 | embedded | 302_197 | 604_395 | 2.6 | 5.9 | 11.3 | 3_643 |  |  |
| transfer | 1 | server | 66_442 | 132_884 | 13.3 | 21.5 | 188.4 | 1_203 | 3_779 | 0.22 |
| bulk | 1 | embedded | 2_176 | 2_176_478 | 360.4 | 524.3 | 29_360.1 | 604_807 |  |  |
| bulk | 1 | server | 1_044 | 1_043_728 | 852.0 | 1_179.6 | 35_651.6 | 7_215 | 921_004 | 0.48 |
| scan | 1 | embedded | 333 | 33_337_723 | 2_883.6 | 3_276.8 | 3_407.9 | 21 |  |  |
| scan | 1 | server | 138 | 13_779_818 | 6_815.7 | 11_534.3 | 12_582.9 | 7_231_133 | 937_675 | 0.41 |
| echo | 16 | floor | 402_861 | 402_861 | 29.7 | 188.4 | 327.7 | 529 | 603 |  |
| point | 16 | embedded | 14_647_344 | 14_647_344 | 0.8 | 1.9 | 2.4 | 44 |  |  |
| point | 16 | server | 285_346 | 285_346 | 36.9 | 213.0 | 442.4 | 594 | 579 | 0.02 |
| range | 16 | embedded | 707_534 | 35_368_093 | 19.5 | 30.7 | 36.9 | 2_210 |  |  |
| range | 16 | server | 155_074 | 7_751_718 | 81.9 | 327.7 | 524.3 | 2_929 | 2_748 | 0.22 |
| insert | 16 | embedded | 467_767 | 467_767 | 4.0 | 884.7 | 1_769.5 | 2_654 |  |  |
| insert | 16 | server | 214_124 | 214_124 | 49.2 | 311.3 | 557.1 | 557 | 2_990 | 0.46 |
| update | 16 | embedded | 366_172 | 366_172 | 5.9 | 884.7 | 1_441.8 | 2_933 |  |  |
| update | 16 | server | 201_792 | 201_792 | 55.3 | 327.7 | 557.1 | 563 | 3_478 | 0.55 |
| transfer | 16 | embedded | 282_109 | 564_217 | 7.2 | 983.0 | 3_538.9 | 3_771 |  |  |
| transfer | 16 | server | 178_801 | 357_603 | 61.4 | 360.4 | 655.4 | 862 | 4_189 | 0.63 |
| bulk | 4 | embedded | 2_051 | 2_051_429 | 1_638.4 | 2_228.2 | 83_886.1 | 725_799 |  |  |
| bulk | 4 | server | 2_126 | 2_125_570 | 1_572.9 | 2_359.3 | 75_497.5 | 7_210 | 743_531 | 1.04 |
| scan | 4 | embedded | 1_215 | 121_510_675 | 3_145.7 | 3_538.9 | 3_801.1 | 22 |  |  |
| scan | 4 | server | 502 | 50_199_332 | 7_864.3 | 13_107.2 | 14_155.8 | 7_236_297 | 935_625 | 0.41 |

### Unix socket

| Workload | Threads | Engine | ops/s | rows/s | p50 µs | p99 µs | p99.9 µs | client B/op | server B/op | remote/embedded |
| --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| echo | 1 | floor | 89_183 | 89_183 | 10.2 | 19.5 | 90.1 | 529 | 526 |  |
| point | 1 | embedded | 2_623_951 | 2_623_951 | 0.2 | 0.7 | 1.2 | 44 |  |  |
| point | 1 | server | 59_827 | 59_827 | 14.8 | 28.7 | 221.2 | 553 | 150 | 0.02 |
| range | 1 | embedded | 70_845 | 3_541_246 | 13.8 | 21.5 | 26.6 | 2_194 |  |  |
| range | 1 | server | 6_497 | 324_761 | 55.3 | 524.3 | 622.6 | 2_901 | 3_171 | 0.09 |
| insert | 1 | embedded | 663_694 | 663_694 | 0.8 | 4.1 | 8.2 | 2_548 |  |  |
| insert | 1 | server | 51_894 | 51_894 | 15.9 | 139.3 | 278.5 | 497 | 2_143 | 0.08 |
| update | 1 | embedded | 383_353 | 383_353 | 2.0 | 4.4 | 7.9 | 2_839 |  |  |
| update | 1 | server | 41_655 | 41_655 | 17.4 | 204.8 | 344.1 | 497 | 2_890 | 0.11 |
| transfer | 1 | embedded | 306_574 | 613_148 | 2.6 | 5.4 | 9.2 | 3_644 |  |  |
| transfer | 1 | server | 39_251 | 78_503 | 19.5 | 204.8 | 426.0 | 794 | 3_673 | 0.13 |
| bulk | 1 | embedded | 2_178 | 2_178_275 | 360.4 | 524.3 | 24_117.2 | 606_148 |  |  |
| bulk | 1 | server | 1_124 | 1_123_526 | 753.7 | 1_179.6 | 32_505.9 | 6_806 | 891_308 | 0.52 |
| scan | 1 | embedded | 336 | 33_557_618 | 2_883.6 | 3_145.7 | 3_801.1 | 21 |  |  |
| scan | 1 | server | 132 | 13_179_816 | 7_077.9 | 11_534.3 | 12_582.9 | 7_222_383 | 928_836 | 0.39 |
| echo | 16 | floor | 550_070 | 550_070 | 16.4 | 172.0 | 344.1 | 529 | 604 |  |
| point | 16 | embedded | 19_805_911 | 19_805_911 | 0.5 | 1.2 | 1.8 | 44 |  |  |
| point | 16 | server | 409_536 | 409_536 | 22.5 | 172.0 | 426.0 | 553 | 521 | 0.02 |
| range | 16 | embedded | 701_778 | 35_080_336 | 19.5 | 30.7 | 36.9 | 2_218 |  |  |
| range | 16 | server | 165_113 | 8_253_522 | 81.9 | 311.3 | 507.9 | 2_899 | 2_684 | 0.24 |
| insert | 16 | embedded | 456_865 | 456_865 | 4.1 | 917.5 | 1_769.5 | 2_643 |  |  |
| insert | 16 | server | 214_026 | 214_026 | 36.9 | 409.6 | 917.5 | 497 | 2_901 | 0.47 |
| update | 16 | embedded | 358_847 | 358_847 | 5.9 | 917.5 | 1_638.4 | 2_911 |  |  |
| update | 16 | server | 210_723 | 210_723 | 34.8 | 426.0 | 983.0 | 497 | 3_507 | 0.59 |
| transfer | 16 | embedded | 313_726 | 627_453 | 7.4 | 950.3 | 3_145.7 | 3_748 |  |  |
| transfer | 16 | server | 185_393 | 370_787 | 47.1 | 442.4 | 1_179.6 | 794 | 4_209 | 0.59 |
| bulk | 4 | embedded | 2_081 | 2_081_470 | 1_638.4 | 2_228.2 | 83_886.1 | 722_200 |  |  |
| bulk | 4 | server | 2_111 | 2_111_177 | 1_572.9 | 2_490.4 | 75_497.5 | 6_807 | 748_771 | 1.01 |
| scan | 4 | embedded | 1_223 | 122_335_867 | 3_145.7 | 3_538.9 | 3_670.0 | 22 |  |  |
| scan | 4 | server | 486 | 48_619_351 | 8_126.5 | 13_631.5 | 14_155.8 | 7_210_511 | 927_615 | 0.40 |

<details>
<summary>Earlier engineering measurements and host tuning experiments</summary>

## 2026-12-12: batches from the engine's chunks (Z8)

The server stages a batch by copying the columns of the engine's current chunk (ZoneTree.Sql's
`ZoneTreeSqlStatement.GetChunkColumn` and `Advance`) where it called `GetValue` for each value. Each run as the
baseline's, pinned to CPUs 0 to 3 (`taskset -c 0-3`), Unix socket, one thread, three times each: before is d40c0f5
on ZoneTree.Sql 7512ae2, after is this change.

| Run | scan rows/s | scan p50 ms | range ops/s | range p50 µs | range p99 µs | point ops/s | point p50 µs | point p99 µs | server B/op: scan, range, point |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| before 1 | 5_239_911 | 18.9 | 25_694 | 32.8 | 118.8 | 76_512 | 10.8 | 94.2 | 936_241, 2_990, 825 |
| before 2 | 5_219_900 | 18.9 | 25_881 | 32.8 | 118.8 | 76_112 | 10.8 | 90.1 | 940_186, 2_990, 825 |
| before 3 | 5_159_921 | 18.9 | 25_536 | 32.8 | 118.8 | 76_441 | 10.8 | 94.2 | 940_091, 2_990, 825 |
| after 1 | 12_019_822 | 8.1 | 24_951 | 32.8 | 114.7 | 75_758 | 10.8 | 81.9 | 936_701, 2_996, 825 |
| after 2 | 12_119_701 | 8.1 | 27_996 | 30.7 | 106.5 | 72_878 | 10.8 | 94.2 | 938_316, 2_991, 825 |
| after 3 | 12_479_652 | 7.9 | 27_912 | 30.7 | 110.6 | 77_080 | 10.8 | 81.9 | 936_380, 2_991, 825 |

Point and range alone, the two builds taking turns:

| Run | point ops/s | point p99 µs | range ops/s | range p50 µs | range p99 µs |
| --- | ---: | ---: | ---: | ---: | ---: |
| before 4 | 78_452 | 77.8 | 25_633 | 32.8 | 114.7 |
| after 4 | 75_692 | 90.1 | 27_670 | 30.7 | 114.7 |
| before 5 | 76_735 | 94.2 | 25_866 | 32.8 | 118.8 |
| after 5 | 79_464 | 65.5 | 27_827 | 30.7 | 114.7 |
| before 6 | 77_099 | 90.1 | 25_750 | 32.8 | 118.8 |
| after 6 | 75_921 | 94.2 | 28_014 | 30.7 | 110.6 |

- **Scan:** 12.0 to 12.5 million rows per second, from 5.2: 2.3 to 2.4 times, 0.46 to 0.50 of the embedded
  engine's (0.20 before); a scan of 100_000 rows takes 8 ms at the median, from 19.
- **Range** (50 rows): 27_670 to 28_014 ops/s in five runs of six, from 25_536 to 25_881, and p50 30.7 µs from 32.8.
- **Point:** unchanged; its runs spread as wide before as after, p50 10.8 µs in every one. In one process, without
  the transport (a session's execute path on the same data, JIT, steady state, best of seven rounds, three runs
  each), a point query costs the server 296 to 298 ns from 313 to 317, and the range query 10.2 to 10.6 µs from
  12.6 to 13.2.
- **Server bytes per operation:** unchanged. The server's own path allocates nothing for a result's rows, staged in
  the response or streamed (AllocationTests), and the embedded scan allocates 82 bytes: a scan's 0.9 MB are
  PureGate.Socket's.
- **Where the server's time goes** (perf, server process, the same run as the baseline's profile): staging was
  74% of its samples, 25% of them the engine's steps, 20% its scan, and `Vector.Get` alone 29%; now staging is 49%,
  of which the engine's scan is 43% and copying the columns 7% (`ColumnStager.AddRows` 2%, measuring rows 1.1%,
  the fit check 0.4%, buffer writes and copies 3%). The rest is the thread pool's idle spinning, 29% (13% before),
  and PureGate.Socket's writes. About 8 ns of the server's time per row is the encoding, where it was over 100.
- **The scan's limit is now the stream, not the server:** the client process spins idle 48% of its samples, the
  server 29%; neither's own work is saturated, and the rows a stream carries per second are what the stream's pacing
  and the transport allow.

## 2026-12-12: host tuning and profiling

- **The CPU is hybrid:** CPUs 0 to 7 are performance cores (5.4 to 5.5 GHz), 8 to 19 efficiency cores (4.6
  GHz). Unpinned, where the scheduler puts the client's and the server's threads decides much of a one-thread
  run: the point query over TCP measured 28_577 ops/s with p99 393 µs unpinned, and 56_594 to 64_821 ops/s with
  p99 47 to 59 µs pinned to the performance cores (`taskset -c 0-7`, which the harness's processes inherit), with
  the floor at 72_265 to 72_860. Pin the harness for comparisons.
- **Inline socket completions** (`DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=1`, pinned): the point query over
  TCP runs 75_160 to 75_393 ops/s, p50 12.3 µs and p99 16.4 to 17.4 µs, 87% of the floor's 85_046 to 86_817. .NET
  completes a TCP socket's operations on the thread pool by default; inline, PureGate.Socket's read loop runs on
  the socket engine's thread, which costs one hop less per message each way. ztsqld could set it
  (`System.Net.Sockets.InlineCompletions` in its runtime configuration): PureGate.Socket's read loop only parses
  frames and queues them, and handlers run on its workers. To decide with a profiler's evidence.
- **Range's tail is the CPU's deep idle states, not the server.** In one process, client and server together
  (a probe published with Native AOT on .NET 11, after Z8), range runs at 28_472 to 31_194 ops/s with p99 42.6 to
  51.0 µs, and the server's slow-statement log counts 15 to 18 requests over 150 µs in 114_000 to 125_000. In separate processes pinned to the eight performance cores, runs flip between
  that and p99 500 to 600 µs at 4_000 to 14_000 ops/s; on four cores they stay good (18_000 to 24_000 ops/s, p99
  106 to 123 µs). The cores' C-states: C1 wakes in 1 µs, C2_ACPI in 127 µs, C3_ACPI in 1_048 µs, under the menu
  governor. A run enters C3 36_000 to 61_000 times on CPUs 0 to 7, the fewest in the best run: with two threads
  busy, six cores idle deeply, and a thread pool worker woken on one of them waits for it. A latency-sensitive
  host caps the deep states (a `latency-performance` tuned profile, `cpupower idle-set -d 3`, or a PM QoS request
  through `/dev/cpu_dma_latency`); comparisons pin the harness to fewer cores, or cap the states while measuring.
- **Garbage collection:** with the database in memory, a first-generation collection pauses 2 to 5 ms (it scans
  the engine's old objects): 24 to 27 in 4 s of range with server GC's dynamic heap count (DATAS), 59 to 101 ms of
  pauses in all (the AOT probe); in the same probe run on the JIT, 4 longer ones with DATAS off and 70 with
  workstation GC. Fewer allocations per request mean fewer pauses; the server's own path for
  a point query allocates nothing, and range's bytes are the engine's (2.2 KB per execution embedded) and
  PureGate.Socket's per message.
- **Scan, where the server's CPU goes** (perf, server process, pinned, Unix socket, 3.8 million rows/s): reading
  each value through `GetValue` (`Vector.Get`, building an `SqlValue`, the type's lookups) 30%; a step per row
  (the engine's `StepAsync` state machine and the staging loop) 8.5%; encoding the batch (`ColumnStager`,
  `BatchWriter`) 7%; the engine's scan itself (decoding rows, the iterator) 12%; the thread pool's idle spinning
  13.5%; GC 2%. Reading the current chunk's columns at once (Z8) takes away most of the first two, about 40% of
  the server's work for a result of many rows.

## 2026-12-11: the first run

Indicative only: three agents were building and testing on the machine at the same time, which shows in the
tails. Intel Core Ultra 7 265KF (20 cores), Ubuntu 26.10, .NET 11.0.0, Native AOT, loopback TCP, 100_000 rows, 3 s
measured after 1 s.

| Workload | Threads | ops/s | p50 µs | p99 µs | client B/op | server B/op | Floor ops/s |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| point | 1 | 28_238 | 17.4 | 360 | 690 | 969 | 53_930 |
| range | 1 | 6_757 | 69.6 | 524 | 3_039 | 5_426 | |
| insert | 1 | 31_171 | 19.5 | 295 | 634 | 2_939 | |
| update | 1 | 19_099 | 22.5 | 393 | 633 | 3_739 | |
| transfer | 1 | 19_981 | 23.6 | 410 | 930 | 4_390 | |
| point | 16 | 299_358 | 38.9 | 213 | 690 | 969 | 419_314 |
| range | 16 | 137_958 | 94.2 | 393 | 3_036 | 3_133 | |
| insert | 16 | 196_059 | 57.3 | 311 | 634 | 3_071 | |
| update | 16 | 138_316 | 65.5 | 688 | 634 | 3_928 | |
| transfer | 16 | 164_493 | 65.5 | 377 | 930 | 4_469 | |

The floor's echo: p50 13.8 µs at 1 thread, 666 B/op in the client and 746 B/op in the server (PureGate.Socket's
own allocations, which it keeps by design).

- **Point query against the floor:** p50 17.4 µs against 13.8 µs: the engine takes 0.2 µs, the protocol about 3.4 µs.
  At 16 threads the server reaches 71% of the floor's throughput.
- **Server allocations:** the server's own execute path allocates nothing (AllocationTests), but each request
  allocated 144 bytes more with PureGate.Socket's per-request cancellation token than with none: ZoneTree.Sql's
  async path linked the token to `Interrupt()` with a registration, and a fresh token source per request leaves
  nothing to reuse. The fix, in progress in ZoneTree.Sql: observe the caller's token at the interruption
  checkpoints, as the session's own interrupt is observed, instead of registering on it.
- **The write workloads** are faster through the server at 16 threads than at 1, while embedded they are flat:
  embedded commits contend on one process's commit path, and over the network that cost hides under the round trip.

</details>
