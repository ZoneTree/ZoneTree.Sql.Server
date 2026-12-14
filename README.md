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
[ZoneTree.Sql](https://github.com/ZoneTree/ZoneTree.Sql), you can host the server
in the same process and give remote clients access to the same database.

A checkout service can record sales while a dashboard aggregates millions of rows.
Each SQL session has its own transaction and consistent view of the data. Multiple
sessions can run concurrently over one TCP connection or Unix domain socket.

The [wire protocol](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/protocol.md)
is language-independent. Today you can connect with the `ztsql` shell or use the
.NET client through its native C# API, ADO.NET or Dapper. We plan to add clients
for other languages.

[Run ztsqld](#run-ztsqld) · [.NET quick start](#quick-start) · [Performance](#performance) · [Server docs](https://zonetree.dev/docs/server/) · [SQL docs](https://zonetree.dev/docs/sql/) · [Administration](#administration)

[![On one 20-core machine, ZoneTree.Sql.Server led PostgreSQL and MySQL in all 52 median query latency comparisons, 18 reader throughput tests and three SQL dump imports.](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/docs/images/readme-overview.svg)](#performance)

Across Sakila, Northwind and Employees, ZoneTree.Sql.Server beat PostgreSQL and
MySQL on median latency for **all 26 queries**, both prepared and ad hoc. It led
at every tested reader count, reaching **894_796 employee lookups per second**.
It also loaded **3_919_015 Employees rows in 3.20 seconds**. These tests ran over
loopback TCP. The [import comparison](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-imports.md)
used SQL dumps with one `INSERT` per row.

## Quick start

Run a server and client in one .NET console app. This example starts a temporary shop on a
free loopback port, signs in as a user with write access, inserts two products in one
transaction and looks up the stock level.

Both libraries support .NET 10 and 11, trimming and Native AOT. If you already have a server, install just
[ZoneTree.Sql.Client](https://www.nuget.org/packages/ZoneTree.Sql.Client/) and
[connect to it](#connect-to-a-running-server).

```bash
dotnet new console -n Shop
cd Shop
dotnet add package ZoneTree.Sql.Server
dotnet add package ZoneTree.Sql.Client
```

Replace `Program.cs` with the following code and run `dotnet run`.

```csharp
using System.Net;
using System.Security.Cryptography;
using ZoneTree.Sql;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Server;

using var db = ZoneTreeSqlDatabase.OpenInMemory();
var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
var users = new ZoneTreeSqlUserList();
users.Set(ZoneTreeSqlServerUser.Create("app", password,
    new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Write }));

var options = new ZoneTreeSqlServerOptions { Users = users };
options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
options.Databases["shop"] = db;
await using var server = await ZoneTreeSqlServer.StartAsync(options);

var address = new ZoneTreeSqlClientConnectionStringBuilder
{
    Server = "127.0.0.1",
    Port = ((IPEndPoint)server.LocalEndPoints[0]).Port,
    Database = "shop",
    User = "app",
    Password = password
};

await using var client = await ZoneTreeSqlClient.ConnectAsync(address.ConnectionString);
await using var session = await client.OpenSessionAsync();
await session.ExecuteAsync("""
    CREATE TABLE products (
        sku TEXT PRIMARY KEY,
        stock INTEGER NOT NULL CHECK (stock >= 0),
        price DECIMAL(10, 2) NOT NULL
    )
    """);

var shipment = session.CreateBatch();
shipment.Atomic = true;
const string insert = "INSERT INTO products (sku, stock, price) VALUES (?1, ?2, ?3)";
shipment.Add(insert, "keyboard", 12, 49.90m);
shipment.Add(insert, "mouse", 8, 19.90m);
await shipment.ExecuteAsync();

await using var query = session.Prepare("SELECT stock, price FROM products WHERE sku = ?1");
query.Bind(1, "keyboard");
if (await query.StepAsync())
    Console.WriteLine($"Keyboards in stock: {query.GetInt64(0)} at {query.GetDecimal(1):F2} each");
```

The query returns 12 keyboards at 49.90 each. The server commits the whole shipment
in **one round trip**. If another writer causes a transaction conflict, the server can
retry the entire atomic batch without another client request. `MaxAttempts` defaults to 10.

The example disposes the client, server and in-memory database when the program exits.
To serve persistent data, register an open `ZoneTreeSqlDatabase` from your application
in `options.Databases`. The host owns the database and closes it after the server stops.

### ADO.NET and Dapper

Run `dotnet add package Dapper`, add `using Dapper;` at the top of `Program.cs` and
append this code. It reads the same shop through a separate session.

```csharp
await using var connection = new ZoneTreeSqlClientConnection(address.ConnectionString);
await connection.OpenAsync();
var value = await connection.QuerySingleAsync<decimal>(
    "SELECT stock * price FROM products WHERE sku = @sku",
    new { sku = "keyboard" });
Console.WriteLine($"Keyboard inventory value: {value:F2}");
```

The result is `598.80`. The provider supports commands, data readers, transactions,
`DbBatch` and cancellation. By default, ADO.NET connections with the same connection
string share a physical connection. Closing one returns its session to the pool.

## Run ztsqld

The standalone `ztsqld` daemon owns the data directory, user accounts and backups. Its native
Linux x64 and Arm64 builds run without a .NET runtime. Download the archive for your
system from [Releases](https://github.com/ZoneTree/ZoneTree.Sql.Server/releases),
[verify and extract it](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md#install-the-daemon)
or [build from source](#building-from-source).

For a foreground server, run these commands from the directory containing `ztsqld`.
The first command asks for an administrator password and creates the `main` database.

```bash
./ztsqld init --data ./data --admin admin
./ztsqld run --data ./data
```

In a second terminal, install the matching [ztsql shell](https://www.nuget.org/packages/ZoneTree.Sql.Cli/)
and sign in. The shell asks for the password.

```bash
dotnet tool install --global ZoneTree.Sql.Cli
ztsql zt://admin@127.0.0.1/main
```

Create a database and give a new user write access to it. `.set-user` prompts for the new password.

```text
CREATE DATABASE shop;
.set-user app --role shop=write
.quit
```

### Connect to a running server

Connect as the application user from the shell.

```bash
ztsql zt://app@127.0.0.1/shop "SELECT 42"
```

For a .NET application, install just the client package.

```bash
dotnet add package ZoneTree.Sql.Client
```

Supply the application password through your secret store. This standalone
example reads it from `ZTSQL_PASSWORD` and runs a parameterized query.

```csharp
using ZoneTree.Sql.Client;

var options = new ZoneTreeSqlClientOptions
{
    Host = "127.0.0.1",
    Database = "shop",
    User = "app",
    Password = Environment.GetEnvironmentVariable("ZTSQL_PASSWORD")
        ?? throw new InvalidOperationException("Set ZTSQL_PASSWORD for the app user.")
};
await using var client = await ZoneTreeSqlClient.ConnectAsync(options);
await using var session = await client.OpenSessionAsync();
Console.WriteLine(await session.ExecuteScalarAsync("SELECT ?1 + ?2", 40, 2));
```

### Import a SQL dump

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
**49 of 52 p95 latencies**. The chart covers the 24 core prepared queries. The full
report includes two more queries that fetch every column of a film.

[![Prepared query speedups against the faster of PostgreSQL and MySQL for each query, from 1.06× for a film title lookup to 8.70× for peak salary per employee.](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/docs/images/readme-queries.svg)](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-query.md#full-results)

Returning the highest salary for each of **300_024 employees** took ZoneTree.Sql.Server
**23.30 ms**, PostgreSQL 202.67 ms and MySQL 204.62 ms. A prepared film title lookup
took 10.57 µs, 11.21 µs and 20.11 µs, respectively. Small differences can vary between runs.

[All median and p95 timings](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-query.md#full-results) · [Run the comparisons](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-query.md#run-the-benchmarks)

### Concurrent readers

With 20 readers, ZoneTree.Sql.Server completed **403_140 four-table order lookups
per second**. PostgreSQL completed 203_684 and MySQL completed 49_640. Employee
lookups peaked at **894_796 queries per second** with 16 readers.

[![Queries per second across six reader counts. ZoneTree.Sql.Server led the film range, order details and employee lookups at every tested count.](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/docs/images/server-readers.svg)](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-query.md#concurrent-readers)

A [separate CPU study](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-query.md#cpu-and-memory-under-sustained-load)
compared three ways of handling local requests in ZoneTree.Sql.Server. Compared with the
background reader, the default transport reduced combined client and server CPU
time per query by **48.7%** at the median across 12 workloads. At 20 readers, it used more cores and resident memory
while completing 2.87× to 4.21× as many queries per second.

### SQL dump imports

With one `INSERT` per row, ZoneTree.Sql.Server loaded **1_224_565 rows per second**
on Employees. The time includes starting the CLI, creating tables, committing the
data and building secondary indexes.

[![SQL dump import times. ZoneTree.Sql.Server loaded Sakila in 0.245 seconds, Northwind in 0.602 seconds and Employees in 3.200 seconds.](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/docs/images/server-imports.svg)](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-imports.md)

Each engine used its own command-line client. This compares `ztsql` streaming
inserts with `psql` and `mysql` executing individual statements. PostgreSQL `COPY`,
MySQL `LOAD DATA` and multi-row inserts are outside this comparison.

[Import time, CPU, peak memory and disk](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-imports.md)

### Concurrent writes

In a [separate native API benchmark](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf.md),
16 client threads completed **174_012 transfers per second** against an in-memory
database over loopback TCP. Each transfer sent two updates as one atomic batch.
The same setup handled **187_733 individually committed inserts per second**.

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
  that session can send a statement number and new parameters. Call `ResetAsync()`
  before rebinding and stepping through the next result.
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
| Unix socket | `Unix Socket=/var/lib/ztsqld/ztsqld.sock;Database=shop;User=app` |

Add credentials with `ZoneTreeSqlClientConnectionStringBuilder`. The default `Tls=Auto`
uses full certificate verification for remote TCP. It uses plaintext on loopback
unless the client supplies a certificate. Unix sockets rely on file permissions.

[All connection string options](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md#connection-strings)

## Security

The server supports SCRAM-SHA-256 login, TLS, mutual TLS, certificate-only accounts
and Linux peer authentication on Unix sockets. A password login sends a proof and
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

A backup opens as a database. Use `zt_databases()`, `zt_users()` and `zt_grants()`
to inspect the server. `KILL SESSION` interrupts a session and rolls back its open
transaction. `SHUTDOWN` drains the server before it closes the databases.

### Running ztsqld

Use `./ztsqld install --dry-run` to preview the Linux systemd installer.
`sudo ./ztsqld install` runs the interactive wizard. For unattended installs, the
daemon accepts an administrator password file. Docker and systemd service and
socket examples are in the [deployment directory](https://github.com/ZoneTree/ZoneTree.Sql.Server/tree/main/tools/ZoneTree.Sql.Server.Daemon/deploy).

The daemon reads `ztsqld.json`, then environment variables, then command-line flags.
You can set storage and durability defaults for the server and override them for
individual databases.

[Administration commands](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md#administration) · [Configuration](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md#configuration) · [Storage settings](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md#storage-settings) · [Manage the systemd service](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md#manage-the-systemd-service)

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

To publish a native Linux x64 daemon, install the
[Native AOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites)
and run the following from the server repository. For Arm64, use `linux-arm64`.

```bash
dotnet publish tools/ZoneTree.Sql.Server.Daemon -c Release -r linux-x64 -o publish
./publish/ztsqld --help
```

Run `python3 scripts/readme_charts.py` to regenerate the overview, query speedups
and CPU charts from the reference CSVs. The script uses the sibling ZoneTree.Sql checkout.

## Documentation and community

[Server documentation](https://zonetree.dev/docs/server/) · [SQL documentation](https://zonetree.dev/docs/sql/) · [Server guide](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/server-guide.md) · [Issues](https://github.com/ZoneTree/ZoneTree.Sql.Server/issues) · [Discord](https://discord.gg/d9aDtzVNNv)

## License

[MIT](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/LICENSE)
