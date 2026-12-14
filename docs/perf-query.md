# Server queries on Sakila, Northwind and Employees

**ZoneTree.Sql.Server found the highest salary for each of 300_024 employees and
returned every result to the client in 23.25 ms.** PostgreSQL took 200.99 ms and
MySQL took 204.24 ms. PostgreSQL and MySQL led on most short prepared lookups.

Across the 24 core queries, ZoneTree.Sql.Server had the lowest median latency on
**10 prepared queries and 14 ad hoc queries**. All three engines agreed on every
result across 191 inputs, including two extra `SELECT *` cases.

[SQL imports](perf-imports.md) · [Full results](#full-results) · [Run the benchmarks](#run-the-benchmarks)

## From a lookup to a report

![Selected prepared queries. PostgreSQL led the three lookups. ZoneTree.Sql.Server led on the joins and reports shown.](images/server-queries.svg)

- **Sakila** — Fetching a film title by ID took PostgreSQL 13.96 µs, MySQL 20.09 µs
  and ZoneTree.Sql.Server 22.81 µs. For a three-table count of rentals over a film
  range, ZoneTree.Sql.Server took 108.15 µs compared with 371.55 µs and 564.29 µs.
- **Northwind** — Grouping 609_283 order lines into 77 products took ZoneTree.Sql.Server
  4.78 ms, PostgreSQL 16.14 ms and MySQL 83.40 ms.
- **Employees** — PostgreSQL led when filtering current salaries above 100_000.
  The query returned 17_497 rows in 24.26 ms, compared with 83.01 ms in
  ZoneTree.Sql.Server and 175.84 ms in MySQL.

The fastest median and the lowest tail latency can come from different servers.
For example, the four-table order lookup took ZoneTree.Sql.Server 61.51 µs at
the median and 389.12 µs at p95. PostgreSQL took 64.80 µs and 75.51 µs.

## Concurrent readers

PostgreSQL led all three workloads at 20 readers. ZoneTree.Sql.Server completed
**110_097 four-table joins per second** at that concurrency, compared with 207_974
for PostgreSQL and 55_097 for MySQL.

![Queries per second for 50 film IDs, a four-table order lookup and an employee lookup, with one to 20 TCP connections.](images/server-readers.svg)

Each reader owns one TCP connection and prepared statement. Readers cycle through
16 film ranges, 12 order IDs or 16 employee IDs. Each executes 5_000 queries
after warm-up. Throughput divides all completed queries by elapsed time from the
earliest reader start to the last finish.

<details>
<summary>Queries per second for each reader count</summary>

ZT means ZoneTree.Sql.Server and PG means PostgreSQL. S3 reads film IDs, N4 reads
order details and E1 reads an employee name. Bold marks the highest rate per group.

| Readers | S3 ZT | S3 PG | S3 MySQL | N4 ZT | N4 PG | N4 MySQL | E1 ZT | E1 PG | E1 MySQL |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 18_766 | **42_953** | 34_114 | 9_052 | 14_899 | **15_050** | 15_599 | 54_245 | **82_605** |
| 2 | 57_320 | **83_644** | 44_865 | 19_583 | **28_163** | 21_734 | 87_705 | **109_847** | 99_033 |
| 4 | 127_510 | **162_072** | 60_185 | **72_132** | 48_352 | 32_558 | 146_833 | **197_379** | 175_389 |
| 8 | 154_430 | **311_143** | 52_589 | 87_662 | **115_532** | 47_933 | 177_738 | **414_455** | 376_515 |
| 16 | 191_505 | **449_425** | 50_936 | 105_115 | **183_269** | 50_565 | 227_391 | 584_329 | **591_879** |
| 20 | 186_272 | **486_682** | 52_112 | 110_097 | **207_974** | 55_097 | 235_659 | **601_635** | 569_152 |

The [reader CSV](../benchmarks/reference/servers/readers.csv) includes latency percentiles.

</details>

## Full results

Each value is client latency in **microseconds**, including reading every column of every row.
Bold marks the lowest latency in each group of three. ZT means ZoneTree.Sql.Server and
PG means PostgreSQL. S1w and S3w fetch all film columns and are separate from the 24 core queries.

| Lowest median | ZoneTree.Sql.Server | PostgreSQL | MySQL |
| --- | ---: | ---: | ---: |
| Prepared | 10 | 8 | 6 |
| Ad hoc | 14 | 3 | 7 |

<details>
<summary>Median latency in µs</summary>

| ID | Query | Prepared ZT | Prepared PG | Prepared MySQL | Ad hoc ZT | Ad hoc PG | Ad hoc MySQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | 22.81 | **13.96** | 20.09 | 22.43 | **17.38** | 24.34 |
| S1w | Film, all columns | 25.03 | **13.00** | 14.74 | 24.95 | 23.98 | **16.63** |
| S2 | Missing film | 22.48 | 12.25 | **10.62** | 22.37 | 28.18 | **12.20** |
| S3 | 50 film IDs | 28.23 | **21.32** | 24.47 | 29.53 | 39.09 | **26.26** |
| S3w | 50 films, all columns | 59.11 | **54.62** | 56.29 | 60.02 | 77.44 | **58.92** |
| S4 | Customer by last name | 24.63 | 17.13 | **15.08** | 22.96 | 19.94 | **17.48** |
| S5 | Rentals by customer | 28.91 | **19.53** | 32.56 | **26.74** | 28.71 | 35.38 |
| S6 | Latest 20 rentals | 26.25 | 16.97 | **15.69** | 26.64 | 26.94 | **15.64** |
| S7 | Rentals by film range | **108.15** | 371.55 | 564.29 | **110.80** | 561.95 | 575.91 |
| S8 | Payments by customer | **994.09** | 1_910.40 | 8_812.46 | **1_099.52** | 1_909.78 | 8_791.96 |
| N1 | Customer by text ID | 21.04 | **18.09** | 21.05 | **21.80** | 32.06 | 25.84 |
| N2 | Line by composite key | 22.05 | 16.58 | **12.91** | 19.57 | 33.60 | **15.07** |
| N3 | Lines for one order | 27.21 | **26.11** | 27.72 | **28.76** | 41.10 | 46.72 |
| N4 | Four-table order details | **61.51** | 64.80 | 89.93 | **57.32** | 142.21 | 103.38 |
| N5 | Orders in 2016 | 869.69 | **608.38** | 3_458.70 | 825.60 | **493.46** | 3_422.44 |
| N6 | Units by product | **4_778.53** | 16_137.97 | 83_401.70 | **4_807.56** | 16_422.76 | 83_214.07 |
| N7 | Gross amount by order | **8_313.73** | 34_629.39 | 63_349.07 | **8_117.00** | 34_135.25 | 63_701.81 |
| N8 | Top 10 customers | **14_404.68** | 48_194.55 | 184_289.63 | **14_193.13** | 48_765.58 | 184_145.95 |
| E1 | Employee by ID | 22.82 | **16.22** | 20.88 | **23.06** | 29.84 | 25.90 |
| E2 | Salary history | 28.48 | 19.01 | **18.01** | 28.18 | 32.14 | **20.64** |
| E3 | Latest salary | 21.13 | 16.40 | **15.12** | 21.87 | 34.11 | **17.68** |
| E4 | Average salary | **8_865.62** | 24_388.78 | 152_303.15 | **8_700.76** | 25_102.49 | 151_878.07 |
| E5 | Current pay over 100_000 | 83_010.98 | **24_264.57** | 175_835.80 | 82_605.00 | **25_165.10** | 175_175.28 |
| E6 | Peak pay per employee | **23_249.05** | 200_989.77 | 204_239.45 | **23_084.38** | 197_500.94 | 205_984.21 |
| E7 | Top 100 salaries | **10_068.94** | 47_004.54 | 233_320.49 | **10_325.99** | 49_114.22 | 233_010.62 |
| E8 | Mean pay by department | **28_690.49** | 55_337.75 | 604_587.74 | **28_117.88** | 54_709.78 | 610_039.64 |

</details>

<details>
<summary>95th percentile latency in µs</summary>

| ID | Query | Prepared ZT | Prepared PG | Prepared MySQL | Ad hoc ZT | Ad hoc PG | Ad hoc MySQL |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| S1 | Film title by ID | 525.68 | 24.56 | **22.70** | 30.39 | **18.47** | 27.26 |
| S1w | Film, all columns | 44.64 | **14.71** | 15.77 | 40.33 | 41.80 | **17.58** |
| S2 | Missing film | 173.58 | 15.44 | **11.36** | 269.29 | 29.05 | **12.91** |
| S3 | 50 film IDs | 298.83 | **22.25** | 26.08 | 281.60 | 46.84 | **27.68** |
| S3w | 50 films, all columns | 130.94 | **60.42** | 284.89 | 439.97 | 86.98 | **62.01** |
| S4 | Customer by last name | 196.84 | 18.02 | **16.38** | 484.95 | 20.91 | **19.14** |
| S5 | Rentals by customer | 370.57 | **21.99** | 40.05 | 32.45 | **31.22** | 42.76 |
| S6 | Latest 20 rentals | 32.77 | 17.89 | **16.64** | 31.95 | 28.12 | **16.53** |
| S7 | Rentals by film range | **287.89** | 562.34 | 757.91 | **289.60** | 764.91 | 767.26 |
| S8 | Payments by customer | **1_221.45** | 2_012.37 | 8_936.62 | **1_328.83** | 2_078.22 | 9_037.96 |
| N1 | Customer by text ID | 202.99 | **18.98** | 23.32 | 30.14 | 34.47 | **26.86** |
| N2 | Line by composite key | 36.36 | 17.15 | **13.63** | 23.98 | 36.33 | **15.68** |
| N3 | Lines for one order | 216.09 | **30.07** | 40.97 | **39.21** | 45.71 | 52.67 |
| N4 | Four-table order details | 389.12 | **75.51** | 110.65 | 289.37 | 430.86 | **143.26** |
| N5 | Orders in 2016 | 1_131.36 | **784.18** | 4_043.31 | 1_035.46 | **712.46** | 3_619.27 |
| N6 | Units by product | **5_365.09** | 16_529.66 | 85_879.68 | **5_362.66** | 17_216.18 | 83_408.64 |
| N7 | Gross amount by order | **9_733.79** | 35_884.27 | 63_506.93 | **8_528.54** | 35_425.38 | 64_595.53 |
| N8 | Top 10 customers | **29_541.88** | 48_651.28 | 186_981.35 | **28_402.31** | 49_704.57 | 188_261.24 |
| E1 | Employee by ID | 34.21 | **17.02** | 23.14 | 30.49 | 31.17 | **27.39** |
| E2 | Salary history | 168.73 | 20.24 | **19.69** | 285.61 | 34.94 | **22.27** |
| E3 | Latest salary | 28.11 | 16.98 | **16.25** | 200.05 | 35.53 | **18.82** |
| E4 | Average salary | **9_135.17** | 24_623.25 | 269_951.24 | **8_961.07** | 25_440.20 | 153_481.46 |
| E5 | Current pay over 100_000 | 96_555.98 | **24_892.47** | 178_333.73 | 96_009.95 | **26_027.42** | 175_896.29 |
| E6 | Peak pay per employee | **27_001.44** | 212_470.52 | 205_097.37 | **46_663.66** | 206_582.45 | 210_215.92 |
| E7 | Top 100 salaries | **10_428.24** | 47_792.95 | 234_599.28 | **10_703.01** | 50_210.47 | 234_110.40 |
| E8 | Mean pay by department | **28_973.05** | 56_848.69 | 610_282.12 | **29_568.63** | 55_616.53 | 615_020.16 |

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
  without TLS. Connection setup stays outside the timers. The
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
