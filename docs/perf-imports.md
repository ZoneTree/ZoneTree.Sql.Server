# SQL dump imports over TCP

**ZoneTree.Sql.Server loaded 3_919_015 Employees rows in 2.72 seconds** with `ztsql`.
The same records took 49.55 seconds with PostgreSQL and `psql`, and 52.21 seconds with
MySQL and `mysql`.

![Elapsed time by database. ZoneTree.Sql.Server loaded Sakila in 0.229 seconds, Northwind in 0.419 seconds and Employees in 2.718 seconds.](images/server-imports.svg)

**The shape of the dump matters.** Each row has its own `INSERT`. Inside the transaction,
`ztsql` streams consecutive single-line inserts to the server for execution in order.
The other clients execute the statements individually. These results include client parsing,
protocol overhead and server execution. Multi-row inserts, PostgreSQL `COPY` and MySQL
`LOAD DATA` would be different workloads.

[Query results](perf-query.md) · [Run the benchmarks](#run-the-benchmarks) · [Import CSV](../benchmarks/reference/servers/imports.csv)

## Time and resources

Each row represents one complete import into a fresh database. Time starts when we launch
the CLI and ends when it exits. It includes the connection, table creation, data, commit
and secondary indexes. We start the servers beforehand and check table counts afterwards.

| Database | Server | Seconds | Rows/s | CPU seconds | Peak MiB | Disk growth MiB |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Sakila | ZoneTree.Sql.Server | 0.229 | 202_393 | 0.18 | 87.83 | 14.52 |
| Sakila | PostgreSQL | 0.834 | 55_456 | 0.81 | 72.21 | 23.54 |
| Sakila | MySQL | 2.369 | 19_533 | 1.16 | 534.39 | 29.04 |
| Northwind | ZoneTree.Sql.Server | 0.419 | 1_495_250 | 1.84 | 334.29 | 66.14 |
| Northwind | PostgreSQL | 8.876 | 70_519 | 8.86 | 315.07 | 174.02 |
| Northwind | MySQL | 9.488 | 65_967 | 8.85 | 986.90 | 193.14 |
| Employees | ZoneTree.Sql.Server | 2.718 | 1_441_626 | 11.62 | 1_383.39 | 105.29 |
| Employees | PostgreSQL | 49.551 | 79_091 | 49.63 | 1_368.58 | 1_075.14 |
| Employees | MySQL | 52.211 | 75_061 | 52.35 | 2_353.40 | 740.01 |

- **CPU seconds** sum work across cores for the server and client during the timed import.
  Parallel work can use more CPU seconds than elapsed seconds.
- **Peak memory** uses Linux cgroup v2 `memory.peak` in a fresh systemd scope from server
  launch through CLI exit. It includes the server, CLI, small Python runner and file cache.
  Each engine reads a separate dump copy. The runner requests eviction of that copy from
  cache before the run. Linux can reclaim cached pages.
- **Disk growth** compares allocated blocks in the whole server data directory after
  initialization and after clean shutdown. This includes changes in logs, preallocated files
  and system tables. Engines recycle log space differently. The figures describe how much
  disk the import added before query preparation. Compacted table sizes can differ.

## What we loaded

The [sample generator](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/scripts/fetch-import-dumps.py)
pins the sources and verifies SHA-256 checksums. See the [source databases and licenses](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/perf-imports.md#sample-databases-and-preparation).
The [converter](../scripts/server_samples.py) derives a shared schema from those dumps.

| Sample | Rows | Tables | Secondary indexes |
| --- | ---: | ---: | ---: |
| Sakila | 46_273 | 16 | 24 |
| Northwind | 625_890 | 13 | 0 |
| Employees | 3_919_015 | 6 | 1 |

All engines receive the same rows in source order. The schema preserves primary keys,
nullability and secondary indexes, including unique keys. All IDs are explicit.
We omit foreign keys, defaults, automatic ID generation, check constraints, triggers and
views across all engines. The portable types include `BIGINT`, `DECIMAL(20,6)` for bare
`NUMERIC` and double precision for `REAL`. The converter adapts timestamp and binary
types, blob literals and identifier quoting for the target dialect.

Each client creates tables first, loads all rows in **one transaction**, then builds
secondary indexes. We check the count of every table. The [query suite](perf-query.md)
also checks every returned value across the three engines.

## Run the benchmarks

On an idle Linux x64 host, start in the ZoneTree.Sql.Server repository with
[ZoneTree.Sql](https://github.com/ZoneTree/ZoneTree.Sql) cloned next to it.
Use the .NET 11 SDK, Clang, zlib development headers, Python 3, SQLite and the PostgreSQL
and MySQL servers and clients. The pinned dump generator uses SQLite 3.53.4 for both
the CLI and Python module. No Docker or Python packages are needed.

```bash
python3 scripts/refresh-perf.py
```

This measures ZoneTree.Sql.Server and updates the published import and [query](perf-query.md)
results. To measure another engine, append `--engine postgres` or `--engine mysql`, or
`--engine all` for all three. The query report explains [its checks, saved runs and
replays](perf-query.md#run-the-benchmarks).

To run all nine imports and the queries without changing published files, run

```bash
python3 scripts/bench-server.py
```

This builds local Release Native AOT binaries, verifies the dumps, runs the nine imports,
prepares the databases, validates queries and times both individual and concurrent reads.
[The runner](../scripts/bench-server.py) keeps its files in `.tmp/server-bench`. It starts one
private server at a time on a temporary loopback port with a generated password. It leaves
installed services and their data alone. Run as a regular user.

- For imports only, run `python3 scripts/bench-server.py --phase imports`.
- To reuse verified dumps, append `--dumps ../ZoneTree.Sql/.tmp/import-bench/dumps`.
- Completed imports stay in the workspace for later queries. For fresh import timings
  use a new directory, for example `python3 scripts/bench-server.py --phase imports --work .tmp/import-run-2`.
- The CSVs and charts are in `.tmp/server-bench/results`. For CPU and peak memory
  measurements the runner needs a systemd user session with cgroup v2 accounting.

<details>
<summary>Host, server settings and installation details</summary>

The reference host has a 20-core Intel Core Ultra 7 265KF, 62 GiB RAM and NVMe storage.
The [query benchmarks](perf-query.md) used the same host and server settings.

| Server | Commit settings |
| --- | --- |
| ZoneTree.Sql.Server 1.0.8 | `synchronous=FULL` |
| PostgreSQL 18.7 | `fsync=on` and `synchronous_commit=on` |
| MySQL 9.7.4 | `innodb_flush_log_at_trx_commit=1` and `sync_binlog=1` |

The runner checks these settings. The engines have different logging and transaction
implementations. Each uses its own default memory and parallelism settings.

`PGBIN` selects a PostgreSQL binary directory and `MYSQLD` selects a MySQL server executable.
On Ubuntu with the system MySQL AppArmor profile, the runner uses `apt-get download`
to unpack the installed version of `mysql-server-core` into the workspace for the private
instance. This requires access to the matching package on the first run. Setting `MYSQLD`
to a standalone MySQL executable skips the download.

</details>
