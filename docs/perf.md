# ZoneTree.Sql.Server performance

Measurements of the server against its floor (PureGate.Socket's round trip) and against embedded ZoneTree.Sql,
and the reasons behind design choices that came from them. [plan.md](plan.md) has the targets.

## How to run

The harness is one executable, `ztsql-bench` (benchmarks/ZoneTree.Sql.Server.Benchmarks), published with Native
AOT, in Release, on .NET 11:

```bash
dotnet publish benchmarks/ZoneTree.Sql.Server.Benchmarks -c Release -r linux-x64 -o publish
./publish/ztsql-bench run --workloads point,range,insert,update,transfer --threads 1,16 \
    --seconds 5 --warmup 2 --rows 100000 --transport tcp --out report.md
```

Each case runs in fresh processes: a server process with the data, a client process that drives it, an embedded
process doing the same work on its own copy of the data, and the floor: PureGate.Socket echoing a point query's
request and response sizes (24 and 96 bytes) through the same codec. Clients and servers are separate processes
on one machine, over loopback TCP (`--transport tcp`) or a Unix socket (`--transport unix --socket <path>`).

Every case reports operations and rows per second, latency percentiles (a log-linear histogram, within about 6%),
and bytes allocated per operation in the client process and in the server process, read at the edges of the
measured phase.

| Workload | Operation |
| --- | --- |
| `point` | `SELECT name, score, created FROM bench WHERE id = ?1`, a random id |
| `range` | `SELECT id, name FROM bench WHERE k >= ?1 ORDER BY k LIMIT 50` |
| `insert` | Autocommit `INSERT` of one row |
| `update` | Autocommit `UPDATE` of one row by primary key |
| `transfer` | Two `UPDATE`s as an atomic batch (one round trip), retried by the server on conflict; embedded, `session.Execute(tx => ...)` |
| `bulk` | `BEGIN`, 1,000 `INSERT`s, `COMMIT` in one batch |
| `scan` | Every row of the table, streamed |

## 2026-12-12: batches from the engine's chunks (Z8)

The server stages a batch by copying the columns of the engine's current chunk (ZoneTree.Sql's
`ZoneTreeSqlStatement.GetChunkColumn` and `Advance`) where it called `GetValue` for each value. Each run as the
baseline's, pinned to CPUs 0 to 3 (`taskset -c 0-3`), Unix socket, one thread, three times each: before is d40c0f5
on ZoneTree.Sql 7512ae2, after is this change.

| Run | scan rows/s | scan p50 ms | range ops/s | range p50 µs | range p99 µs | point ops/s | point p50 µs | point p99 µs | server B/op: scan, range, point |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| before 1 | 5,239,911 | 18.9 | 25,694 | 32.8 | 118.8 | 76,512 | 10.8 | 94.2 | 936,241, 2,990, 825 |
| before 2 | 5,219,900 | 18.9 | 25,881 | 32.8 | 118.8 | 76,112 | 10.8 | 90.1 | 940,186, 2,990, 825 |
| before 3 | 5,159,921 | 18.9 | 25,536 | 32.8 | 118.8 | 76,441 | 10.8 | 94.2 | 940,091, 2,990, 825 |
| after 1 | 12,019,822 | 8.1 | 24,951 | 32.8 | 114.7 | 75,758 | 10.8 | 81.9 | 936,701, 2,996, 825 |
| after 2 | 12,119,701 | 8.1 | 27,996 | 30.7 | 106.5 | 72,878 | 10.8 | 94.2 | 938,316, 2,991, 825 |
| after 3 | 12,479,652 | 7.9 | 27,912 | 30.7 | 110.6 | 77,080 | 10.8 | 81.9 | 936,380, 2,991, 825 |

Point and range alone, the two builds taking turns:

| Run | point ops/s | point p99 µs | range ops/s | range p50 µs | range p99 µs |
| --- | ---: | ---: | ---: | ---: | ---: |
| before 4 | 78,452 | 77.8 | 25,633 | 32.8 | 114.7 |
| after 4 | 75,692 | 90.1 | 27,670 | 30.7 | 114.7 |
| before 5 | 76,735 | 94.2 | 25,866 | 32.8 | 118.8 |
| after 5 | 79,464 | 65.5 | 27,827 | 30.7 | 114.7 |
| before 6 | 77,099 | 90.1 | 25,750 | 32.8 | 118.8 |
| after 6 | 75,921 | 94.2 | 28,014 | 30.7 | 110.6 |

- **Scan:** 12.0 to 12.5 million rows per second, from 5.2: 2.3 to 2.4 times, 0.46 to 0.50 of the embedded
  engine's (0.20 before); a scan of 100,000 rows takes 8 ms at the median, from 19.
- **Range** (50 rows): 27,670 to 28,014 ops/s in five runs of six, from 25,536 to 25,881, and p50 30.7 µs from 32.8.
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

## 2026-12-12: the baseline

The first quiet run: nothing else ran on the machine. Intel Core Ultra 7 265KF (20 cores), Ubuntu 26.10, .NET
11.0.0, Native AOT, 100,000 rows, 5 s measured after 2 s; ZoneTree.Sql with the review and fuzzing fixes, and
PureGate.Socket eb44062. `remote/embedded` is the server's ops/s over the embedded engine's; the echo row is the
floor. The bulk and scan rows at 16 threads ran 4 threads, as the harness caps them.

Loopback TCP:

| Workload | Threads | Engine | ops/s | rows/s | p50 µs | p99 µs | p99.9 µs | client B/op | server B/op | remote/embedded |
| --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| echo | 1 | floor | 60,787 | 60,787 | 13.3 | 139.3 | 278.5 | 666 | 746 |  |
| point | 1 | embedded | 2,604,046 | 2,604,046 | 0.2 | 0.7 | 1.2 | 44 |  |  |
| point | 1 | server | 28,577 | 28,577 | 17.4 | 393.2 | 589.8 | 690 | 825 | 0.01 |
| range | 1 | embedded | 71,742 | 3,586,148 | 13.3 | 20.5 | 26.6 | 2251 |  |  |
| range | 1 | server | 5,067 | 253,291 | 155.6 | 524.3 | 688.1 | 3039 | 4898 | 0.07 |
| insert | 1 | embedded | 639,459 | 639,459 | 0.9 | 4.1 | 8.7 | 2517 |  |  |
| insert | 1 | server | 23,232 | 23,232 | 19.5 | 426.0 | 589.8 | 634 | 2770 | 0.04 |
| update | 1 | embedded | 384,506 | 384,506 | 2.0 | 4.4 | 7.2 | 2820 |  |  |
| update | 1 | server | 18,157 | 18,157 | 22.5 | 360.4 | 458.8 | 634 | 3600 | 0.05 |
| transfer | 1 | embedded | 298,233 | 596,466 | 2.6 | 5.6 | 10.2 | 3692 |  |  |
| transfer | 1 | server | 23,508 | 47,017 | 24.6 | 294.9 | 458.8 | 930 | 4475 | 0.08 |
| bulk | 1 | embedded | 1,929 | 1,929,041 | 426.0 | 655.4 | 26214.4 | 638310 |  |  |
| bulk | 1 | server | 1,030 | 1,030,150 | 852.0 | 1310.7 | 31457.3 | 6974 | 928730 | 0.53 |
| scan | 1 | embedded | 256 | 25,558,458 | 3801.1 | 4194.3 | 4718.6 | 83 |  |  |
| scan | 1 | server | 54 | 5,419,904 | 17825.8 | 22020.1 | 22020.1 | 7244928 | 928675 | 0.21 |
| echo | 16 | floor | 352,849 | 352,849 | 32.8 | 204.8 | 344.1 | 665 | 746 |  |
| point | 16 | embedded | 19,572,603 | 19,572,603 | 0.5 | 1.2 | 1.8 | 44 |  |  |
| point | 16 | server | 276,200 | 276,200 | 41.0 | 204.8 | 442.4 | 690 | 813 | 0.01 |
| range | 16 | embedded | 704,145 | 35,198,694 | 19.5 | 30.7 | 38.9 | 2270 |  |  |
| range | 16 | server | 132,461 | 6,621,380 | 98.3 | 376.8 | 589.8 | 3035 | 3001 | 0.19 |
| insert | 16 | embedded | 459,811 | 459,811 | 4.1 | 786.4 | 1572.9 | 2598 |  |  |
| insert | 16 | server | 187,733 | 187,733 | 59.4 | 327.7 | 557.1 | 634 | 3045 | 0.41 |
| update | 16 | embedded | 349,190 | 349,190 | 5.9 | 852.0 | 1507.3 | 2928 |  |  |
| update | 16 | server | 182,040 | 182,040 | 61.4 | 327.7 | 557.1 | 634 | 3700 | 0.52 |
| transfer | 16 | embedded | 268,517 | 537,034 | 7.4 | 1245.2 | 3014.7 | 3782 |  |  |
| transfer | 16 | server | 174,012 | 348,023 | 63.5 | 344.1 | 753.7 | 929 | 4446 | 0.65 |
| bulk | 4 | embedded | 2,173 | 2,172,625 | 1507.3 | 2228.2 | 79691.8 | 695202 |  |  |
| bulk | 4 | server | 2,121 | 2,120,516 | 1572.9 | 2359.3 | 67108.9 | 6949 | 748113 | 0.98 |
| scan | 4 | embedded | 965 | 96,494,606 | 4063.2 | 4194.3 | 4980.7 | 84 |  |  |
| scan | 4 | server | 196 | 19,599,728 | 19922.9 | 26214.4 | 29360.1 | 7244642 | 931624 | 0.20 |

Unix socket:

| Workload | Threads | Engine | ops/s | rows/s | p50 µs | p99 µs | p99.9 µs | client B/op | server B/op | remote/embedded |
| --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| echo | 1 | floor | 82,240 | 82,240 | 11.3 | 20.5 | 127.0 | 666 | 746 |  |
| point | 1 | embedded | 2,665,015 | 2,665,015 | 0.2 | 0.7 | 1.1 | 44 |  |  |
| point | 1 | server | 61,748 | 61,748 | 14.8 | 22.5 | 213.0 | 690 | 825 | 0.02 |
| range | 1 | embedded | 69,490 | 3,473,521 | 13.8 | 22.5 | 26.6 | 2250 |  |  |
| range | 1 | server | 9,534 | 476,578 | 51.2 | 442.4 | 557.1 | 3039 | 3901 | 0.14 |
| insert | 1 | embedded | 630,069 | 630,069 | 0.9 | 4.0 | 8.2 | 2514 |  |  |
| insert | 1 | server | 42,768 | 42,768 | 17.4 | 204.8 | 442.4 | 634 | 2781 | 0.07 |
| update | 1 | embedded | 386,104 | 386,104 | 2.0 | 4.4 | 7.7 | 2830 |  |  |
| update | 1 | server | 37,620 | 37,620 | 18.4 | 229.4 | 475.1 | 634 | 3588 | 0.10 |
| transfer | 1 | embedded | 303,527 | 607,055 | 2.6 | 5.4 | 9.2 | 3687 |  |  |
| transfer | 1 | server | 37,428 | 74,855 | 20.5 | 213.0 | 426.0 | 930 | 4396 | 0.12 |
| bulk | 1 | embedded | 1,913 | 1,912,864 | 426.0 | 622.6 | 29360.1 | 634880 |  |  |
| bulk | 1 | server | 991 | 991,143 | 884.7 | 1310.7 | 35651.6 | 6950 | 933116 | 0.52 |
| scan | 1 | embedded | 256 | 25,558,512 | 3801.1 | 4063.2 | 5505.0 | 83 |  |  |
| scan | 1 | server | 41 | 4,139,861 | 24117.2 | 28311.6 | 29360.1 | 7230357 | 944761 | 0.16 |
| echo | 16 | floor | 614,644 | 614,644 | 18.4 | 163.8 | 311.3 | 665 | 745 |  |
| point | 16 | embedded | 19,022,553 | 19,022,553 | 0.5 | 1.2 | 1.8 | 44 |  |  |
| point | 16 | server | 494,027 | 494,027 | 18.4 | 172.0 | 442.4 | 689 | 791 | 0.03 |
| range | 16 | embedded | 701,271 | 35,054,975 | 19.5 | 31.7 | 36.9 | 2272 |  |  |
| range | 16 | server | 155,488 | 7,772,416 | 86.0 | 344.1 | 589.8 | 3035 | 2992 | 0.22 |
| insert | 16 | embedded | 448,609 | 448,609 | 4.0 | 884.7 | 1703.9 | 2668 |  |  |
| insert | 16 | server | 211,039 | 211,039 | 41.0 | 393.2 | 852.0 | 633 | 3177 | 0.47 |
| update | 16 | embedded | 363,043 | 363,043 | 6.1 | 983.0 | 1507.3 | 2923 |  |  |
| update | 16 | server | 200,439 | 200,439 | 38.9 | 442.4 | 1048.6 | 634 | 3689 | 0.55 |
| transfer | 16 | embedded | 291,581 | 583,162 | 7.4 | 950.3 | 3538.9 | 3808 |  |  |
| transfer | 16 | server | 190,779 | 381,559 | 49.2 | 426.0 | 1179.6 | 930 | 4515 | 0.65 |
| bulk | 4 | embedded | 2,142 | 2,141,849 | 1572.9 | 2228.2 | 83886.1 | 698776 |  |  |
| bulk | 4 | server | 2,145 | 2,144,526 | 1572.9 | 2359.3 | 75497.5 | 6952 | 747852 | 1.00 |
| scan | 4 | embedded | 952 | 95,173,418 | 4063.2 | 4718.6 | 5242.9 | 84 |  |  |
| scan | 4 | server | 196 | 19,631,084 | 19922.9 | 26214.4 | 28311.6 | 7223246 | 932486 | 0.21 |

- **Point query, Unix socket:** 61,748 ops/s at one thread, 75% of the floor's 82,240, p50 14.8 µs against 11.3 µs
  and p99 22.5 µs against 20.5 µs: the server adds about 3.5 µs, and its tail is the floor's.
- **Point query, TCP:** 28,577 ops/s, 47% of the floor's 60,787, while p50 is 17.4 µs against 13.3 µs: the mean is
  35 µs, so a tail (p99 393 µs against the floor's 139 µs) costs the throughput. Over TCP each asynchronous
  completion of .NET's socket costs a thread pool hop, where PureGate.Socket's Unix socket path completes in place;
  the server's and the client's paths have more such hops than the echo. This is the first thing to profile.
- **Range** (50 rows of about 30 bytes, one response): p50 51 µs over the Unix socket, of which the query is 14 µs
  embedded, and 156 µs over TCP: the same cause as the point query's tail, on a larger response.
- **Scan:** 0.21 (TCP) and 0.16 (Unix) of the embedded engine's rows per second, and 72 bytes allocated per row in the
  client: encoding and decoding by value, which reading a chunk's columns at once (Z8) addresses.
- **Writes** at 16 threads reach 0.41 to 0.65 of embedded, and bulk at 4 threads 0.98.

### Notes from the runs that followed

- **The CPU is hybrid:** CPUs 0 to 7 are performance cores (5.4 to 5.5 GHz), 8 to 19 efficiency cores (4.6
  GHz). Unpinned, where the scheduler puts the client's and the server's threads decides much of a one-thread
  run: the point query over TCP measured 28,577 ops/s with p99 393 µs unpinned, and 56,594 to 64,821 ops/s with
  p99 47 to 59 µs pinned to the performance cores (`taskset -c 0-7`, which the harness's processes inherit), with
  the floor at 72,265 to 72,860. Pin the harness for comparisons.
- **Inline socket completions** (`DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=1`, pinned): the point query over
  TCP runs 75,160 to 75,393 ops/s, p50 12.3 µs and p99 16.4 to 17.4 µs, 87% of the floor's 85,046 to 86,817. .NET
  completes a TCP socket's operations on the thread pool by default; inline, PureGate.Socket's read loop runs on
  the socket engine's thread, which costs one hop less per message each way. ztsqld could set it
  (`System.Net.Sockets.InlineCompletions` in its runtime configuration): PureGate.Socket's read loop only parses
  frames and queues them, and handlers run on its workers. To decide with a profiler's evidence.
- **Range's tail is the CPU's deep idle states, not the server.** In one process, client and server together
  (a probe published with Native AOT on .NET 11, after Z8), range runs at 28,472 to 31,194 ops/s with p99 42.6 to
  51.0 µs, and the server's slow-statement log counts 15 to 18 requests over 150 µs in 114,000 to 125,000. In separate processes pinned to the eight performance cores, runs flip between
  that and p99 500 to 600 µs at 4,000 to 14,000 ops/s; on four cores they stay good (18,000 to 24,000 ops/s, p99
  106 to 123 µs). The cores' C-states: C1 wakes in 1 µs, C2_ACPI in 127 µs, C3_ACPI in 1,048 µs, under the menu
  governor. A run enters C3 36,000 to 61,000 times on CPUs 0 to 7, the fewest in the best run: with two threads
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
tails. Intel Core Ultra 7 265KF (20 cores), Ubuntu 26.10, .NET 11.0.0, Native AOT, loopback TCP, 100,000 rows, 3 s
measured after 1 s.

| Workload | Threads | ops/s | p50 µs | p99 µs | client B/op | server B/op | Floor ops/s |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| point | 1 | 28,238 | 17.4 | 360 | 690 | 969 | 53,930 |
| range | 1 | 6,757 | 69.6 | 524 | 3,039 | 5,426 | |
| insert | 1 | 31,171 | 19.5 | 295 | 634 | 2,939 | |
| update | 1 | 19,099 | 22.5 | 393 | 633 | 3,739 | |
| transfer | 1 | 19,981 | 23.6 | 410 | 930 | 4,390 | |
| point | 16 | 299,358 | 38.9 | 213 | 690 | 969 | 419,314 |
| range | 16 | 137,958 | 94.2 | 393 | 3,036 | 3,133 | |
| insert | 16 | 196,059 | 57.3 | 311 | 634 | 3,071 | |
| update | 16 | 138,316 | 65.5 | 688 | 634 | 3,928 | |
| transfer | 16 | 164,493 | 65.5 | 377 | 930 | 4,469 | |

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

The 2026-12-12 baseline above replaces these numbers.
