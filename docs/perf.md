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

The next quiet run replaces these numbers as the baseline.
