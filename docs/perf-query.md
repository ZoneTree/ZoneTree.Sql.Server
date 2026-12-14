# Server queries on Sakila, Northwind and Employees

**ZoneTree.Sql.Server had the lowest median latency in all 52 query cases and
the highest throughput in all 18 reader tests.** We compared ZoneTree.Sql.Server,
PostgreSQL and MySQL on one machine over loopback TCP using a .NET 11 Release
Native AOT client.

The client ran 26 queries as both prepared statements and ad hoc SQL. All three
engines returned matching results for all 191 inputs in both modes. ZoneTree.Sql.Server
also had the lowest 95th percentile latency in **49 of 52 cases**.

[SQL imports](perf-imports.md) · [Full results](#full-results) · [CPU and memory](#cpu-and-memory-under-sustained-load) · [Run the benchmarks](#run-the-benchmarks)

## From a lookup to a report

![Median latency for nine prepared lookups, joins and reports across the three databases.](images/server-queries.svg)

- **Sakila** — Looking up a film title by ID took ZoneTree.Sql.Server **10.57 µs**,
  PostgreSQL 11.21 µs and MySQL 20.11 µs. For the three-table rental count (S7),
  ZoneTree.Sql.Server took 68.85 µs, PostgreSQL 400.35 µs and MySQL 596.81 µs.
- **Northwind** — The four-table order lookup took **30.78 µs** in ZoneTree.Sql.Server,
  66.37 µs in PostgreSQL and 61.06 µs in MySQL.
- **Employees** — ZoneTree.Sql.Server found the highest salary for each of
  300_024 employees and returned every row to the client in **23.30 ms**.
  PostgreSQL took 202.67 ms and MySQL took 204.62 ms. ZoneTree.Sql.Server also
  returned all 17_497 current salaries above 100_000 in 10.97 ms, compared with
  25.16 ms for PostgreSQL and 178.00 ms for MySQL.

## Concurrent readers

ZoneTree.Sql.Server led all three workloads at each of the six reader counts.
Employee lookups peaked at **894_796 queries per second with 16 readers** and
reached 848_502 with 20. The other two workloads peaked at 20 readers, with
716_104 film range queries and 403_140 four-table order lookups per second.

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
| 1 | **62_112** | 44_387 | 35_684 | **30_561** | 14_845 | 13_900 | **94_050** | 68_141 | 78_939 |
| 2 | **122_301** | 77_151 | 46_445 | **53_098** | 31_036 | 21_321 | **163_538** | 110_134 | 102_942 |
| 4 | **222_261** | 153_621 | 66_259 | **100_129** | 56_670 | 29_069 | **288_418** | 210_649 | 181_897 |
| 8 | **336_246** | 304_464 | 51_997 | **176_047** | 118_622 | 46_108 | **525_668** | 420_028 | 357_894 |
| 16 | **518_770** | 456_154 | 50_157 | **327_780** | 183_259 | 48_340 | **894_796** | 571_500 | 567_970 |
| 20 | **716_104** | 470_511 | 50_172 | **403_140** | 203_684 | 49_640 | **848_502** | 577_311 | 543_106 |

The [reader CSV](../benchmarks/reference/servers/readers.csv) includes latency percentiles.

</details>

## Full results

The table counts how often each engine recorded the lowest latency across 26 queries.
These include 24 core queries and two variants, S1w and S3w, that fetch all film columns.

| Lowest latency | ZoneTree.Sql.Server | PostgreSQL | MySQL |
| --- | ---: | ---: | ---: |
| Prepared median | 26 | 0 | 0 |
| Ad hoc median | 26 | 0 | 0 |
| Prepared p95 | 23 | 2 | 1 |
| Ad hoc p95 | 26 | 0 | 0 |

All three p95 exceptions were prepared statements. PostgreSQL had the lowest p95
for film titles by ID (S1) and orders in 2016 (N5). MySQL led for customer
lookups by last name (S4).

The detailed tables show client latency in **microseconds**, including the time to read
every column of every row. Bold marks the lowest latency in each group of three.
ZT means ZoneTree.Sql.Server and PG means PostgreSQL.

<details>
<summary>Median latency in µs</summary>

| ID | Query | Prepared ZT | Prepared PG | Prepared MySQL | Ad hoc ZT | Ad hoc PG | Ad hoc MySQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | **10.57** | 11.21 | 20.11 | **9.45** | 17.20 | 24.41 |
| S1w | Film, all columns | **9.10** | 12.39 | 15.35 | **9.60** | 22.30 | 17.44 |
| S2 | Missing film | **9.12** | 11.31 | 11.09 | **9.14** | 28.46 | 13.03 |
| S3 | 50 film IDs | **13.28** | 20.55 | 25.64 | **12.14** | 38.82 | 27.38 |
| S3w | 50 films, all columns | **33.40** | 44.12 | 57.49 | **34.35** | 58.23 | 60.65 |
| S4 | Customer by last name | **13.25** | 16.33 | 15.16 | **8.93** | 33.24 | 17.48 |
| S5 | Rentals by customer | **12.88** | 26.41 | 33.14 | **12.70** | 45.01 | 36.27 |
| S6 | Latest 20 rentals | **10.77** | 21.94 | 16.26 | **10.81** | 41.18 | 16.46 |
| S7 | Rentals by film range | **68.85** | 400.35 | 596.81 | **68.64** | 630.26 | 580.34 |
| S8 | Payments by customer | **776.04** | 1_770.98 | 8_824.59 | **918.50** | 1_872.32 | 8_808.80 |
| N1 | Customer by text ID | **12.71** | 18.17 | 20.62 | **8.34** | 22.80 | 25.28 |
| N2 | Line by composite key | **8.20** | 12.92 | 12.41 | **8.26** | 19.49 | 14.44 |
| N3 | Lines for one order | **13.78** | 20.78 | 25.58 | **13.91** | 40.93 | 29.40 |
| N4 | Four-table order details | **30.78** | 66.37 | 61.06 | **31.38** | 126.85 | 67.75 |
| N5 | Orders in 2016 | **410.23** | 483.94 | 3_446.71 | **427.48** | 578.09 | 3_410.01 |
| N6 | Units by product | **4_255.35** | 15_977.08 | 83_095.41 | **5_111.80** | 16_443.75 | 83_513.99 |
| N7 | Gross amount by order | **8_624.48** | 35_179.39 | 64_301.76 | **7_877.23** | 33_811.79 | 64_623.28 |
| N8 | Top 10 customers | **14_185.90** | 48_286.87 | 187_331.17 | **14_169.54** | 48_117.01 | 184_661.88 |
| E1 | Employee by ID | **11.43** | 13.47 | 12.13 | **9.45** | 17.39 | 14.06 |
| E2 | Salary history | **11.45** | 14.37 | 18.59 | **11.40** | 21.12 | 20.58 |
| E3 | Latest salary | **9.66** | 12.67 | 15.42 | **9.96** | 20.54 | 17.80 |
| E4 | Average salary | **8_720.27** | 24_692.81 | 157_240.78 | **8_584.47** | 25_622.74 | 156_065.05 |
| E5 | Current pay over 100_000 | **10_973.84** | 25_156.43 | 177_995.18 | **10_871.52** | 25_880.29 | 177_557.89 |
| E6 | Peak pay per employee | **23_295.10** | 202_674.88 | 204_617.43 | **23_310.67** | 201_751.05 | 204_745.71 |
| E7 | Top 100 salaries | **9_888.83** | 47_239.97 | 234_299.20 | **9_725.86** | 49_991.00 | 234_781.69 |
| E8 | Mean pay by department | **27_977.35** | 57_663.33 | 610_589.42 | **27_694.30** | 56_295.98 | 608_829.37 |

</details>

<details>
<summary>95th percentile latency in µs</summary>

| ID | Query | Prepared ZT | Prepared PG | Prepared MySQL | Ad hoc ZT | Ad hoc PG | Ad hoc MySQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | 13.90 | **12.24** | 22.64 | **11.73** | 18.17 | 26.37 |
| S1w | Film, all columns | **9.75** | 13.24 | 16.36 | **11.13** | 23.36 | 18.44 |
| S2 | Missing film | **9.85** | 15.99 | 11.78 | **9.76** | 29.76 | 13.77 |
| S3 | 50 film IDs | **14.15** | 22.36 | 26.75 | **13.01** | 46.51 | 28.64 |
| S3w | 50 films, all columns | **39.69** | 275.28 | 60.07 | **49.97** | 394.89 | 62.76 |
| S4 | Customer by last name | 20.64 | 17.20 | **15.67** | **9.87** | 40.89 | 18.36 |
| S5 | Rentals by customer | **14.49** | 30.50 | 40.52 | **14.73** | 49.19 | 43.89 |
| S6 | Latest 20 rentals | **14.29** | 22.81 | 17.03 | **14.31** | 43.19 | 17.40 |
| S7 | Rentals by film range | **104.91** | 549.17 | 803.83 | **73.63** | 812.44 | 815.08 |
| S8 | Payments by customer | **1_119.15** | 2_098.68 | 9_009.74 | **1_084.24** | 2_055.96 | 8_967.17 |
| N1 | Customer by text ID | **15.97** | 20.37 | 22.84 | **11.95** | 36.62 | 26.73 |
| N2 | Line by composite key | **11.35** | 13.57 | 13.07 | **11.37** | 22.03 | 15.24 |
| N3 | Lines for one order | **16.83** | 29.42 | 30.62 | **17.01** | 54.83 | 34.81 |
| N4 | Four-table order details | **36.91** | 86.88 | 77.04 | **38.08** | 372.23 | 82.50 |
| N5 | Orders in 2016 | 788.74 | **691.41** | 3_592.44 | **673.12** | 859.49 | 3_548.67 |
| N6 | Units by product | **4_722.54** | 17_112.96 | 83_995.62 | **5_798.04** | 16_960.18 | 85_998.79 |
| N7 | Gross amount by order | **11_834.40** | 36_340.28 | 64_663.87 | **8_638.99** | 35_850.54 | 65_069.87 |
| N8 | Top 10 customers | **43_129.63** | 48_497.88 | 190_452.35 | **23_862.02** | 49_163.32 | 185_681.07 |
| E1 | Employee by ID | **14.90** | 18.39 | 20.35 | **12.66** | 18.57 | 15.73 |
| E2 | Salary history | **14.74** | 16.02 | 20.35 | **14.69** | 22.71 | 22.20 |
| E3 | Latest salary | **12.88** | 13.33 | 16.77 | **13.26** | 21.40 | 19.24 |
| E4 | Average salary | **9_053.52** | 25_488.61 | 260_308.81 | **8_918.06** | 26_256.54 | 158_297.92 |
| E5 | Current pay over 100_000 | **12_068.07** | 26_363.08 | 180_225.25 | **11_385.89** | 26_415.42 | 178_856.52 |
| E6 | Peak pay per employee | **29_599.04** | 206_341.96 | 209_246.55 | **28_886.21** | 204_207.53 | 206_239.96 |
| E7 | Top 100 salaries | **10_161.67** | 47_900.79 | 235_877.77 | **10_007.11** | 51_826.07 | 238_162.39 |
| E8 | Mean pay by department | **29_915.30** | 60_515.48 | 622_729.47 | **30_807.49** | 57_938.80 | 616_433.58 |

</details>

The [latency CSV](../benchmarks/reference/servers/warm.csv) includes execution counts.
We compared the latest ZoneTree.Sql.Server run with saved PostgreSQL and MySQL
measurements from the same host, datasets and client workload. Each engine's
numbers come from one pass. Scheduling and background activity can change close
results, especially at the 95th percentile on short runs.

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
  We restart the private servers and run one engine at a time.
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
