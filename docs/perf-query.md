# Server queries on Sakila, Northwind and Employees

**ZoneTree.Sql.Server found the highest salary for each of 300_024 employees and
returned every result to the client in 25.42 ms.** PostgreSQL took 202.67 ms and
MySQL took 204.62 ms. PostgreSQL and MySQL led on most short prepared lookups.

Across the 24 core queries, ZoneTree.Sql.Server had the lowest median latency on
**9 prepared queries and 13 ad hoc queries**. All three engines agreed on every
result across 191 inputs, including two extra `SELECT *` cases.

[SQL imports](perf-imports.md) · [Full results](#full-results) · [Run the benchmarks](#run-the-benchmarks)

## From a lookup to a report

![Median latency for nine prepared lookups, joins and reports across the three databases.](images/server-queries.svg)

- **Sakila** — Fetching a film title by ID took PostgreSQL 11.21 µs, MySQL 20.11 µs
  and ZoneTree.Sql.Server 20.30 µs. For a three-table count of rentals over a film
  range, ZoneTree.Sql.Server took 101.19 µs compared with 400.35 µs and 596.81 µs.
- **Northwind** — Grouping 609_283 order lines into 77 products took ZoneTree.Sql.Server
  5.02 ms, PostgreSQL 15.98 ms and MySQL 83.10 ms.
- **Employees** — PostgreSQL led when filtering current salaries above 100_000.
  The query returned 17_497 rows in 25.16 ms, compared with 81.73 ms in
  ZoneTree.Sql.Server and 178.00 ms in MySQL.

The four-table order lookup (N4) varied between tests. ZoneTree.Sql.Server took
409.11 µs at the median for the 1_200 prepared executions and 53.28 µs for ad hoc SQL.
The separate one-reader test ran the same prepared query 5_000 times with a median
of 52.77 µs.

## Concurrent readers

ZoneTree.Sql.Server led the four-table order lookup at two and four readers.
At 20 readers, PostgreSQL led all three workloads. ZoneTree.Sql.Server completed
**135_253 order lookups per second**, compared with 203_684 for PostgreSQL
and 49_640 for MySQL.

![Queries per second for 50 film IDs, a four-table order lookup and an employee lookup, with one to 20 TCP connections.](images/server-readers.svg)

Each reader uses a dedicated thread, one TCP connection and one prepared statement. Readers cycle through
16 film ranges, 12 order IDs or 16 employee IDs. Each executes 5_000 queries
after warm-up. Throughput divides all completed queries by elapsed time from the
earliest reader start to the last finish.

<details>
<summary>Queries per second for each reader count</summary>

ZT means ZoneTree.Sql.Server and PG means PostgreSQL. S3 reads film IDs, N4 reads
order details and E1 reads an employee name. Bold marks the highest rate per group.

| Readers | S3 ZT | S3 PG | S3 MySQL | N4 ZT | N4 PG | N4 MySQL | E1 ZT | E1 PG | E1 MySQL |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 30_011 | **44_387** | 35_684 | 8_427 | **14_845** | 13_900 | 26_764 | 68_141 | **78_939** |
| 2 | 72_231 | **77_151** | 46_445 | **33_895** | 31_036 | 21_321 | 88_898 | **110_134** | 102_942 |
| 4 | 150_315 | **153_621** | 66_259 | **67_712** | 56_670 | 29_069 | 182_396 | **210_649** | 181_897 |
| 8 | 194_007 | **304_464** | 51_997 | 111_781 | **118_622** | 46_108 | 231_780 | **420_028** | 357_894 |
| 16 | 227_606 | **456_154** | 50_157 | 122_982 | **183_259** | 48_340 | 282_105 | **571_500** | 567_970 |
| 20 | 230_993 | **470_511** | 50_172 | 135_253 | **203_684** | 49_640 | 292_848 | **577_311** | 543_106 |

The [reader CSV](../benchmarks/reference/servers/readers.csv) includes latency percentiles.

</details>

## Full results

Each value is client latency in **microseconds**, including reading every column of every row.
Bold marks the lowest latency in each group of three. ZT means ZoneTree.Sql.Server and
PG means PostgreSQL. S1w and S3w fetch all film columns and are separate from the 24 core queries.

| Lowest median | ZoneTree.Sql.Server | PostgreSQL | MySQL |
| --- | ---: | ---: | ---: |
| Prepared | 9 | 9 | 6 |
| Ad hoc | 13 | 3 | 8 |

<details>
<summary>Median latency in µs</summary>

| ID | Query | Prepared ZT | Prepared PG | Prepared MySQL | Ad hoc ZT | Ad hoc PG | Ad hoc MySQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | 20.30 | **11.21** | 20.11 | 20.20 | **17.20** | 24.41 |
| S1w | Film, all columns | 20.09 | **12.39** | 15.35 | 19.57 | 22.30 | **17.44** |
| S2 | Missing film | 19.02 | 11.31 | **11.09** | 19.38 | 28.46 | **13.03** |
| S3 | 50 film IDs | 29.02 | **20.55** | 25.64 | 27.39 | 38.82 | **27.38** |
| S3w | 50 films, all columns | 52.55 | **44.12** | 57.49 | **52.28** | 58.23 | 60.65 |
| S4 | Customer by last name | 21.12 | 16.33 | **15.16** | 19.99 | 33.24 | **17.48** |
| S5 | Rentals by customer | 28.51 | **26.41** | 33.14 | **28.90** | 45.01 | 36.27 |
| S6 | Latest 20 rentals | 27.04 | 21.94 | **16.26** | 27.52 | 41.18 | **16.46** |
| S7 | Rentals by film range | **101.19** | 400.35 | 596.81 | **118.85** | 630.26 | 580.34 |
| S8 | Payments by customer | **930.77** | 1_770.98 | 8_824.59 | **922.42** | 1_872.32 | 8_808.80 |
| N1 | Customer by text ID | 20.07 | **18.17** | 20.62 | **21.08** | 22.80 | 25.28 |
| N2 | Line by composite key | 20.17 | 12.92 | **12.41** | 21.61 | 19.49 | **14.44** |
| N3 | Lines for one order | 26.44 | **20.78** | 25.58 | **28.13** | 40.93 | 29.40 |
| N4 | Four-table order details | 409.11 | 66.37 | **61.06** | **53.28** | 126.85 | 67.75 |
| N5 | Orders in 2016 | 827.77 | **483.94** | 3_446.71 | 834.60 | **578.09** | 3_410.01 |
| N6 | Units by product | **5_021.87** | 15_977.08 | 83_095.41 | **4_809.11** | 16_443.75 | 83_513.99 |
| N7 | Gross amount by order | **8_702.22** | 35_179.39 | 64_301.76 | **8_472.70** | 33_811.79 | 64_623.28 |
| N8 | Top 10 customers | **14_802.05** | 48_286.87 | 187_331.17 | **14_445.76** | 48_117.01 | 184_661.88 |
| E1 | Employee by ID | 20.41 | 13.47 | **12.13** | 21.58 | 17.39 | **14.06** |
| E2 | Salary history | 23.86 | **14.37** | 18.59 | 24.54 | 21.12 | **20.58** |
| E3 | Latest salary | 22.05 | **12.67** | 15.42 | 22.20 | 20.54 | **17.80** |
| E4 | Average salary | **9_046.59** | 24_692.81 | 157_240.78 | **8_987.96** | 25_622.74 | 156_065.05 |
| E5 | Current pay over 100_000 | 81_733.32 | **25_156.43** | 177_995.18 | 81_458.65 | **25_880.29** | 177_557.89 |
| E6 | Peak pay per employee | **25_420.63** | 202_674.88 | 204_617.43 | **28_489.53** | 201_751.05 | 204_745.71 |
| E7 | Top 100 salaries | **10_032.09** | 47_239.97 | 234_299.20 | **9_908.87** | 49_991.00 | 234_781.69 |
| E8 | Mean pay by department | **27_964.62** | 57_663.33 | 610_589.42 | **27_485.91** | 56_295.98 | 608_829.37 |

</details>

<details>
<summary>95th percentile latency in µs</summary>

| ID | Query | Prepared ZT | Prepared PG | Prepared MySQL | Ad hoc ZT | Ad hoc PG | Ad hoc MySQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | 177.29 | **12.24** | 22.64 | 30.31 | **18.17** | 26.37 |
| S1w | Film, all columns | 25.86 | **13.24** | 16.36 | 28.12 | 23.36 | **18.44** |
| S2 | Missing film | 191.97 | 15.99 | **11.78** | 146.87 | 29.76 | **13.77** |
| S3 | 50 film IDs | 235.45 | **22.36** | 26.75 | 50.61 | 46.51 | **28.64** |
| S3w | 50 films, all columns | 237.52 | 275.28 | **60.07** | 410.14 | 394.89 | **62.76** |
| S4 | Customer by last name | 32.55 | 17.20 | **15.67** | 37.19 | 40.89 | **18.36** |
| S5 | Rentals by customer | 180.18 | **30.50** | 40.52 | 58.19 | 49.19 | **43.89** |
| S6 | Latest 20 rentals | 35.99 | 22.81 | **17.03** | 33.90 | 43.19 | **17.40** |
| S7 | Rentals by film range | **246.58** | 549.17 | 803.83 | **308.24** | 812.44 | 815.08 |
| S8 | Payments by customer | **1_073.69** | 2_098.68 | 9_009.74 | **1_383.13** | 2_055.96 | 8_967.17 |
| N1 | Customer by text ID | 28.55 | **20.37** | 22.84 | 29.66 | 36.62 | **26.73** |
| N2 | Line by composite key | 30.87 | 13.57 | **13.07** | 175.48 | 22.03 | **15.24** |
| N3 | Lines for one order | 40.22 | **29.42** | 30.62 | 36.62 | 54.83 | **34.81** |
| N4 | Four-table order details | 663.97 | 86.88 | **77.04** | 248.21 | 372.23 | **82.50** |
| N5 | Orders in 2016 | 1_081.88 | **691.41** | 3_592.44 | 1_061.74 | **859.49** | 3_548.67 |
| N6 | Units by product | **5_415.25** | 17_112.96 | 83_995.62 | **6_052.58** | 16_960.18 | 85_998.79 |
| N7 | Gross amount by order | **11_063.91** | 36_340.28 | 64_663.87 | **9_475.62** | 35_850.54 | 65_069.87 |
| N8 | Top 10 customers | **23_982.18** | 48_497.88 | 190_452.35 | **24_623.69** | 49_163.32 | 185_681.07 |
| E1 | Employee by ID | 29.24 | **18.39** | 20.35 | 30.03 | 18.57 | **15.73** |
| E2 | Salary history | 33.02 | **16.02** | 20.35 | 31.29 | 22.71 | **22.20** |
| E3 | Latest salary | 37.60 | **13.33** | 16.77 | 31.13 | 21.40 | **19.24** |
| E4 | Average salary | **9_565.84** | 25_488.61 | 260_308.81 | **9_396.51** | 26_256.54 | 158_297.92 |
| E5 | Current pay over 100_000 | 84_196.17 | **26_363.08** | 180_225.25 | 90_356.89 | **26_415.42** | 178_856.52 |
| E6 | Peak pay per employee | **37_077.75** | 206_341.96 | 209_246.55 | **34_813.46** | 204_207.53 | 206_239.96 |
| E7 | Top 100 salaries | **10_268.57** | 47_900.79 | 235_877.77 | **10_292.84** | 51_826.07 | 238_162.39 |
| E8 | Mean pay by department | **29_666.81** | 60_515.48 | 622_729.47 | **28_269.46** | 57_938.80 | 616_433.58 |

</details>

The [latency CSV](../benchmarks/reference/servers/warm.csv) includes execution counts.
These are measurements from a single pass on one machine. Small differences and the
tails of short runs can change with scheduling and background activity.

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

Rebuild the published SVGs from the checked-in CSVs without running the servers.

```bash
python3 scripts/server_charts.py benchmarks/reference/servers docs/images
```

## What the client measures

- The [shared .NET client](../benchmarks/ZoneTree.Sql.Server.Compare/Program.cs) uses the
  ADO.NET providers ZoneTree.Sql.Client, Npgsql and MySqlConnector over TCP loopback
  without TLS. We used synchronous reads and the default .NET socket settings.
  Connection setup stays outside the timers. The
  [host and server settings](perf-imports.md#run-the-benchmarks) match the import test.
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
