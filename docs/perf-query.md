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

- **Sakila** — Looking up a film title by ID took ZoneTree.Sql.Server **6.76 µs**,
  PostgreSQL 11.38 µs and MySQL 20.29 µs. For the three-table rental count (S7),
  ZoneTree.Sql.Server took 58.55 µs, PostgreSQL 495.75 µs and MySQL 543.95 µs.
- **Northwind** — The four-table order lookup took **22.23 µs** in ZoneTree.Sql.Server,
  56.80 µs in PostgreSQL and 60.57 µs in MySQL.
- **Employees** — ZoneTree.Sql.Server found the highest salary for each of
  300_024 employees and returned every row to the client in **21.67 ms**.
  PostgreSQL took 202.12 ms and MySQL took 202.94 ms. ZoneTree.Sql.Server also
  returned all 17_497 current salaries above 100_000 in 10.83 ms, compared with
  24.32 ms for PostgreSQL and 174.07 ms for MySQL.

## Concurrent readers

With **20 readers**, ZoneTree.Sql.Server completed **1_242_971 employee lookups**,
1_062_102 film range queries and 528_125 four-table order lookups per second.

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
| 1 | **85_249** | 44_128 | 24_690 | **38_527** | 15_671 | 15_037 | **155_611** | 60_234 | 45_314 |
| 2 | **173_155** | 85_620 | 46_944 | **65_919** | 29_803 | 21_523 | **273_331** | 122_053 | 88_844 |
| 4 | **315_036** | 151_564 | 65_220 | **132_485** | 39_184 | 29_702 | **507_273** | 207_666 | 175_544 |
| 8 | **528_758** | 313_255 | 53_294 | **247_154** | 108_233 | 48_682 | **715_020** | 412_093 | 336_655 |
| 16 | **782_316** | 462_481 | 51_455 | **364_675** | 188_353 | 50_182 | **1_187_455** | 581_881 | 575_397 |
| 20 | **1_062_102** | 482_190 | 51_957 | **528_125** | 207_118 | 50_466 | **1_242_971** | 611_357 | 552_997 |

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
| S1 | Film title by ID | **6.76** | 11.38 | 20.29 | **5.53** | 17.27 | 13.52 |
| S1w | Film, all columns | **6.46** | 12.37 | 15.08 | **6.29** | 22.06 | 17.20 |
| S2 | Missing film | **5.23** | 10.41 | 10.99 | **5.24** | 16.45 | 12.69 |
| S3 | 50 film IDs | **7.66** | 16.07 | 25.32 | **7.78** | 24.47 | 27.61 |
| S3w | 50 films, all columns | **27.79** | 43.50 | 57.73 | **27.21** | 242.07 | 61.18 |
| S4 | Customer by last name | **5.73** | 11.16 | 15.55 | **5.82** | 18.34 | 17.81 |
| S5 | Rentals by customer | **8.98** | 18.31 | 32.13 | **8.96** | 27.54 | 35.37 |
| S6 | Latest 20 rentals | **7.02** | 16.40 | 15.80 | **7.18** | 25.91 | 15.85 |
| S7 | Rentals by film range | **58.55** | 495.75 | 543.95 | **58.83** | 705.10 | 531.97 |
| S8 | Payments by customer | **768.46** | 1_927.12 | 8_832.32 | **818.94** | 2_039.76 | 8_807.62 |
| N1 | Customer by text ID | **8.83** | 12.96 | 21.07 | **7.59** | 18.94 | 25.79 |
| N2 | Line by composite key | **5.58** | 11.68 | 12.42 | **5.51** | 19.11 | 14.70 |
| N3 | Lines for one order | **9.87** | 19.80 | 25.99 | **9.78** | 26.36 | 28.29 |
| N4 | Four-table order details | **22.23** | 56.80 | 60.57 | **22.87** | 121.09 | 67.52 |
| N5 | Orders in 2016 | **252.44** | 471.57 | 3_387.51 | **201.48** | 486.09 | 3_380.26 |
| N6 | Units by product | **4_759.54** | 15_519.44 | 82_925.98 | **4_609.23** | 15_691.85 | 82_922.24 |
| N7 | Gross amount by order | **8_142.45** | 33_724.72 | 63_256.04 | **7_746.83** | 33_814.51 | 63_187.72 |
| N8 | Top 10 customers | **12_534.91** | 49_058.01 | 183_387.96 | **12_374.11** | 49_285.48 | 183_228.48 |
| E1 | Employee by ID | **7.48** | 15.68 | 12.03 | **7.67** | 28.38 | 13.99 |
| E2 | Salary history | **6.95** | 17.34 | 18.25 | **7.00** | 32.03 | 20.94 |
| E3 | Latest salary | **5.65** | 14.46 | 15.58 | **5.63** | 33.10 | 18.10 |
| E4 | Average salary | **8_573.94** | 24_037.76 | 153_280.84 | **8_549.84** | 24_774.10 | 152_851.97 |
| E5 | Current pay over 100_000 | **10_830.23** | 24_318.36 | 174_066.48 | **10_764.47** | 24_811.55 | 174_275.52 |
| E6 | Peak pay per employee | **21_668.17** | 202_117.71 | 202_936.76 | **21_633.67** | 196_153.85 | 202_218.11 |
| E7 | Top 100 salaries | **9_489.67** | 47_075.87 | 232_405.17 | **9_452.12** | 49_187.32 | 232_005.44 |
| E8 | Mean pay by department | **24_648.92** | 56_346.73 | 605_189.58 | **24_718.38** | 55_805.39 | 604_841.89 |

</details>

<details>
<summary>95th percentile latency in µs</summary>

| ID | Query | Prepared ZT | Prepared PG | Prepared MySQL | Ad hoc ZT | Ad hoc PG | Ad hoc MySQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | **8.72** | 15.03 | 20.92 | **6.17** | 18.18 | 14.62 |
| S1w | Film, all columns | **7.12** | 13.01 | 15.98 | **6.92** | 23.01 | 17.91 |
| S2 | Missing film | **5.65** | 10.80 | 11.55 | **5.77** | 17.41 | 13.38 |
| S3 | 50 film IDs | **8.38** | 16.96 | 26.41 | **8.51** | 31.30 | 28.69 |
| S3w | 50 films, all columns | **32.38** | 45.53 | 60.40 | **40.96** | 474.89 | 63.36 |
| S4 | Customer by last name | **6.29** | 11.59 | 16.22 | **6.34** | 19.00 | 18.42 |
| S5 | Rentals by customer | **10.33** | 20.75 | 39.51 | **10.13** | 29.98 | 42.52 |
| S6 | Latest 20 rentals | **7.59** | 17.22 | 16.79 | **7.82** | 187.12 | 16.68 |
| S7 | Rentals by film range | **61.33** | 665.28 | 689.63 | **67.67** | 859.81 | 777.26 |
| S8 | Payments by customer | **1_051.71** | 2_044.63 | 8_920.49 | **1_031.53** | 2_237.20 | 8_919.41 |
| N1 | Customer by text ID | **11.32** | 13.81 | 23.63 | **8.44** | 19.78 | 27.37 |
| N2 | Line by composite key | **7.17** | 12.29 | 13.24 | **6.18** | 19.84 | 15.51 |
| N3 | Lines for one order | **11.55** | 23.02 | 31.13 | **11.54** | 90.28 | 32.96 |
| N4 | Four-table order details | **28.76** | 357.96 | 76.01 | **28.64** | 421.56 | 82.71 |
| N5 | Orders in 2016 | **500.87** | 642.52 | 3_489.00 | **483.31** | 745.50 | 3_468.31 |
| N6 | Units by product | **5_475.13** | 15_950.60 | 83_332.93 | **5_317.74** | 15_950.71 | 83_186.32 |
| N7 | Gross amount by order | **9_164.97** | 35_234.99 | 63_446.36 | **8_314.01** | 34_017.49 | 63_497.72 |
| N8 | Top 10 customers | **12_756.81** | 49_706.43 | 183_885.11 | **12_622.19** | 49_762.14 | 184_121.88 |
| E1 | Employee by ID | **10.23** | 16.97 | 21.42 | **9.35** | 29.54 | 15.37 |
| E2 | Salary history | **7.87** | 18.52 | 19.51 | **7.80** | 33.28 | 22.36 |
| E3 | Latest salary | **6.18** | 14.85 | 16.27 | **6.36** | 35.16 | 18.90 |
| E4 | Average salary | **9_053.80** | 24_465.87 | 247_187.71 | **8_872.03** | 25_120.31 | 153_367.61 |
| E5 | Current pay over 100_000 | **12_571.40** | 24_782.44 | 175_686.60 | **11_337.86** | 25_214.92 | 176_898.34 |
| E6 | Peak pay per employee | **35_050.65** | 205_072.53 | 204_435.21 | **39_245.78** | 199_689.60 | 202_739.32 |
| E7 | Top 100 salaries | **10_319.76** | 47_579.93 | 232_864.67 | **9_810.59** | 50_240.85 | 232_514.89 |
| E8 | Mean pay by department | **25_708.66** | 58_399.48 | 606_496.80 | **25_282.15** | 56_990.17 | 608_192.65 |

</details>

The [latency CSV](../benchmarks/reference/servers/warm.csv) includes execution counts.

## CPU and memory under sustained load

**The default loopback transport used less CPU time per completed query in all 12
workloads.** The median reduction across workloads was **48.7%** for the server and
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
| Synchronous | +129.5% | −31.6% | −69.9% | −50.2% | −50.9% | −48.7% |
| Adaptive | +130.7% | −48.3% | −69.5% | −49.5% | −50.1% | −48.7% |

### When polling helps

With **1 or 4 readers**, adding adaptive polling to synchronous reads increased
throughput by 10.1% and reduced median latency by 23.3%, at a cost of 3.5% more CPU
per query. Those are medians across six comparisons. The largest CPU trade-off was
the four-table Northwind lookup with four readers. Polling improved throughput by
5.0% while increasing CPU per query by 17.3%.

Each end can poll for up to 40 µs per wait. It stops after two consecutive misses
in a burst or when more than five connections in that process are handling bursts
on this host. At **8 or 20 readers**, the two processes together made fewer than
0.04 polling attempts per 100 queries in every case.

### Resource use at 20 readers

Readers submitted another query as soon as the previous one finished. The default
transport used **17.6 to 19.0 cores** across both processes, up from 12.4 to 12.5
with the async reader. It completed **2.87× to 4.21× as many queries per second**.

| Query | Async CPU µs/query | Adaptive CPU µs/query | Async PSS MiB | Adaptive PSS MiB |
| --- | ---: | ---: | ---: | ---: |
| E1 · Employee by ID | 45.33 | 16.05 | 157.4 | 208.0 |
| S3 · 50 film IDs | 52.68 | 21.34 | 103.8 | 119.9 |
| N4 · Order details | 81.89 | 43.54 | 213.2 | 236.1 |

Managed bytes allocated per query differed by less than 0.11% between adaptive
and async across all 12 workloads. The table shows the combined proportional
set size (PSS) at the end of each run. PSS divides shared resident pages among
the processes using them. These snapshots depend on when the garbage collector
last ran and exclude file cache outside the processes.

With connections left open after load, the default transport averaged **0.23 ms
of server CPU and 0.50 ms of client CPU per idle second** across the 12 cases.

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
