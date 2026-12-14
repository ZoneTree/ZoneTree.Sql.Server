# SQL dump imports over TCP

**ZoneTree.Sql.Server loaded 3_919_015 Employees rows in 3.20 seconds** with `ztsql`.
The same records took 50.68 seconds with PostgreSQL and `psql`, and 54.91 seconds with
MySQL and `mysql`. ZoneTree.Sql.Server also finished first on Northwind and Sakila.

![Elapsed time by database. ZoneTree.Sql.Server loaded Sakila in 0.245 seconds, Northwind in 0.602 seconds and Employees in 3.200 seconds.](images/server-imports.svg)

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
| Sakila | ZoneTree.Sql.Server | 0.245 | 188_830 | 0.25 | 91.44 | 14.62 |
| Sakila | PostgreSQL | 0.730 | 63_385 | 0.68 | 72.80 | 23.54 |
| Sakila | MySQL | 2.325 | 19_904 | 1.12 | 534.76 | 29.04 |
| Northwind | ZoneTree.Sql.Server | 0.602 | 1_039_327 | 1.63 | 367.71 | 66.13 |
| Northwind | PostgreSQL | 9.512 | 65_801 | 9.29 | 315.25 | 174.02 |
| Northwind | MySQL | 10.062 | 62_201 | 9.30 | 987.15 | 193.15 |
| Employees | ZoneTree.Sql.Server | 3.200 | 1_224_565 | 11.72 | 1_637.12 | 105.29 |
| Employees | PostgreSQL | 50.679 | 77_329 | 49.92 | 1_368.71 | 1_075.13 |
| Employees | MySQL | 54.906 | 71_377 | 54.43 | 2_353.18 | 740.01 |

PostgreSQL used the least peak memory on all three dumps. ZoneTree.Sql.Server used the
fewest CPU seconds and added the least disk space in these runs.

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
| ZoneTree.Sql.Server 1.0.4 | `synchronous=FULL` |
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
