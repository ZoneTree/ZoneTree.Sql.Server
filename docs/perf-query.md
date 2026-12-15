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

- **Sakila** — Looking up a film title by ID took ZoneTree.Sql.Server **7.84 µs**,
  PostgreSQL 11.32 µs and MySQL 11.58 µs. For the three-table rental count (S7),
  ZoneTree.Sql.Server took 53.10 µs, PostgreSQL 379.64 µs and MySQL 560.21 µs.
- **Northwind** — The four-table order lookup took **22.20 µs** in ZoneTree.Sql.Server,
  65.55 µs in PostgreSQL and 59.99 µs in MySQL.
- **Employees** — ZoneTree.Sql.Server found the highest salary for each of
  300_024 employees and returned every row to the client in **22.15 ms**.
  PostgreSQL took 205.40 ms and MySQL took 202.88 ms. ZoneTree.Sql.Server also
  returned all 17_497 current salaries above 100_000 in 10.53 ms, compared with
  24.48 ms for PostgreSQL and 175.89 ms for MySQL.

## Concurrent readers

With **20 readers**, ZoneTree.Sql.Server completed **1_333_203 employee lookups**,
1_067_383 film range queries and 565_394 four-table order lookups per second.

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
| 1 | **98_830** | 44_703 | 37_969 | **40_337** | 15_561 | 12_720 | **155_325** | 61_705 | 61_556 |
| 2 | **198_360** | 83_437 | 44_444 | **68_379** | 18_430 | 25_454 | **324_040** | 106_452 | 89_044 |
| 4 | **342_721** | 151_892 | 66_437 | **143_755** | 48_103 | 28_983 | **547_348** | 206_404 | 185_015 |
| 8 | **493_135** | 312_667 | 57_747 | **231_535** | 113_729 | 46_471 | **738_370** | 409_902 | 367_898 |
| 16 | **855_645** | 468_685 | 54_914 | **358_313** | 182_543 | 49_999 | **1_269_221** | 581_868 | 589_726 |
| 20 | **1_067_383** | 480_802 | 55_685 | **565_394** | 209_026 | 49_908 | **1_333_203** | 608_163 | 554_597 |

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
| S1 | Film title by ID | **7.84** | 11.32 | 11.58 | **4.94** | 17.32 | 13.12 |
| S1w | Film, all columns | **5.96** | 12.18 | 14.70 | **5.72** | 22.16 | 16.61 |
| S2 | Missing film | **4.63** | 10.63 | 10.69 | **4.65** | 16.67 | 12.36 |
| S3 | 50 film IDs | **7.12** | 15.88 | 24.61 | **7.12** | 24.37 | 26.33 |
| S3w | 50 films, all columns | **27.27** | 54.82 | 55.29 | **26.93** | 85.51 | 58.00 |
| S4 | Customer by last name | **5.27** | 17.23 | 14.39 | **5.34** | 32.82 | 16.58 |
| S5 | Rentals by customer | **8.44** | 25.73 | 32.09 | **8.54** | 44.57 | 35.38 |
| S6 | Latest 20 rentals | **6.64** | 22.03 | 15.82 | **6.70** | 41.27 | 15.84 |
| S7 | Rentals by film range | **53.10** | 379.64 | 560.21 | **55.30** | 561.74 | 567.84 |
| S8 | Payments by customer | **911.75** | 1_837.88 | 8_784.12 | **970.66** | 1_964.92 | 8_792.07 |
| N1 | Customer by text ID | **6.43** | 16.97 | 21.50 | **5.06** | 30.51 | 25.67 |
| N2 | Line by composite key | **5.91** | 16.64 | 12.32 | **4.94** | 33.78 | 14.46 |
| N3 | Lines for one order | **9.40** | 26.61 | 25.95 | **9.35** | 40.32 | 27.67 |
| N4 | Four-table order details | **22.20** | 65.55 | 59.99 | **22.45** | 148.88 | 66.87 |
| N5 | Orders in 2016 | **234.31** | 478.98 | 3_398.47 | **204.81** | 521.46 | 3_402.13 |
| N6 | Units by product | **4_681.22** | 15_469.45 | 83_298.81 | **4_579.73** | 15_510.18 | 83_375.69 |
| N7 | Gross amount by order | **7_957.66** | 33_365.83 | 63_652.79 | **7_570.27** | 33_554.46 | 63_528.00 |
| N8 | Top 10 customers | **11_763.35** | 48_193.51 | 183_765.35 | **11_640.33** | 48_421.19 | 183_185.27 |
| E1 | Employee by ID | **4.83** | 14.69 | 20.78 | **6.50** | 29.82 | 25.31 |
| E2 | Salary history | **6.65** | 18.56 | 18.09 | **6.57** | 32.94 | 20.26 |
| E3 | Latest salary | **5.34** | 15.90 | 15.25 | **5.19** | 33.18 | 17.92 |
| E4 | Average salary | **8_602.92** | 24_029.31 | 153_102.26 | **8_713.32** | 25_110.22 | 152_822.59 |
| E5 | Current pay over 100_000 | **10_529.97** | 24_478.38 | 175_885.16 | **10_949.72** | 24_672.58 | 175_789.33 |
| E6 | Peak pay per employee | **22_154.24** | 205_396.27 | 202_881.56 | **22_449.42** | 201_690.98 | 202_902.51 |
| E7 | Top 100 salaries | **9_273.86** | 47_082.35 | 233_124.15 | **9_341.01** | 50_388.33 | 232_991.88 |
| E8 | Mean pay by department | **24_538.62** | 58_542.47 | 604_764.95 | **24_426.61** | 57_869.76 | 605_692.47 |

</details>

<details>
<summary>95th percentile latency in µs</summary>

| ID | Query | Prepared ZT | Prepared PG | Prepared MySQL | Ad hoc ZT | Ad hoc PG | Ad hoc MySQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | **9.64** | 12.05 | 14.69 | **5.36** | 18.39 | 14.41 |
| S1w | Film, all columns | **6.46** | 12.91 | 15.50 | **6.18** | 23.43 | 17.46 |
| S2 | Missing film | **4.97** | 11.15 | 11.23 | **4.96** | 17.52 | 13.08 |
| S3 | 50 film IDs | **7.82** | 16.80 | 25.87 | **7.74** | 30.12 | 27.73 |
| S3w | 50 films, all columns | **35.05** | 368.20 | 59.26 | **40.88** | 237.34 | 61.41 |
| S4 | Customer by last name | **5.62** | 17.64 | 15.18 | **5.68** | 34.04 | 17.49 |
| S5 | Rentals by customer | **9.79** | 28.84 | 39.23 | **9.83** | 47.59 | 42.66 |
| S6 | Latest 20 rentals | **7.18** | 22.75 | 16.73 | **7.26** | 42.27 | 16.69 |
| S7 | Rentals by film range | **57.59** | 445.16 | 733.06 | **60.82** | 695.56 | 776.10 |
| S8 | Payments by customer | **1_132.09** | 1_971.68 | 8_872.22 | **1_144.13** | 2_055.39 | 8_872.73 |
| N1 | Customer by text ID | **8.18** | 19.63 | 24.00 | **5.54** | 31.44 | 27.28 |
| N2 | Line by composite key | **6.67** | 18.09 | 12.99 | **6.34** | 34.70 | 15.33 |
| N3 | Lines for one order | **11.04** | 31.18 | 31.16 | **11.04** | 44.95 | 32.49 |
| N4 | Four-table order details | **27.79** | 75.63 | 75.40 | **28.55** | 260.12 | 82.94 |
| N5 | Orders in 2016 | **494.81** | 608.52 | 3_526.89 | **396.55** | 782.75 | 3_539.32 |
| N6 | Units by product | **7_073.12** | 16_038.08 | 83_453.01 | **5_073.22** | 15_801.20 | 83_606.19 |
| N7 | Gross amount by order | **9_622.34** | 33_721.23 | 63_944.46 | **8_633.65** | 33_980.58 | 63_766.13 |
| N8 | Top 10 customers | **12_549.13** | 48_643.09 | 184_488.95 | **12_010.05** | 48_868.44 | 184_014.28 |
| E1 | Employee by ID | **8.29** | 16.84 | 23.48 | **7.09** | 31.32 | 26.92 |
| E2 | Salary history | **7.54** | 19.76 | 19.64 | **7.36** | 34.28 | 21.88 |
| E3 | Latest salary | **5.68** | 16.45 | 16.46 | **5.67** | 35.55 | 19.17 |
| E4 | Average salary | **9_192.51** | 25_113.56 | 263_173.53 | **8_965.33** | 25_540.55 | 153_233.60 |
| E5 | Current pay over 100_000 | **11_449.87** | 25_226.28 | 176_655.92 | **11_763.68** | 25_723.34 | 176_176.60 |
| E6 | Peak pay per employee | **25_088.99** | 207_483.73 | 203_281.91 | **34_425.63** | 206_654.67 | 203_734.79 |
| E7 | Top 100 salaries | **9_512.28** | 47_835.04 | 234_372.44 | **9_542.55** | 51_878.23 | 233_442.23 |
| E8 | Mean pay by department | **24_678.29** | 60_476.18 | 607_813.06 | **24_721.54** | 59_532.99 | 608_184.00 |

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
