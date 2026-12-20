![ZoneTree.Sql.Server multiplexes multiple SQL sessions over one connection](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/docs/images/banner.png)

# ZoneTree.Sql.Server

[![NuGet Server](https://img.shields.io/nuget/v/ZoneTree.Sql.Server.svg?label=ZoneTree.Sql.Server)](https://www.nuget.org/packages/ZoneTree.Sql.Server/)
[![NuGet Client](https://img.shields.io/nuget/v/ZoneTree.Sql.Client.svg?label=ZoneTree.Sql.Client)](https://www.nuget.org/packages/ZoneTree.Sql.Client/)
[![Build and Test](https://github.com/ZoneTree/ZoneTree.Sql.Server/actions/workflows/dotnet.yml/badge.svg)](https://github.com/ZoneTree/ZoneTree.Sql.Server/actions/workflows/dotnet.yml)
![License](https://img.shields.io/badge/license-MIT-blue.svg)
![.NET](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4.svg)
[![Join Discord](https://img.shields.io/badge/Discord-Join-5865F2?logo=discord&logoColor=white)](https://discord.gg/d9aDtzVNNv)

**ZoneTree.Sql.Server is a high-performance relational database server with
concurrent writers, parallel queries and serializable transactions by default.**

Run `ztsqld` as a standalone server. If your application already uses
[ZoneTree.Sql](https://github.com/ZoneTree/ZoneTree.Sql), you can
[host the server in the same process](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/hosting.md)
and give remote clients access to the same database.

A checkout service can record sales while a dashboard aggregates millions of rows.
Each SQL session has its own transaction and consistent view of the data. Multiple
sessions can run concurrently over one TCP connection or Unix domain socket.

The [wire protocol](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/protocol.md)
is language-independent. Today you can connect with the `ztsql` shell or use the
.NET client through its native C# API, ADO.NET or Dapper. We plan to add clients
for other languages.

[Quick start](#quick-start) · [.NET client](#net-client-example) · [Daemon guide](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/ztsqld.md) · [Performance](#performance) · [Server docs](https://zonetree.dev/docs/server/) · [SQL docs](https://zonetree.dev/docs/sql/) · [Administration](#administration)

![On one 20-core machine, ZoneTree.Sql.Server led PostgreSQL and MySQL in 52 of 52 median query latency comparisons, 18 of 18 reader throughput tests and 3 of 3 SQL dump imports.](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/docs/images/readme-overview.svg)

Across Sakila, Northwind and Employees, ZoneTree.Sql.Server beat PostgreSQL and
MySQL on median latency for **52 of 52 query cases**, both prepared and ad hoc. With
20 readers, it completed **1_401_947 employee lookups per second**.
It also loaded **3_919_015 Employees rows in 2.90 seconds**. These tests ran over
loopback TCP. The [import comparison](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-imports.md)
used SQL dumps with one `INSERT` per row.

## Quick start

Run `ztsqld` in one terminal and connect with the `ztsql` shell in another.
These commands work in PowerShell on Windows, Bash on Linux and zsh on macOS.

### 1. Install the daemon and shell

Use the .NET 10 SDK or later to install both tools from NuGet.

```sh
dotnet tool install --global ZoneTree.Sql.Server.Daemon
dotnet tool install --global ZoneTree.Sql.Cli
```

For deployment without the SDK, see [standalone executables](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/ztsqld.md#use-a-standalone-executable).

### 2. Start the server

Choose a writable directory. `init` prompts for an administrator password and
creates the `main` database. Run it once. Leave `run` open in this terminal.

```sh
ztsqld init --data ./data --admin admin
ztsqld run --data ./data
```

### 3. Connect and run SQL

In a second terminal, sign in with the password you just set.

```sh
ztsql zt://admin@127.0.0.1/main
```

At the `ztsql` prompt, create a database and give the application user write
access. `.set-user` prompts for a new password for `app`.

```text
CREATE DATABASE shop;
.set-user app --role shop=write
.quit
```

Connect as `app` and check that the query returns `42`.

```sh
ztsql zt://app@127.0.0.1/shop "SELECT 42"
```

Keep the server running for the examples below. Press Ctrl+C to stop it
gracefully. To reopen the same databases and users, run
`ztsqld run --data ./data` from the same directory.

[Run as a service](#run-as-a-service) · [Daemon guide](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/ztsqld.md) · [Host the server in a .NET application](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/hosting.md)

## .NET client example

Use .NET 10 or 11 to connect to the `shop` database from the quick start.
The client records a shipment and reads the total. Create a console project
outside the server repository.

```bash
dotnet new console -n ShopClient
cd ShopClient
dotnet add package ZoneTree.Sql.Client
```

Replace `ShopClient/Program.cs` with the following code.

```csharp
using ZoneTree.Sql.Client;

await using var client = await ConnectAsync();
await using var shop = await client.OpenSessionAsync();

await RecordShipmentAsync("keyboard", 12);
var total = await TotalReceivedAsync("keyboard");
Console.WriteLine($"Keyboards received: {total}");

static ValueTask<ZoneTreeSqlClient> ConnectAsync()
{
    return ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
    {
        Host = "127.0.0.1",
        Database = "shop",
        User = "app",
        Password = Environment.GetEnvironmentVariable("ZTSQL_PASSWORD")
            ?? throw new InvalidOperationException("Set ZTSQL_PASSWORD.")
    });
}

async Task RecordShipmentAsync(string sku, int quantity)
{
    await shop.ExecuteAsync("CREATE TABLE IF NOT EXISTS shipments (sku TEXT, quantity INTEGER)");
    await shop.ExecuteAsync("INSERT INTO shipments VALUES (?1, ?2)", sku, quantity);
}

async Task<long> TotalReceivedAsync(string sku)
{
    return (long)await shop.ExecuteScalarAsync(
        "SELECT SUM(quantity) FROM shipments WHERE sku = ?1", sku);
}
```

Run the client with the password you set for `app`.

**PowerShell 7.1 or later**

```powershell
$env:ZTSQL_PASSWORD = Read-Host "Shop password" -MaskInput
dotnet run
Remove-Item Env:ZTSQL_PASSWORD
```

**Bash**

```bash
read -rsp "Shop password: " ZTSQL_PASSWORD
echo
export ZTSQL_PASSWORD
dotnet run
unset ZTSQL_PASSWORD
```

The first run prints `Keyboards received: 12`. Run the client again and
the total becomes **24**. The server keeps both shipments on disk.

The server and client libraries support Native AOT and trimming. For more examples, see
[prepared statements](https://zonetree.dev/docs/server/client/#sessions-and-statements),
[atomic batches](https://zonetree.dev/docs/server/client/#atomic-batches),
[ADO.NET](https://zonetree.dev/docs/server/client/#ado-net) and
[Dapper](https://zonetree.dev/docs/server/client/#dapper).

## Import a SQL dump

Use `-f` to send a script to an empty database. `--bail` stops at the first error.

```bash
ztsql --bail zt://app@127.0.0.1/shop -f shop.sql
```

Inside a transaction, `ztsql` streams consecutive single-line inserts to the server,
which executes them in order. The interactive `.read` command uses the same path.
See [SQL dump compatibility](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/compatibility.md)
for type aliases, SQLite dump directives and how to resolve ambiguous `NUMBER` columns.

## Performance

We compared ZoneTree.Sql.Server, PostgreSQL and MySQL on a 20-core Intel Core Ultra 7
265KF with NVMe storage and Linux x64. The client and server ran on the same host,
one engine at a time, over TCP without TLS. The query suite used a .NET 11 Release
Native AOT client with each engine's ADO.NET provider.

### From point lookups to parallel reports

The client read every column of every row. Results matched across **191 inputs** in
both prepared and ad hoc mode. ZoneTree.Sql.Server led on **52 of 52 medians** and
**52 of 52 p95 latencies**. The chart covers the 24 core prepared queries. The full
report includes two more queries that fetch every column of a film.

![Prepared query speedups against the faster of PostgreSQL and MySQL for each query.](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/docs/images/readme-queries.svg)

Returning the highest salary for each of **300_024 employees** took ZoneTree.Sql.Server
**20.56 ms**, PostgreSQL 202.67 ms and MySQL 202.94 ms. A prepared film title lookup
took 6.32 µs, 13.95 µs and 19.78 µs, respectively. Small differences can vary between runs.

[All median and p95 timings](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-query.md#full-results) · [Run the comparisons](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-query.md#run-the-benchmarks)

### Concurrent readers

With 20 readers, ZoneTree.Sql.Server completed **564_444 four-table order lookups
per second**. PostgreSQL completed 210_793 and MySQL completed 46_644. Employee
lookups reached **1_401_947 queries per second** with 20 readers.

![Queries per second across six reader counts for the film range, order details and employee lookups.](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/docs/images/server-readers.svg)

A [separate CPU study](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-query.md#cpu-and-memory-under-sustained-load)
compared three ways of handling local requests in ZoneTree.Sql.Server. Compared with the
background reader, the default transport reduced combined client and server CPU
time per query by **73.5%** at the median across 12 workloads. At 20 readers, it used more cores and resident memory
while completing 3.49× to 5.85× as many queries per second.

### SQL dump imports

With one `INSERT` per row, ZoneTree.Sql.Server loaded **1_352_395 rows per second**
on Employees. The time includes starting the CLI, creating tables, committing the
data and building secondary indexes.

![SQL dump import times. ZoneTree.Sql.Server loaded Sakila in 0.238 seconds, Northwind in 0.421 seconds and Employees in 2.898 seconds.](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/docs/images/server-imports.svg)

Each engine used its own command-line client. This compares `ztsql` streaming
inserts with `psql` and `mysql` executing individual statements. PostgreSQL `COPY`,
MySQL `LOAD DATA` and multi-row inserts are outside this comparison.

[Import time, CPU, peak memory and disk](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-imports.md)

### Concurrent writes

In a [separate native API benchmark](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf.md),
16 client threads completed **190_477 transfers per second** against an in-memory
database over loopback TCP. Each transfer sent two updates as one atomic batch.
The same setup handled **212_449 individually committed inserts per second**.

## SQL and transactions

The server runs the [ZoneTree.Sql engine](https://github.com/ZoneTree/ZoneTree.Sql)
with SQLite-style SQL and strict column types. It supports joins, common table
expressions, window functions, indexes, constraints, triggers and views. Its
vectorized executor can split scans, joins, aggregates and sorts across cores.

[ZoneTree](https://github.com/ZoneTree/ZoneTree) provides multi-version concurrency
control (MVCC). Independent writers can commit concurrently while readers retain
a consistent snapshot. ACID transactions default to serializable isolation.
Use `BEGIN`, `COMMIT`, `ROLLBACK` and savepoints for explicit control, or
`BEGIN ISOLATION LEVEL SNAPSHOT` to opt into snapshot isolation.

Use an atomic batch when all statements are known up front. When the application
needs to inspect a result before choosing the next statement, keep the transaction
on the same session and handle conflicts by retrying the complete transaction.

[SQL reference](https://zonetree.dev/docs/sql/) · [Differences from SQLite](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/differences.md)

## How the .NET client works

- **One connection, many sessions.** Share a `ZoneTreeSqlClient` and open one session
  per concurrent operation. Each session runs one request at a time and keeps its
  own transaction, temporary tables and settings.
- **Prepared statements.** The first execution sends SQL text. Later executions in
  that session can send a statement number and new parameters. Use `Step()` to
  read rows synchronously or `await StepAsync()` to read them asynchronously.
  Call `ResetAsync()` before rebinding and running the statement again.
- **Collection parameters.** Prepare `SELECT * FROM orders WHERE customer_id IN @ids`
  and call `statement.BindList("ids", ids)`. An array or `IReadOnlyList<T>` travels
  as one typed parameter. Reuse the SQL when the list length changes. With ADO.NET,
  use `command.Parameters.AddWithValue("@ids", ids)`. The same rules apply to `NOT IN`.
  [Examples and NULL semantics](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/mapper.md#collection-parameters)
- **Streaming results.** The server sends columnar batches at the reader's pace.
  Typed getters avoid boxing. `GetUtf8` lets you read text without allocating a string.
  Large text and binary values support incremental reads.
- **Cancellation.** The client can cancel a running statement. Session and cursor
  control requests have separate capacity so they can proceed while SQL workers are busy.

## Building a client in another language

Start with the [PureGate.Socket wire format](https://github.com/PureGate/PureGate.Socket/blob/main/docs/PROTOCOL.md)
for framing, multiplexing and flow control. The [SQL wire protocol](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/protocol.md)
defines authentication, session management, query execution and result encoding.
The [.NET client](https://github.com/ZoneTree/ZoneTree.Sql.Server/tree/main/src/ZoneTree.Sql.Client)
provides a working implementation.

[Design decisions](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/plan.md)

## Connection strings

| Where | Example |
| --- | --- |
| Local TCP | `Server=127.0.0.1;Port=9663;Database=shop;User=app` |
| Remote TCP with certificate verification | `Server=db.example.com;Database=shop;User=app;Tls=VerifyFull` |
| Unix socket | `Unix Socket=/var/lib/ztsqld/default/ztsqld.sock;Database=shop;User=app` |

Add credentials with `ZoneTreeSqlClientConnectionStringBuilder`. The default `Tls=Auto`
uses full certificate verification for remote TCP. It uses plaintext on loopback
unless the client supplies a certificate. Unix sockets rely on file permissions.

[All connection string options](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md#connection-strings)

## Security

The server supports SCRAM-SHA-256 login, TLS, mutual TLS, certificate-only accounts
and Unix socket peer authentication on Linux and macOS. A password login sends a proof and
the server stores a verifier. Grant `Read`, `Write` or `Owner` per database.

By default, the server refuses to listen beyond loopback without both authentication
and TLS. For a network deployment, configure a server certificate and the trusted
client authorities if you require mutual TLS.

[Authentication, certificates and roles](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md#security)

## Administration

Administrators can manage databases, users, permissions and online backups through
SQL, the client API or `ztsql`. Run these statements in an administrator session
outside a transaction.

```sql
SELECT id, user, database, statement, statement_ms
FROM zt_sessions()
WHERE running
ORDER BY statement_ms DESC;

BACKUP DATABASE shop TO 'nightly' AS SINGLE FILE;
```

A backup opens as a database. `ALTER DATABASE shop SET OFFLINE` closes one database
and releases its files while the server keeps serving the others, and `SET ONLINE`
opens it again. Use `zt_databases()`, `zt_users()` and `zt_grants()`
to inspect the server. `KILL SESSION` interrupts a session and rolls back its open
transaction. `SHUTDOWN` drains the server before it closes the databases.

### Run as a service

Run `ztsqld install --dry-run` to preview the paths, service account and listeners.
At **Service name**, press Enter for `default` or type a name such as `analytics`.
The wizard can initialize a new data directory or reuse one you select. Stop any
foreground server using the same data or port first.

**Windows** — in an elevated PowerShell window, run `ztsqld install`.

**Linux and macOS** — install the systemd service or
[macOS LaunchDaemon](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/ztsqld.md#macos-service)
from your global tool.

```sh
sudo "$HOME/.dotnet/tools/ztsqld" install
```

Check readiness with `ztsqld status`. Follow the log with `ztsqld logs --follow`
on Windows and Linux or `sudo "$HOME/.dotnet/tools/ztsqld" logs --follow` on macOS.
Use `start`, `stop` and `restart` with the same privileges as `install`.
`autostart off` stops the server from starting at boot, and `disable` keeps it stopped
until `enable` ([startup settings](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/ztsqld.md#control-startup)).

To run a second server in its own process, give it a name and a free port.
On Windows, run `ztsqld install --name analytics --listen 127.0.0.1:9664`
as Administrator. On Linux and macOS, run

```sh
sudo "$HOME/.dotnet/tools/ztsqld" install --name analytics --listen 127.0.0.1:9664
```

List services with `ztsqld instances`. Check the second server with
`ztsqld status --name analytics` and connect with `ztsql zt://admin@127.0.0.1:9664/main`.
Management commands without `--name` select `default`. Each [named instance](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/ztsqld.md#named-instances)
has its own process, GC heap, executable, data, SQL users and configuration.
Instances can share an OS account. The wizard can pick a free port, or you can
[listen only on a Unix socket](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/ztsqld.md#listen-only-on-a-unix-socket).
After updating the tool, run `upgrade` for each instance you want to update.
Uninstalling a service keeps its data by default.

[Daemon guide](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/ztsqld.md) · [Unattended installation](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/ztsqld.md#unattended-installation) · [Configuration](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md#configuration) · [Storage settings](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md#storage-settings) · [Docker and systemd examples](https://github.com/ZoneTree/ZoneTree.Sql.Server/tree/main/tools/ZoneTree.Sql.Server.Daemon/deploy)

### Observability

Use `.sessions` in the shell or query `zt_sessions()` to find long-running statements.
Set `slowStatementMs` to log slow requests. The `ZoneTree.Sql.Server` meter reports
statement durations, errors, rows sent, connections, sessions and open transactions.

[Metrics and logging](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md#observability)

## Correctness and recovery

- **SQL results.** The server matched the embedded engine across 5_939_794
  sqllogictest records, including a run with one row per result batch. Both paths
  had the same 82 differences from SQLite's expected results.
- **Transactions.** Tests interrupted connections and killed sessions during
  7.3 million acknowledged transfers. Twelve more rounds killed the daemon
  mid-commit. Every acknowledged transfer in these tests survived exactly once.
- **Protocol.** The fuzzer exercises the request handler and real sockets. A
  handler run with 52 million frames completed without a failure after the fixes
  documented in the [testing report](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/testing.md).

## Building from source

Clone the three repositories side by side to build against local sources.
Use the .NET 11 SDK with the .NET 10 and 11 runtimes for the test suite.

```bash
git clone https://github.com/ZoneTree/ZoneTree.Sql.git
git clone https://github.com/PureGate/PureGate.Socket.git
git clone https://github.com/ZoneTree/ZoneTree.Sql.Server.git
cd ZoneTree.Sql.Server
dotnet build -c Release
dotnet test -c Release --no-build
```

If a sibling checkout is absent, the build uses its NuGet package.
Pass `-p:UsePackages=true` to use published packages for both dependencies.

For a standalone daemon, install the
[Native AOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites)
and publish on the target operating system. On Windows and Linux,
use `win-arm64` or `linux-arm64` for Arm64. On an Intel Mac, use `osx-x64`.

**Windows PowerShell**

```powershell
dotnet publish tools/ZoneTree.Sql.Server.Daemon -c Release -r win-x64 -o ./publish/win-x64
.\publish\win-x64\ztsqld.exe --help
```

**Linux**

```bash
dotnet publish tools/ZoneTree.Sql.Server.Daemon -c Release -r linux-x64 -o ./publish/linux-x64
./publish/linux-x64/ztsqld --help
```

**macOS on Apple Silicon**

```sh
dotnet publish tools/ZoneTree.Sql.Server.Daemon -c Release -r osx-arm64 -o ./publish/osx-arm64
./publish/osx-arm64/ztsqld --help
```

Run `python3 scripts/readme_charts.py` to regenerate the overview, query speedups
and CPU charts from the reference CSVs. The script uses the sibling ZoneTree.Sql checkout.

## Documentation and community

[Server documentation](https://zonetree.dev/docs/server/) · [SQL documentation](https://zonetree.dev/docs/sql/) · [Server guide](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md) · [Issues](https://github.com/ZoneTree/ZoneTree.Sql.Server/issues) · [Discord](https://discord.gg/d9aDtzVNNv)

## License

[MIT](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/LICENSE)
