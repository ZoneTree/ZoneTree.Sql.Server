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

- **Sakila** — Looking up a film title by ID took ZoneTree.Sql.Server **5.68 µs**,
  PostgreSQL 16.20 µs and MySQL 20.68 µs. For the three-table rental count (S7),
  ZoneTree.Sql.Server took 55.00 µs, PostgreSQL 361.69 µs and MySQL 567.58 µs.
- **Northwind** — The four-table order lookup took **24.11 µs** in ZoneTree.Sql.Server,
  51.65 µs in PostgreSQL and 62.67 µs in MySQL.
- **Employees** — ZoneTree.Sql.Server found the highest salary for each of
  300_024 employees and returned every row to the client in **20.49 ms**.
  PostgreSQL took 203.86 ms and MySQL took 202.22 ms. ZoneTree.Sql.Server also
  returned all 17_497 current salaries above 100_000 in 10.98 ms, compared with
  24.90 ms for PostgreSQL and 174.41 ms for MySQL.

## Concurrent readers

With **20 readers**, ZoneTree.Sql.Server completed **1_195_724 employee lookups**,
884_965 film range queries and 504_271 four-table order lookups per second.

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
| 1 | **78_932** | 46_936 | 38_315 | **36_217** | 18_021 | 13_727 | **144_279** | 60_085 | 82_317 |
| 2 | **146_846** | 79_184 | 45_252 | **66_852** | 31_927 | 21_919 | **227_506** | 115_324 | 145_996 |
| 4 | **261_147** | 146_844 | 70_726 | **72_593** | 36_634 | 32_849 | **453_529** | 210_138 | 179_870 |
| 8 | **462_657** | 293_220 | 56_672 | **209_180** | 112_496 | 47_826 | **680_481** | 420_152 | 373_405 |
| 16 | **745_314** | 453_600 | 54_957 | **363_778** | 185_044 | 50_118 | **1_115_025** | 591_354 | 584_176 |
| 20 | **884_965** | 477_665 | 55_668 | **504_271** | 211_728 | 50_678 | **1_195_724** | 615_424 | 566_346 |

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
| S1 | Film title by ID | **5.68** | 16.20 | 20.68 | **5.70** | 30.72 | 24.81 |
| S1w | Film, all columns | **6.71** | 18.51 | 15.26 | **6.59** | 37.47 | 17.23 |
| S2 | Missing film | **5.46** | 16.25 | 11.07 | **5.46** | 29.24 | 12.97 |
| S3 | 50 film IDs | **8.03** | 22.53 | 25.65 | **8.11** | 40.61 | 27.68 |
| S3w | 50 films, all columns | **28.67** | 56.60 | 57.66 | **28.61** | 81.88 | 60.60 |
| S4 | Customer by last name | **6.11** | 17.36 | 14.87 | **6.14** | 32.78 | 17.14 |
| S5 | Rentals by customer | **9.38** | 24.79 | 32.62 | **9.43** | 31.81 | 35.98 |
| S6 | Latest 20 rentals | **7.58** | 19.14 | 15.99 | **7.58** | 30.19 | 16.03 |
| S7 | Rentals by film range | **55.00** | 361.69 | 567.58 | **55.83** | 490.99 | 579.12 |
| S8 | Payments by customer | **866.78** | 1_769.95 | 8_796.45 | **850.40** | 1_775.99 | 8_734.51 |
| N1 | Customer by text ID | **8.16** | 19.09 | 20.93 | **8.23** | 22.84 | 14.04 |
| N2 | Line by composite key | **5.80** | 11.80 | 12.63 | **5.75** | 19.04 | 14.83 |
| N3 | Lines for one order | **10.34** | 19.98 | 26.52 | **10.30** | 26.03 | 28.84 |
| N4 | Four-table order details | **24.11** | 51.65 | 62.67 | **24.98** | 430.43 | 69.20 |
| N5 | Orders in 2016 | **435.53** | 593.53 | 3_448.24 | **345.18** | 650.75 | 3_400.55 |
| N6 | Units by product | **4_307.22** | 15_607.51 | 83_160.78 | **4_813.55** | 15_517.15 | 83_222.62 |
| N7 | Gross amount by order | **8_093.39** | 33_663.62 | 63_555.57 | **7_926.15** | 33_799.36 | 63_586.11 |
| N8 | Top 10 customers | **15_560.28** | 48_368.59 | 184_870.50 | **13_801.71** | 48_630.36 | 184_775.61 |
| E1 | Employee by ID | **5.69** | 11.51 | 11.87 | **5.62** | 17.24 | 13.89 |
| E2 | Salary history | **7.47** | 13.80 | 18.09 | **7.47** | 20.36 | 20.60 |
| E3 | Latest salary | **6.17** | 12.59 | 15.22 | **5.97** | 20.55 | 17.84 |
| E4 | Average salary | **8_930.92** | 24_669.74 | 152_156.82 | **8_759.08** | 25_852.27 | 152_006.59 |
| E5 | Current pay over 100_000 | **10_981.69** | 24_903.81 | 174_407.70 | **10_598.08** | 25_033.44 | 174_196.14 |
| E6 | Peak pay per employee | **20_494.01** | 203_863.32 | 202_219.64 | **21_419.04** | 202_649.32 | 202_179.92 |
| E7 | Top 100 salaries | **9_782.53** | 46_928.01 | 231_388.06 | **9_647.25** | 49_265.26 | 231_554.63 |
| E8 | Mean pay by department | **26_005.69** | 55_396.26 | 601_468.77 | **25_436.26** | 55_322.66 | 602_098.94 |

</details>

<details>
<summary>95th percentile latency in µs</summary>

| ID | Query | Prepared ZT | Prepared PG | Prepared MySQL | Ad hoc ZT | Ad hoc PG | Ad hoc MySQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | **9.48** | 17.46 | 22.43 | **8.55** | 32.55 | 27.50 |
| S1w | Film, all columns | **7.23** | 19.33 | 16.03 | **7.16** | 39.20 | 18.01 |
| S2 | Missing film | **5.88** | 17.57 | 11.64 | **5.86** | 30.51 | 13.46 |
| S3 | 50 film IDs | **8.72** | 23.45 | 26.62 | **8.78** | 48.38 | 28.80 |
| S3w | 50 films, all columns | **36.70** | 59.33 | 60.22 | **41.39** | 240.29 | 218.00 |
| S4 | Customer by last name | **6.71** | 17.80 | 15.54 | **6.67** | 34.27 | 18.01 |
| S5 | Rentals by customer | **10.77** | 29.39 | 39.70 | **10.73** | 35.37 | 43.26 |
| S6 | Latest 20 rentals | **8.24** | 20.30 | 16.83 | **8.28** | 41.83 | 16.88 |
| S7 | Rentals by film range | **60.71** | 540.01 | 743.02 | **60.13** | 719.88 | 785.73 |
| S8 | Payments by customer | **1_105.92** | 1_926.09 | 8_883.15 | **1_013.28** | 2_005.33 | 8_887.24 |
| N1 | Customer by text ID | **11.25** | 22.04 | 22.21 | **9.87** | 33.57 | 15.08 |
| N2 | Line by composite key | **7.87** | 15.82 | 13.39 | **6.36** | 20.02 | 15.35 |
| N3 | Lines for one order | **12.39** | 23.47 | 31.38 | **11.93** | 29.49 | 33.61 |
| N4 | Four-table order details | **30.03** | 59.70 | 78.68 | **31.12** | 585.67 | 84.82 |
| N5 | Orders in 2016 | **829.13** | 857.20 | 3_565.45 | **724.83** | 864.55 | 3_485.58 |
| N6 | Units by product | **5_114.75** | 16_046.25 | 83_459.24 | **5_583.37** | 15_897.33 | 83_542.34 |
| N7 | Gross amount by order | **11_258.04** | 33_995.15 | 63_946.30 | **9_146.00** | 33_935.03 | 63_815.32 |
| N8 | Top 10 customers | **42_589.70** | 48_781.50 | 185_897.79 | **38_373.11** | 49_233.38 | 185_216.84 |
| E1 | Employee by ID | **9.02** | 12.55 | 21.09 | **6.27** | 18.64 | 15.09 |
| E2 | Salary history | **8.71** | 14.85 | 19.52 | **8.65** | 21.86 | 22.11 |
| E3 | Latest salary | **7.32** | 13.07 | 16.22 | **9.08** | 21.23 | 18.85 |
| E4 | Average salary | **9_478.18** | 25_349.20 | 263_948.32 | **9_429.17** | 26_304.25 | 152_374.45 |
| E5 | Current pay over 100_000 | **11_698.44** | 25_152.57 | 175_128.32 | **11_344.89** | 25_614.86 | 174_671.88 |
| E6 | Peak pay per employee | **25_542.37** | 205_238.08 | 203_148.68 | **33_018.47** | 205_295.11 | 202_857.16 |
| E7 | Top 100 salaries | **13_630.48** | 47_655.75 | 232_844.32 | **9_906.50** | 50_842.52 | 232_302.78 |
| E8 | Mean pay by department | **26_284.70** | 57_491.06 | 603_999.96 | **26_231.11** | 56_211.53 | 603_370.20 |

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
