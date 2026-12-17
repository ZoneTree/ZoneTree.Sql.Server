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

- **Sakila** — Looking up a film title by ID took ZoneTree.Sql.Server **7.54 µs**,
  PostgreSQL 13.95 µs and MySQL 19.78 µs. For the three-table rental count (S7),
  ZoneTree.Sql.Server took 52.42 µs, PostgreSQL 238.97 µs and MySQL 555.95 µs.
- **Northwind** — The four-table order lookup took **21.23 µs** in ZoneTree.Sql.Server,
  63.48 µs in PostgreSQL and 59.62 µs in MySQL.
- **Employees** — ZoneTree.Sql.Server found the highest salary for each of
  300_024 employees and returned every row to the client in **21.22 ms**.
  PostgreSQL took 202.67 ms and MySQL took 202.94 ms. ZoneTree.Sql.Server also
  returned all 17_497 current salaries above 100_000 in 10.92 ms, compared with
  24.36 ms for PostgreSQL and 175.05 ms for MySQL.

## Concurrent readers

With **20 readers**, ZoneTree.Sql.Server completed **1_357_316 employee lookups**,
1_103_005 film range queries and 562_803 four-table order lookups per second.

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
| 1 | **107_164** | 46_530 | 39_445 | **40_632** | 15_940 | 16_799 | **153_018** | 67_744 | 84_297 |
| 2 | **202_394** | 90_043 | 47_840 | **67_838** | 22_162 | 20_163 | **321_522** | 101_240 | 153_538 |
| 4 | **373_504** | 156_441 | 67_345 | **140_948** | 38_001 | 27_448 | **528_273** | 202_704 | 177_025 |
| 8 | **489_610** | 317_552 | 53_440 | **193_388** | 112_386 | 42_593 | **721_429** | 415_704 | 333_664 |
| 16 | **916_075** | 471_301 | 49_774 | **386_640** | 187_705 | 46_953 | **1_247_080** | 602_061 | 569_273 |
| 20 | **1_103_005** | 487_032 | 50_733 | **562_803** | 210_793 | 46_644 | **1_357_316** | 629_844 | 557_595 |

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
| S1 | Film title by ID | **7.54** | 13.95 | 19.78 | **7.57** | 27.68 | 12.85 |
| S1w | Film, all columns | **6.00** | 15.52 | 14.42 | **5.98** | 33.68 | 16.38 |
| S2 | Missing film | **4.59** | 13.16 | 10.46 | **4.66** | 26.26 | 12.08 |
| S3 | 50 film IDs | **7.08** | 19.47 | 24.32 | **7.11** | 37.28 | 26.14 |
| S3w | 50 films, all columns | **27.05** | 53.58 | 56.04 | **26.50** | 75.62 | 58.99 |
| S4 | Customer by last name | **4.71** | 14.17 | 14.64 | **4.75** | 29.76 | 16.82 |
| S5 | Rentals by customer | **5.87** | 23.08 | 32.25 | **5.84** | 41.45 | 35.61 |
| S6 | Latest 20 rentals | **5.12** | 19.01 | 15.86 | **5.24** | 37.87 | 15.88 |
| S7 | Rentals by film range | **52.42** | 238.97 | 555.95 | **53.29** | 366.16 | 540.93 |
| S8 | Payments by customer | **795.58** | 1_609.74 | 8_763.36 | **776.93** | 1_650.91 | 8_803.08 |
| N1 | Customer by text ID | **7.82** | 16.63 | 21.20 | **6.66** | 30.63 | 14.45 |
| N2 | Line by composite key | **5.07** | 15.30 | 11.98 | **5.03** | 31.89 | 14.29 |
| N3 | Lines for one order | **9.26** | 24.71 | 25.47 | **9.21** | 39.28 | 27.60 |
| N4 | Four-table order details | **21.23** | 63.48 | 59.62 | **22.16** | 122.93 | 66.25 |
| N5 | Orders in 2016 | **207.04** | 486.68 | 3_387.96 | **202.56** | 574.58 | 3_390.20 |
| N6 | Units by product | **5_044.97** | 15_492.64 | 82_714.20 | **4_979.46** | 15_168.64 | 82_789.44 |
| N7 | Gross amount by order | **8_002.56** | 33_133.34 | 62_868.61 | **7_969.41** | 33_193.64 | 62_852.08 |
| N8 | Top 10 customers | **11_647.15** | 48_480.29 | 183_025.92 | **11_608.63** | 48_667.82 | 183_120.43 |
| E1 | Employee by ID | **5.04** | 14.62 | 21.17 | **5.11** | 28.18 | 25.48 |
| E2 | Salary history | **6.59** | 17.27 | 17.73 | **6.75** | 31.37 | 20.25 |
| E3 | Latest salary | **4.82** | 14.91 | 15.09 | **4.77** | 33.07 | 17.40 |
| E4 | Average salary | **8_474.64** | 23_880.28 | 151_920.07 | **8_549.01** | 24_785.50 | 151_651.82 |
| E5 | Current pay over 100_000 | **10_923.73** | 24_363.28 | 175_045.87 | **10_814.15** | 24_481.30 | 175_105.21 |
| E6 | Peak pay per employee | **21_220.86** | 202_667.99 | 202_943.57 | **21_961.83** | 200_926.10 | 202_930.18 |
| E7 | Top 100 salaries | **9_182.37** | 45_943.37 | 232_287.93 | **9_076.06** | 47_640.82 | 232_518.82 |
| E8 | Mean pay by department | **24_470.06** | 54_019.17 | 607_221.72 | **24_477.76** | 53_831.31 | 606_996.01 |

</details>

<details>
<summary>95th percentile latency in µs</summary>

| ID | Query | Prepared ZT | Prepared PG | Prepared MySQL | Ad hoc ZT | Ad hoc PG | Ad hoc MySQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | **8.65** | 14.33 | 20.42 | **8.27** | 28.50 | 13.86 |
| S1w | Film, all columns | **8.17** | 16.13 | 15.19 | **6.34** | 34.63 | 17.11 |
| S2 | Missing film | **4.88** | 13.40 | 10.99 | **4.95** | 26.79 | 12.57 |
| S3 | 50 film IDs | **7.68** | 20.24 | 25.33 | **7.71** | 44.97 | 27.18 |
| S3w | 50 films, all columns | **41.66** | 55.62 | 58.55 | **37.02** | 83.45 | 61.29 |
| S4 | Customer by last name | **4.96** | 14.50 | 15.39 | **4.99** | 30.40 | 17.64 |
| S5 | Rentals by customer | **6.57** | 26.05 | 39.31 | **6.50** | 44.39 | 42.83 |
| S6 | Latest 20 rentals | **6.01** | 19.60 | 16.76 | **5.55** | 39.00 | 16.68 |
| S7 | Rentals by film range | **57.61** | 374.51 | 744.66 | **101.84** | 407.07 | 734.49 |
| S8 | Payments by customer | **1_077.37** | 1_819.59 | 8_863.36 | **967.14** | 1_871.02 | 8_856.42 |
| N1 | Customer by text ID | **9.13** | 17.21 | 23.26 | **7.22** | 31.47 | 26.69 |
| N2 | Line by composite key | **6.63** | 15.63 | 12.73 | **5.38** | 32.62 | 15.07 |
| N3 | Lines for one order | **10.91** | 28.51 | 30.21 | **10.77** | 43.15 | 32.24 |
| N4 | Four-table order details | **26.84** | 73.05 | 74.85 | **27.95** | 165.06 | 81.00 |
| N5 | Orders in 2016 | **617.67** | 745.09 | 3_467.92 | **528.73** | 792.23 | 3_474.78 |
| N6 | Units by product | **5_891.47** | 15_793.16 | 83_011.30 | **5_487.78** | 15_558.59 | 83_173.41 |
| N7 | Gross amount by order | **9_480.79** | 33_452.02 | 63_003.44 | **8_713.80** | 33_334.47 | 63_031.12 |
| N8 | Top 10 customers | **11_890.85** | 49_118.94 | 183_711.61 | **11_972.79** | 49_182.64 | 183_427.02 |
| E1 | Employee by ID | **7.61** | 15.04 | 23.29 | **5.45** | 28.97 | 27.42 |
| E2 | Salary history | **7.37** | 18.28 | 19.16 | **7.38** | 32.50 | 21.53 |
| E3 | Latest salary | **5.10** | 15.19 | 15.68 | **5.09** | 33.87 | 18.60 |
| E4 | Average salary | **8_707.92** | 24_345.73 | 272_138.21 | **9_176.36** | 25_091.70 | 151_950.01 |
| E5 | Current pay over 100_000 | **11_695.55** | 24_599.45 | 175_485.16 | **11_333.07** | 25_271.28 | 175_509.54 |
| E6 | Peak pay per employee | **30_403.68** | 203_813.58 | 203_330.10 | **23_086.90** | 202_848.14 | 203_536.41 |
| E7 | Top 100 salaries | **9_923.89** | 46_280.86 | 233_217.37 | **9_387.46** | 48_272.33 | 233_105.55 |
| E8 | Mean pay by department | **24_766.36** | 54_522.16 | 609_159.93 | **24_701.72** | 55_006.13 | 608_831.78 |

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

Use an idle 20-core Linux x64 host with the [import prerequisites](perf-imports.md#run-the-benchmarks)
installed. From the repository root, run

```bash
python3 scripts/refresh-perf.py
```

This measures ZoneTree.Sql.Server and keeps the published PostgreSQL and MySQL results.
The script builds the server, CLI and comparison client in .NET 11 Release Native AOT
and times fresh imports of the three samples. It checks every query result against the
[reference hashes](../benchmarks/reference/servers/check.csv), then times the queries
and readers. It updates this report, the [import report](perf-imports.md), the README
highlights, the import, latency and reader CSVs and five charts. Finally, it prints the
change from the committed results for each import and query.

To measure another engine, append `--engine postgres` or `--engine mysql`. To measure
all three in turn, append `--engine all`. Only one server runs at a time. The
[engine CSV](../benchmarks/reference/servers/engines.csv) records the version and
measurement date of each engine's results. The [native API benchmark](perf.md#run-the-benchmark)
runs only with `--suite native` or `--suite all`.

The script changes no file if any query result, row count, input count or trial count
differs from the published workload, or if an import lacks CPU or memory measurements.
If the queries or inputs change, delete the reference hashes and run `--engine all`.
The matching results of the three engines become the new reference.

The first run prepares the sample dumps in `.tmp/perf-refresh/dumps`. To reuse verified
dumps, append `--dumps ../ZoneTree.Sql/.tmp/import-bench/dumps`.

### Replay a run

Each run gets a new directory under `.tmp/perf-refresh/` with its CSVs, logs and
comparison. The script removes the build and database files after a successful run.
Set `run` to the printed directory. The first command checks the published files
without writing. The second regenerates them. Neither starts a server.

```bash
python3 scripts/refresh-perf.py --from-run "$run" --check
python3 scripts/refresh-perf.py --from-run "$run"
```

`--from-run` also accepts the results directory of a complete `bench-server.py` run.

### Focused runs

To time part of the suite without changing published files, use the runner directly.

```bash
python3 scripts/bench-server.py --phase queries --engine zonetree --sample northwind
python3 scripts/bench-server.py --phase check
```

Focused results go to `.tmp/server-bench/focused`, and complete runs to
`.tmp/server-bench/results`. A single-engine run checks prepared against ad hoc results.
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
