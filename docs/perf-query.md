# Server queries on Sakila, Northwind and Employees

**ZoneTree.Sql.Server had the lowest median latency in 52 of 52 query cases and
the highest throughput in 18 of 18 reader tests.** We compared ZoneTree.Sql.Server,
PostgreSQL and MySQL on one machine over loopback TCP using a .NET 11 Release
Native AOT client.

The client ran 26 queries as both prepared statements and ad hoc SQL. All three
engines returned matching results for all 191 inputs in both modes. ZoneTree.Sql.Server
also had the lowest 95th percentile latency in **52 of 52 cases**.

[SQL imports](perf-imports.md) · [Full results](#full-results) · [CPU and memory](#cpu-and-memory-under-sustained-load) · [Run the benchmarks](#run-the-benchmarks)

## From a lookup to a report

![Median latency for nine prepared lookups, joins and reports across the three databases.](images/server-queries.svg)

- **Sakila** — Looking up a film title by ID took ZoneTree.Sql.Server **6.89 µs**,
  PostgreSQL 16.25 µs and MySQL 20.11 µs. For the three-table rental count (S7),
  ZoneTree.Sql.Server took 53.87 µs, PostgreSQL 309.07 µs and MySQL 559.58 µs.
- **Northwind** — The four-table order lookup took **22.35 µs** in ZoneTree.Sql.Server,
  60.93 µs in PostgreSQL and 59.45 µs in MySQL.
- **Employees** — ZoneTree.Sql.Server found the highest salary for each of
  300_024 employees and returned every row to the client in **21.25 ms**.
  PostgreSQL took 213.50 ms and MySQL took 203.09 ms. ZoneTree.Sql.Server also
  returned all 17_497 current salaries above 100_000 in 10.51 ms, compared with
  25.21 ms for PostgreSQL and 175.42 ms for MySQL.

## Concurrent readers

With **20 readers**, ZoneTree.Sql.Server completed **1_377_316 employee lookups**,
959_791 film range queries and 554_846 four-table order lookups per second.

![Queries per second for 50 film IDs, a four-table order lookup and an employee lookup, with one to 20 TCP connections.](images/server-readers.svg)

Each reader uses a dedicated thread, one TCP connection and one prepared statement.
Readers cycle through 16 film ranges, 12 order IDs or 16 employee IDs. Each executes 5_000 queries
after warm-up. Throughput divides all completed queries by elapsed time from the
earliest reader start to the last finish.

<details>
<summary>Queries per second for each reader count</summary>

ZT means ZoneTree.Sql.Server and PG means PostgreSQL. S3 reads film IDs, N4 reads
order details and E1 reads an employee name. Bold marks the highest rate per group.

| Readers | S3 ZT | S3 PG | S3 MySQL | N4 ZT | N4 PG | N4 MySQL | E1 ZT | E1 PG | E1 MySQL |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | **110_154** | 45_526 | 36_238 | **42_761** | 15_154 | 14_827 | **150_316** | 63_500 | 81_121 |
| 2 | **180_457** | 77_488 | 50_678 | **73_182** | 21_529 | 21_276 | **294_645** | 106_770 | 151_293 |
| 4 | **335_835** | 153_711 | 71_974 | **142_571** | 41_651 | 28_882 | **497_618** | 200_982 | 177_920 |
| 8 | **473_954** | 311_558 | 55_817 | **196_010** | 112_732 | 43_709 | **707_786** | 408_968 | 389_879 |
| 16 | **843_246** | 462_508 | 53_342 | **389_715** | 183_111 | 48_327 | **1_172_908** | 586_180 | 550_200 |
| 20 | **959_791** | 478_581 | 52_852 | **554_846** | 209_009 | 49_278 | **1_377_316** | 616_635 | 536_133 |

The [reader CSV](../benchmarks/reference/servers/readers.csv) includes latency percentiles.

</details>

## Full results

The table counts how often each engine recorded the lowest latency across 26 queries.
These include 24 core queries and two variants, S1w and S3w, that fetch all film columns.

| Lowest latency | ZoneTree.Sql.Server | PostgreSQL | MySQL |
| --- | ---: | ---: | ---: |
| Prepared median | 26 | 0 | 0 |
| Ad hoc median | 26 | 0 | 0 |
| Prepared p95 | 26 | 0 | 0 |
| Ad hoc p95 | 26 | 0 | 0 |

The detailed tables show client latency in **microseconds**, including the time to read
every column of every row. Bold marks the lowest latency in each group of three.
ZT means ZoneTree.Sql.Server and PG means PostgreSQL.

<details>
<summary>Median latency in µs</summary>

| ID | Query | Prepared ZT | Prepared PG | Prepared MySQL | Ad hoc ZT | Ad hoc PG | Ad hoc MySQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | **6.89** | 16.25 | 20.11 | **6.89** | 30.89 | 13.50 |
| S1w | Film, all columns | **5.77** | 16.24 | 14.89 | **5.76** | 34.85 | 16.89 |
| S2 | Missing film | **4.62** | 13.69 | 10.73 | **4.64** | 27.39 | 12.34 |
| S3 | 50 film IDs | **7.16** | 20.07 | 24.89 | **7.17** | 38.37 | 26.89 |
| S3w | 50 films, all columns | **27.03** | 54.42 | 56.28 | **26.64** | 75.89 | 59.36 |
| S4 | Customer by last name | **5.19** | 17.54 | 14.94 | **5.26** | 33.30 | 17.23 |
| S5 | Rentals by customer | **8.49** | 26.21 | 32.41 | **8.48** | 44.61 | 35.33 |
| S6 | Latest 20 rentals | **6.55** | 22.23 | 16.13 | **6.84** | 41.08 | 16.29 |
| S7 | Rentals by film range | **53.87** | 309.07 | 559.58 | **52.74** | 483.57 | 554.93 |
| S8 | Payments by customer | **876.16** | 1_797.65 | 8_840.65 | **848.63** | 1_908.67 | 8_816.16 |
| N1 | Customer by text ID | **6.78** | 16.36 | 21.27 | **4.90** | 30.38 | 26.11 |
| N2 | Line by composite key | **4.71** | 14.89 | 12.41 | **4.74** | 31.36 | 14.24 |
| N3 | Lines for one order | **9.61** | 24.34 | 25.63 | **9.77** | 38.55 | 27.73 |
| N4 | Four-table order details | **22.35** | 60.93 | 59.45 | **22.17** | 123.22 | 65.62 |
| N5 | Orders in 2016 | **223.62** | 476.23 | 3_396.05 | **205.73** | 737.47 | 3_392.21 |
| N6 | Units by product | **4_687.41** | 15_314.53 | 83_303.65 | **5_229.98** | 15_359.02 | 83_379.65 |
| N7 | Gross amount by order | **7_703.57** | 33_942.29 | 63_551.36 | **7_645.31** | 34_049.77 | 63_635.44 |
| N8 | Top 10 customers | **11_686.28** | 47_989.53 | 184_598.52 | **11_796.31** | 48_918.46 | 184_204.14 |
| E1 | Employee by ID | **6.92** | 15.16 | 20.87 | **7.06** | 28.53 | 25.29 |
| E2 | Salary history | **6.65** | 17.37 | 18.41 | **6.77** | 31.53 | 20.98 |
| E3 | Latest salary | **5.33** | 15.09 | 15.51 | **5.29** | 32.92 | 18.15 |
| E4 | Average salary | **8_581.20** | 24_638.23 | 152_417.40 | **8_626.92** | 25_506.78 | 151_878.74 |
| E5 | Current pay over 100_000 | **10_511.28** | 25_208.88 | 175_420.50 | **10_469.10** | 25_327.94 | 175_595.36 |
| E6 | Peak pay per employee | **21_249.37** | 213_498.68 | 203_093.87 | **21_891.85** | 203_281.27 | 202_833.97 |
| E7 | Top 100 salaries | **9_045.19** | 46_754.54 | 231_761.78 | **9_158.73** | 49_492.57 | 232_568.08 |
| E8 | Mean pay by department | **24_472.81** | 57_095.16 | 609_630.96 | **24_326.92** | 55_763.17 | 610_656.62 |

</details>

<details>
<summary>95th percentile latency in µs</summary>

| ID | Query | Prepared ZT | Prepared PG | Prepared MySQL | Ad hoc ZT | Ad hoc PG | Ad hoc MySQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | **9.20** | 17.21 | 20.74 | **7.56** | 32.42 | 14.81 |
| S1w | Film, all columns | **6.24** | 18.99 | 15.74 | **6.17** | 35.85 | 17.82 |
| S2 | Missing film | **4.93** | 14.05 | 11.30 | **4.97** | 28.05 | 12.91 |
| S3 | 50 film IDs | **7.77** | 20.79 | 26.15 | **7.80** | 45.96 | 28.21 |
| S3w | 50 films, all columns | **33.03** | 57.62 | 59.84 | **41.38** | 87.27 | 270.34 |
| S4 | Customer by last name | **5.53** | 18.02 | 15.77 | **5.63** | 34.09 | 18.24 |
| S5 | Rentals by customer | **9.85** | 29.29 | 39.82 | **9.70** | 47.69 | 42.84 |
| S6 | Latest 20 rentals | **7.15** | 22.96 | 17.08 | **7.42** | 42.25 | 17.10 |
| S7 | Rentals by film range | **57.03** | 413.25 | 782.34 | **60.00** | 683.78 | 758.16 |
| S8 | Payments by customer | **1_106.46** | 1_933.55 | 8_935.66 | **1_092.28** | 2_006.58 | 8_928.15 |
| N1 | Customer by text ID | **8.33** | 17.03 | 23.82 | **5.37** | 31.66 | 27.98 |
| N2 | Line by composite key | **5.17** | 15.31 | 13.03 | **5.18** | 32.61 | 15.06 |
| N3 | Lines for one order | **11.35** | 28.18 | 30.33 | **11.36** | 42.38 | 32.38 |
| N4 | Four-table order details | **27.95** | 73.33 | 74.18 | **28.53** | 404.29 | 80.28 |
| N5 | Orders in 2016 | **593.72** | 790.81 | 3_482.05 | **632.25** | 929.29 | 3_464.28 |
| N6 | Units by product | **5_198.15** | 15_793.50 | 83_729.21 | **12_435.81** | 15_836.59 | 83_682.19 |
| N7 | Gross amount by order | **10_232.29** | 34_450.71 | 63_798.32 | **8_595.63** | 34_346.76 | 63_992.46 |
| N8 | Top 10 customers | **12_173.29** | 48_806.78 | 185_033.33 | **12_256.47** | 49_258.60 | 184_594.64 |
| E1 | Employee by ID | **9.31** | 16.02 | 23.05 | **7.67** | 30.52 | 27.69 |
| E2 | Salary history | **7.51** | 18.43 | 19.74 | **7.90** | 32.74 | 22.41 |
| E3 | Latest salary | **5.68** | 15.46 | 16.30 | **5.65** | 33.96 | 18.97 |
| E4 | Average salary | **8_968.16** | 25_164.29 | 264_815.23 | **8_744.88** | 26_108.82 | 152_439.07 |
| E5 | Current pay over 100_000 | **11_370.11** | 26_193.24 | 175_984.48 | **10_861.91** | 26_529.30 | 176_194.90 |
| E6 | Peak pay per employee | **21_895.32** | 222_812.38 | 203_897.40 | **34_255.91** | 204_775.72 | 203_802.22 |
| E7 | Top 100 salaries | **9_417.86** | 47_496.97 | 232_949.19 | **9_310.26** | 51_013.53 | 232_925.65 |
| E8 | Mean pay by department | **25_101.24** | 60_398.89 | 613_201.60 | **24_466.51** | 57_367.62 | 612_160.77 |

</details>

The [latency CSV](../benchmarks/reference/servers/warm.csv) includes execution counts.

## CPU and memory under sustained load

**The default loopback transport used less CPU time per completed query in all 12
workloads.** The median reduction across workloads was **73.5%** for the server and
client combined. Most of the savings came from letting the calling thread read the
reply and a dedicated server thread handle consecutive requests.

This separate experiment compared three configurations of ZoneTree.Sql.Server on
the same 20-core host. The client always made synchronous ADO.NET calls. The
configurations changed how the two ends of the connection waited for data.

| Transport | How it waits |
| --- | --- |
| Async reader | A background reader receives frames and signals the waiting caller. |
| Synchronous | During bursts of calls, the caller reads its own replies. Both ends can sleep in the kernel while waiting for data. |
| Adaptive (default) | The same synchronous path can briefly poll for data before sleeping. This applies to plain loopback TCP. |

![Combined CPU time per query for three ZoneTree.Sql.Server transports at 1, 4, 8 and 20 readers. Both synchronous configurations used less CPU per query than the async reader in every workload.](images/server-cpu.svg)

The table shows the median percentage change from the async reader. Each of the
12 query and reader-count combinations has equal weight. For CPU and latency,
a negative value means less time.

| Transport | Queries/s | Median latency | p95 latency | Server CPU/query | Client CPU/query | Combined CPU/query |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Synchronous | +177.3% | −52.0% | −80.7% | −70.3% | −79.0% | −75.5% |
| Adaptive | +232.6% | −66.3% | −80.8% | −70.0% | −77.1% | −73.5% |

### When polling helps

With **1 or 4 readers**, adding adaptive polling to synchronous reads increased
throughput by 56.2% and reduced median latency by 36.2%, at a cost of 14.8% more CPU
per query. Those are medians across six comparisons. The largest CPU trade-off was
the four-table Northwind lookup with four readers. Polling improved throughput by
22.4% while increasing CPU per query by 51.4%.

Each end can poll for up to 40 µs per wait. It stops after two consecutive misses
in a burst or when more than five connections in that process are handling bursts
on this host. At **8 or 20 readers**, the two processes together made fewer than
0.17 polling attempts per 100 queries in every case.

### Resource use at 20 readers

Readers submitted another query as soon as the previous one finished. The default
transport used **18.5 to 19.4 cores** across both processes, up from 12.4 to 12.7
with the async reader. It completed **3.49× to 5.85× as many queries per second**.

| Query | Async CPU µs/query | Adaptive CPU µs/query | Async PSS MiB | Adaptive PSS MiB |
| --- | ---: | ---: | ---: | ---: |
| E1 · Employee by ID | 37.69 | 9.82 | 160.6 | 164.4 |
| S3 · 50 film IDs | 48.20 | 13.65 | 98.8 | 115.3 |
| N4 · Order details | 75.28 | 32.35 | 207.2 | 280.2 |

Managed bytes allocated per query differed by less than 16.86% between adaptive
and async across all 12 workloads. The table shows the combined proportional
set size (PSS) at the end of each run. PSS divides shared resident pages among
the processes using them. These snapshots depend on when the garbage collector
last ran and exclude file cache outside the processes.

With connections left open after load, the default transport averaged **0.24 ms
of server CPU and 0.45 ms of client CPU per idle second** across the 12 cases.

<details>
<summary>How we measured the three transports</summary>

We used a single instrumented pair of .NET 11 Release Native AOT binaries with
server GC and default query parallelism. We changed the transport mode at startup.
Each case used fresh processes and a compacted database. We rotated the mode order
and ran each combination once. Small differences can change between runs.

The three queries used the same prepared statements and inputs as the reader
tests above, with 1, 4, 8 and 20 readers. After a 300 ms warm-up, all readers ran
to a common two-second deadline. We then measured one idle second with connections
open. These fixed-duration runs are separate from the 5_000 queries per reader
in the cross-engine comparison.

We divided Linux process CPU time by completed queries, took managed allocation
counters at both ends of the timed interval, and recorded PSS and peak resident
memory per process. Latency histogram bins were 0.05 µs wide.

The [transport CSV](../benchmarks/reference/servers/transport.csv) contains all
36 measurements. The `async`, `blocking` and `adaptive` labels correspond to the
three configurations above. The standard runner below measures the default
transport. The switches and counters used to isolate the alternatives were
specific to this experiment.

</details>

## Run the benchmarks

From the repository root with the [import prerequisites](perf-imports.md#run-the-benchmarks)
installed, run

```bash
python3 scripts/bench-server.py --phase queries
```

The runner builds the local server, CLI and comparison client in .NET 11 Release
Native AOT. It imports any missing databases, then prepares and verifies them before timing.
Results go to `.tmp/server-bench/results`. To run only validation or regenerate the charts
from existing measurements, use the corresponding command.

```bash
python3 scripts/bench-server.py --phase check
python3 scripts/bench-server.py --phase charts
```

For one database, append `--sample northwind`. To focus on one provider, append
`--engine zonetree`, `--engine postgres` or `--engine mysql`. Focused query results go to
`.tmp/server-bench/focused`. A single-engine run checks prepared against ad hoc results.
Cross-engine validation needs all three providers.

Rebuild the comparison, README and CPU charts from the checked-in CSVs without running the servers.

```bash
python3 scripts/server_charts.py benchmarks/reference/servers docs/images
python3 scripts/readme_charts.py
```

## What the client measures

- The [shared .NET client](../benchmarks/ZoneTree.Sql.Server.Compare/Program.cs) uses the
  ADO.NET providers ZoneTree.Sql.Client, Npgsql and MySqlConnector over TCP loopback
  without TLS. The client uses synchronous reads with the default .NET socket settings.
  ZoneTree.Sql.Server and its client can briefly poll for data during bursts of short
  local requests. This can reduce latency at the cost of extra CPU time.
  Connection setup stays outside the timers. The [host and server settings](perf-imports.md#run-the-benchmarks)
  match the import test.
- Each database uses the same [rows and indexes](perf-imports.md#what-we-loaded).
  ZoneTree.Sql.Server runs `VACUUM`, `ANALYZE` and a full checkpoint, PostgreSQL runs
  `VACUUM ANALYZE` and `CHECKPOINT`, and MySQL runs `OPTIMIZE TABLE` and `ANALYZE TABLE`.
  We restart each server before timing.
- We measured each engine in a separate pass on the same host with the same client
  workload. Small differences can vary between runs, especially at p95.
- The [SQL and inputs](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/benchmarks/ZoneTree.Sql.Query/Queries.cs)
  come directly from the embedded suite. The client adjusts parameter markers, double precision
  casts and identifier quoting. MySQL uses `div_precision_increment=10` so integer averages
  retain enough decimal places for validation.
- Before timing, the client hashes every result, preserving order for `ORDER BY` and sorting
  other rows. It normalizes dates and rounds numbers to six decimal places. Row counts and
  SHA-256 digests must match for each input in both modes and across engines.
- **Prepared** reuses a command and binds fresh parameters. **Ad hoc** creates a command
  from pre-rendered literal SQL each time. Normal provider and server caches stay enabled.
  Each case warms every input before timing up to 4_096 executions. The largest reports run
  21 times. The client reads every field using `GetValue`. Hashing stays outside the timers.
