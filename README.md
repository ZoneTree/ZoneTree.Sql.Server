![ZoneTree.Sql.Server: high-performance SQL database server](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/docs/images/banner.png)

# ZoneTree.Sql.Server

**A high-performance relational database server with ACID transactions, concurrent SQL sessions, and a low-latency binary protocol over TCP and Unix domain sockets.**

[![NuGet Server](https://img.shields.io/nuget/v/ZoneTree.Sql.Server.svg?label=ZoneTree.Sql.Server)](https://www.nuget.org/packages/ZoneTree.Sql.Server/)
[![NuGet Client](https://img.shields.io/nuget/v/ZoneTree.Sql.Client.svg?label=ZoneTree.Sql.Client)](https://www.nuget.org/packages/ZoneTree.Sql.Client/)
[![Build and Test](https://github.com/ZoneTree/ZoneTree.Sql.Server/actions/workflows/dotnet.yml/badge.svg)](https://github.com/ZoneTree/ZoneTree.Sql.Server/actions/workflows/dotnet.yml)
![License](https://img.shields.io/badge/license-MIT-blue.svg)
![.NET](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4.svg)

ZoneTree.Sql.Server combines the [ZoneTree](https://github.com/ZoneTree/ZoneTree) storage engine, [ZoneTree.Sql](https://github.com/ZoneTree/ZoneTree.Sql) relational database engine, and [PureGate.Socket](https://github.com/PureGate/PureGate.Socket) transport. It supports multiplexed sessions, server-side prepared statements, columnar result streaming, atomic batches, and SQL-based administration.

Run it as **ztsqld**, a standalone native executable, or host it within your own application using **ZoneTree.Sql.Server**. Connect through **ZoneTree.Sql.Client**, with its native API and ADO.NET provider, or through the **ztsql** interactive shell.

- **Low latency.** A point query takes 10.8 µs at the median over a Unix socket. Prepared statements send only
  a statement identifier and parameters after the initial preparation. Results travel in columnar batches that
  the client reads in place, with streaming at the reader's pace and incremental reads of large values.
- **SQL and transactions.** SQLite-style SQL, strict column types, and ACID transactions with serializable isolation
  by default, powered by ZoneTree.Sql.
- **Atomic batches in one round trip.** Execute multiple statements as a single transaction, with automatic
  server-side retries on transaction conflicts.
- **Many sessions, one connection.** Multiplexed connections allow clients to run concurrent sessions without an
  external connection pooler.
- **Secure by default.** SCRAM-SHA-256 authentication, TLS and mutual TLS, certificate-bound users, per-database
  roles, and no non-loopback network exposure without authentication and TLS unless explicitly allowed.
- **SQL administration.** `CREATE DATABASE`, `CREATE USER`, `GRANT`, `BACKUP DATABASE`, `KILL`,
  `SHUTDOWN`, and live views such as `zt_sessions()`, from any client.
- **Deployment and operations.** A standalone native executable, interactive systemd installer, Docker sample, graceful shutdown,
  metrics, slow-statement logging, and configurable database storage settings.

## Performance

Compare ZoneTree.Sql.Server with PostgreSQL and MySQL on Sakila, Northwind and Employees.
The [SQL import report](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-imports.md)
covers elapsed time, memory and disk usage. The
[query report](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf-query.md)
covers prepared and ad hoc latency and throughput with up to 20 concurrent readers.

The separate native API benchmarks below use .NET 11 Release Native AOT on one machine.

| Workload | Result | Setup |
| --- | --- | --- |
| Point query by key | 76_000 queries/s; 10.8 µs median | 1 client thread, Unix socket, pinned to performance cores |
| Range query, 50 rows | 28_000 queries/s; 30.7 µs median | 1 client thread, Unix socket, pinned to performance cores |
| Table scan | 12 million rows/s | 1 client thread, Unix socket, pinned to performance cores |
| Point query by key | 75_000 queries/s; p99 17 µs | 1 client thread, TCP with inline completions, pinned to performance cores |
| Point query by key | 276_000 queries/s | 16 client threads, TCP |
| Transfer: an atomic batch of two updates | 174_000 transactions/s | 16 client threads, TCP |

The methods, the full tables and how to run the benchmarks are in
[perf.md](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf.md).

## Install

The client, for applications that connect to a server:

```bash
dotnet add package ZoneTree.Sql.Client
```

The server library, to serve databases from your own process:

```bash
dotnet add package ZoneTree.Sql.Server
```

The `ztsql` shell, which works with local databases and with servers:

```bash
dotnet tool install -g ZoneTree.Sql.Cli
```

**ztsqld**, the daemon, is a native executable that needs no .NET. The
[releases](https://github.com/ZoneTree/ZoneTree.Sql.Server/releases) have it for Linux x64 and Arm64 (glibc 2.39 or
later, as on Ubuntu 24.04 or Debian 13), with sample systemd units and a checksum file. Set `ZTSQLD_VERSION`
to the release number without the leading `v`. Use `linux-arm64` for Arm64.

```bash
export ZTSQLD_VERSION=1.0.4
ZTSQLD_PLATFORM=linux-x64
release="https://github.com/ZoneTree/ZoneTree.Sql.Server/releases/download/v${ZTSQLD_VERSION}"
archive="ztsqld-${ZTSQLD_VERSION}-${ZTSQLD_PLATFORM}.tar.gz"
checksums="ztsqld-${ZTSQLD_VERSION}-SHA256SUMS.txt"

wget -O "$archive" "$release/$archive" &&
  wget -O "$checksums" "$release/$checksums" &&
  sha256sum --check --ignore-missing "$checksums" &&
  tar -xzf "$archive"
```

On a Linux host with systemd, run the installer. If you are building from source,
[publish the native executable](#building-from-source) first.

```bash
sudo ./ztsqld install
ztsql zt://admin@localhost/main
```

Try `./ztsqld install --dry-run` to preview the wizard without root or a password.
To install just the executable, use `sudo install ztsqld /usr/local/bin/`.
See [Manage the systemd service](#manage-the-systemd-service) for unattended setup and upgrades.

Elsewhere, build it from source (see [Building from source](#building-from-source)), or build its container image
with the [Dockerfile](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/tools/ZoneTree.Sql.Server.Daemon/deploy/Dockerfile).

The libraries target .NET 10 and 11, and are AOT-compatible and trimmable.

## Quick start

### Run a server

Use `./ztsqld --help` for commands and `./ztsqld <command> --help` for options and examples.

If you installed the service above, skip to connecting. For a foreground server, run the extracted executable
from the terminal with a data directory you own.

```bash
./ztsqld init --data ./data --admin admin   # asks for the password, or reads ZTSQLD_ADMIN_PASSWORD
./ztsqld run --data ./data                  # listens on 127.0.0.1:9663 and a Unix socket in the data root
```

`init` creates the data root with its users and a database named `main`, and writes a `ztsqld.json` to edit. Then
connect as the administrator and create the application database and user:

```bash
ztsql zt://admin@localhost/main
```

Generate a password verifier with the `.verifier` command in ztsql, then substitute its output below.

```sql
CREATE DATABASE shop;
CREATE USER app PASSWORD 'SCRAM-SHA-256$4096:...';   -- a verifier from ztsql's .verifier, never the password
GRANT WRITE ON DATABASE shop TO app;
```

### Connect from .NET

```csharp
using ZoneTree.Sql.Client;

await using var client = await ZoneTreeSqlClient.ConnectAsync("Server=localhost;Database=shop;User=app;Password=...");
await using var session = await client.OpenSessionAsync();

await session.ExecuteAsync("CREATE TABLE products (name TEXT, price DECIMAL(10, 2))");
await session.ExecuteAsync("INSERT INTO products VALUES (?1, ?2)", "Keyboard", 49.90m);

var query = session.Prepare("SELECT name, price FROM products WHERE price < ?1 ORDER BY name");
query.Bind(1, 100m);
while (await query.StepAsync())
    Console.WriteLine($"{query.GetString(0)}: {query.GetDecimal(1)}");
```

The native API mirrors ZoneTree.Sql's embedded one: typed binders and getters that do not box, `GetUtf8` to read
text without making a string, and errors as `ZoneTreeSqlException` with the engine's codes.

### ADO.NET and Dapper

```csharp
using Dapper;
using ZoneTree.Sql.Client;

await using var connection = new ZoneTreeSqlClientConnection("Server=localhost;Database=shop;User=app;Password=...");
await connection.OpenAsync();
var cheap = await connection.QueryAsync<Product>("SELECT name, price FROM products WHERE price < @max", new { max = 30m });
```

`ZoneTreeSqlClientConnection`, `ZoneTreeSqlClientCommand`, `ZoneTreeSqlClientDataReader` and the rest behave like
ZoneTree.Sql's own ADO.NET provider, with the same parameters, values, transactions and errors. Connections with the
same connection string share one connection to the server, and a closed connection's session returns to a pool. A
command created per call, as Dapper creates them, still sends only its statement's number and parameters after the
first time.

### A transaction in one round trip

```csharp
var transfer = session.CreateBatch();
transfer.Atomic = true;
transfer.Add("UPDATE accounts SET balance = balance - ?1 WHERE id = ?2", 25, 1);
transfer.Add("UPDATE accounts SET balance = balance + ?1 WHERE id = ?2", 25, 2);
await transfer.ExecuteAsync();   // one transaction; the server retries it on a conflict
```

An ADO.NET `DbBatch` does the same, with `Atomic` on the batch.

### Host the server in your application

```csharp
using System.Net;
using ZoneTree.Sql;
using ZoneTree.Sql.Server;

using var db = ZoneTreeSqlDatabase.Open("data/shop");

var options = new ZoneTreeSqlServerOptions();
options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 9663));
options.Databases["shop"] = db;
await using var server = await ZoneTreeSqlServer.StartAsync(options);
```

An application can serve the database it already has open, with its own functions and collations, to tools and
other processes. Users, TLS, limits and the administration host are options of `ZoneTreeSqlServerOptions`.

## Connection strings

| Key | Meaning | Default |
| --- | --- | --- |
| `Server` | Host name or address; `host:port` sets the port; a path starting with `/` is a Unix socket | `localhost` |
| `Port` | TCP port | `9663` |
| `Unix Socket` | Path of the server's Unix socket, instead of TCP | |
| `Database` | The database sessions open | The server's default |
| `User`, `Password` | Credentials; the password is used for SCRAM-SHA-256 and never sent | |
| `Tls` | `Auto`, `Disable`, `Require`, `VerifyCA` or `VerifyFull` | `Auto` |
| `Tls Root Certificate` | A certificate file (PEM or DER) trusted as a root besides the system's | |
| `Tls Client Certificate` | The client's certificate and key: a PFX file, or a PEM file | |
| `Tls Client Key` | The PEM key of a PEM client certificate, when it is in a file of its own | |
| `Tls Client Certificate Password` | The password of a PFX file or of an encrypted PEM key | |
| `Application Name` | A name administrators see for the connection's sessions | |
| `Read Only` | Sessions open read-only | `false` |
| `Command Timeout` | Seconds each step of a command may take; `0` for no limit | `30` |
| `Connect Timeout` | Seconds connecting may take, and how long an open waits for a pooled session | `15` |
| `Fetch Size` | The most bytes of rows a statement's response carries; `0` leaves it to the server | `0` |
| `Pooling` | Closed connections' sessions return to a pool | `true` |
| `Max Sessions` | The most sessions a connection string's pool holds | `100` |

`Tls=Auto` uses no TLS on loopback and Unix sockets and `VerifyFull` everywhere else; with a client certificate it
uses TLS on loopback too.

## Security

| Feature | What it does |
| --- | --- |
| **Users** | Log in with SCRAM-SHA-256 during the connection handshake. The server stores salted keys only, never a password, and the client refuses a server that cannot prove it holds the user's credential. |
| **Roles per database** | `Read` (read-only sessions), `Write` (queries, DML and DDL, without database-wide settings or access to the server's files) and `Owner` (database-wide settings too). Administrators own every database and run the administration. |
| **TLS** | On TCP endpoints, with the server's certificate. Unix sockets are protected by their file permissions. |
| **Mutual TLS** | `VerifyCA` requires a client certificate signed by the authorities you trust; `VerifyFull` also requires that it names the user (a DNS subject alternative name, or else the common name). A user with a password then needs both. |
| **Certificate-only users** | Log in with their certificate alone, through a `VerifyFull` endpoint only; anywhere else their login fails like a wrong password. |
| **Peer logins** | On Linux, a Unix socket client may log in as the user named like its operating system user, without a password. |
| **Login backoff** | After a wrong password, further attempts for that user name take turns 250 ms apart, doubling to 2 s, however many connections try. |
| **Safe defaults** | A server without users, or without TLS, refuses addresses other than loopback unless explicitly allowed (`AllowUnauthenticatedNetworkAccess`, `AllowPlaintextNetworkAccess`). |

Revocation of client certificates is not checked: remove the user, or replace the authority. The memory and
parallelism caps you set hold for every role.

```csharp
var users = new ZoneTreeSqlUserList();
users.Set(ZoneTreeSqlServerUser.Create("app", password, new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Write }));
users.Set(ZoneTreeSqlServerUser.CreateForCertificate("reports", new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Read }));
options.Users = users;
options.TlsCertificate = certificate;
options.TlsClientCertificateMode = ZoneTreeSqlClientCertificateMode.VerifyFull;
options.TlsClientCertificateRoots.Add(clientAuthority);
```

A client with a certificate: `Server=db.example.com;Database=shop;User=reports;Tls Client Certificate=reports.pfx`.

## Administration

### With SQL

An administrator runs these from a session on any database, through any client: the native API, ADO.NET, Dapper
or ztsql.

```sql
CREATE DATABASE IF NOT EXISTS shop;                   -- add SINGLE FILE for a database in one file
DROP DATABASE IF EXISTS archive;
BACKUP DATABASE shop TO 'nightly' AS SINGLE FILE;     -- online; returns where the backup is

CREATE USER app PASSWORD 'SCRAM-SHA-256$4096:...';    -- add ADMIN for an administrator
CREATE USER reports WITH CERTIFICATE;                 -- logs in with its client certificate alone
ALTER USER app PASSWORD 'SCRAM-SHA-256$4096:...';     -- or WITH CERTIFICATE, ADMIN, NOADMIN
DROP USER IF EXISTS intern;

GRANT WRITE ON DATABASE shop TO app;                  -- READ, WRITE or OWNER; or ON ALL DATABASES
REVOKE ON DATABASE shop FROM app;

KILL 42;                                              -- or KILL SESSION 42; interrupts its statement, rolls back its transaction
SHUTDOWN WITH TIMEOUT 30;                             -- drains the server; returns the sessions it interrupted

SELECT * FROM zt_databases();                         -- name, sessions
SELECT * FROM zt_users();                             -- name, admin, login
SELECT * FROM zt_grants();                            -- user, database, role
SELECT id, user, statement, statement_ms FROM zt_sessions() WHERE running ORDER BY statement_ms DESC;
```

- **Passwords never reach the server.** `PASSWORD` takes a SCRAM-SHA-256 verifier in PostgreSQL's format, which the
  client computes: `ZoneTreeSqlClientAdmin.CreatePasswordVerifier(password)`, or `.verifier` in ztsql. Anything else
  is refused. The session list and the slow-statement log mask the `PASSWORD` string.
- **Parameters work** for `PASSWORD`, `TO`, `KILL` and `WITH TIMEOUT`, so a verifier need not appear in the
  statement text: `connection.ExecuteAsync("CREATE USER app PASSWORD @verifier", new { verifier })`.
- **Administrators only.** Anyone else gets an `Auth` error, for the statements and the `zt_` functions alike.
- **Outside transactions.** Nothing can roll these statements back, so they fail inside an explicit transaction or
  an atomic batch.
- **Nothing waits for itself.** A session cannot drop its own database, kill itself, or drop the user it is logged
  in as. `SHUTDOWN` drains every other session, replies, then ends its own; ztsqld exits after a drain, and can
  close the connection before the reply arrives.
- `zt_sessions()` has `id`, `user`, `database`, `application`, `client`, `age_ms`, `transaction_ms`, `statement`,
  `statement_ms`, `cursors`, `in_transaction`, `read_only` and `running`. Like the other `zt_` functions, its rows
  filter, sort and join like any table's.

### With the client API

```csharp
await using var admin = await ZoneTreeSqlClient.ConnectAsync("Unix Socket=/var/lib/ztsqld/ztsqld.sock;User=admin;Password=...");
await admin.Admin.CreateDatabaseAsync("shop");
await admin.Admin.SetUserAsync("app", password, isAdmin: false,
    new Dictionary<string, ZoneTreeSqlClientRole> { ["shop"] = ZoneTreeSqlClientRole.Write });
foreach (var s in await admin.Admin.ListSessionsAsync())
    Console.WriteLine($"{s.Id} {s.User} {s.Database} {s.Statement}");
await admin.Admin.KillSessionAsync(42);
var location = await admin.Admin.BackupDatabaseAsync("shop");
await admin.Admin.DrainAsync(TimeSpan.FromSeconds(30));
```

### With ztsql

Connected to a server, ztsql runs SQL as it does locally and adds administration commands: `.databases`, `.use`,
`.create-database`, `.drop-database`, `.users`, `.set-user`, `.remove-user`, `.verifier`, `.sessions`, `.kill` and
`.drain`. It connects with `ztsql zt://user@host/database`,
`ztsql "zt+unix://user@/path/to/socket?database=name"` or `ztsql --server "<connection string>"`, and reads the
password from `ZTSQL_PASSWORD` or asks for it.

## Running ztsqld

### The data root

```
/var/lib/ztsqld/
  databases/<name>        a database in a directory
  databases/<name>.ztdb   a database in one file
  backups/                backups, which open as databases
  _system/                users and their roles, readable by the daemon's user only
  temp/                   spill files of single-file databases
  ztsqld.json             the configuration
```

ztsqld serves every database under `databases/`. Databases created with `CREATE DATABASE` appear there, and a
database copied there is served at the next start.

### Configuration

Settings come from `ztsqld.json`, then `ZTSQLD_*` environment variables, then command-line flags, each overriding
the one before. `ztsqld run --help` lists the settings. The file accepts comments and trailing commas, and refuses unknown
keys, so a misspelled setting stops the start.

New files from `init` and `install` include a `$schema` link for editor completion and validation. Add the same
line to an existing file to use the [JSON Schema](schemas/ztsqld.schema.json). The daemon ignores this
optional metadata and never downloads the schema.

```json
{
  "$schema": "https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/schemas/ztsqld.schema.json",
  "dataRoot": "/var/lib/ztsqld",
  "listen": ["0.0.0.0:9663", "unix:/var/lib/ztsqld/ztsqld.sock"],
  "tls": { "certificate": "/etc/ztsqld/server.crt", "key": "/etc/ztsqld/server.key" },
  "slowStatementMs": 100,
  "storage": {
    "synchronous": "normal",
    "rowCacheSize": 262144
  },
  "databases": {
    "billing": { "synchronous": "full" }
  }
}
```

| ztsqld.json | Environment | Flag | Default |
| --- | --- | --- | --- |
| `dataRoot` | `ZTSQLD_DATA_ROOT` | `--data` | |
| `listen` | `ZTSQLD_LISTEN` | `--listen` | `127.0.0.1:9663` |
| `tls.pfx`, `tls.password` | `ZTSQLD_TLS_PFX`, `ZTSQLD_TLS_PASSWORD` | `--tls-pfx`, `--tls-password` | |
| `tls.certificate`, `tls.key` | `ZTSQLD_TLS_CERTIFICATE`, `ZTSQLD_TLS_KEY` | `--tls-certificate`, `--tls-key` | |
| `tls.clientCertificates` | `ZTSQLD_TLS_CLIENT_CERTIFICATES` | `--tls-client-certificates` | `none` |
| `tls.clientCa` | `ZTSQLD_TLS_CLIENT_CA` | `--tls-client-ca` | |
| `maxConnections` | `ZTSQLD_MAX_CONNECTIONS` | `--max-connections` | `1024` |
| `maxActiveSessionsPerConnection` | `ZTSQLD_MAX_ACTIVE_SESSIONS_PER_CONNECTION` | `--max-active-sessions-per-connection` | `256` |
| `maxQueryMemoryLimit` | `ZTSQLD_MAX_QUERY_MEMORY_LIMIT` | `--max-query-memory-limit` | No cap |
| `maxDegreeOfParallelism` | `ZTSQLD_MAX_DEGREE_OF_PARALLELISM` | `--max-degree-of-parallelism` | No cap |
| `allowPlaintextNetworkAccess` | `ZTSQLD_ALLOW_PLAINTEXT_NETWORK_ACCESS` | `--allow-plaintext-network-access` | `false` |
| `unixPeerLogins` | `ZTSQLD_UNIX_PEER_LOGINS` | `--unix-peer-logins` | `false` |
| `drainTimeoutSeconds` | `ZTSQLD_DRAIN_TIMEOUT` | `--drain-timeout` | `30` |
| `slowStatementMs` | `ZTSQLD_SLOW_STATEMENT_MS` | `--slow-statement-ms` | Off |

- **Endpoints** are `host:port` (the host an IP address, `localhost` or `*`) or `unix:/path`. A network address
  other than loopback needs TLS, or `allowPlaintextNetworkAccess`.
- **Client certificates** are `none`, `verify-ca` or `verify-full`, and need `tls.clientCa`, the PEM file of the
  authorities that sign them.
- **Sizes** are bytes, as a number or with a unit: `"64MiB"`.

### Storage settings

`storage` sets ZoneTree.Sql's storage options for every database ztsqld serves, and `databases.<name>` overrides them
for one database. A setting given by neither keeps ZoneTree.Sql's default. A database takes its settings when it
opens, so changes apply at the next start. Each `storage` setting also has an environment variable and a flag:
`rowCacheSize` is `ZTSQLD_STORAGE_ROW_CACHE_SIZE` and `--storage-row-cache-size`.

| Setting | Default | What it controls |
| --- | --- | --- |
| `synchronous` | `normal` | How commits wait for the disk. `off`: a crash may lose the latest commits. `normal`: commits survive a process crash. `full`: commits survive a power loss. |
| `autoSyncIntervalMs` | `0` | Periodic syncs of the write-ahead log, bounding what a power loss can take under `normal`; `0` for none |
| `checkpointIntervalSeconds` | `3600` | How often the records held in memory move to disk, so a database that writes little neither keeps them in memory nor makes a restart replay a long log; `0` turns it off |
| `writeConcurrency` | `optimistic` | `optimistic`: writers run in parallel and a conflict is a retryable error. `serialized`: one writer at a time. |
| `busyTimeoutMs` | `5000` | How long a writer waits for another |
| `mutableSegmentMaxItemCount` | `1000000` | Records held in the in-memory segment before it moves toward disk |
| `sparseArrayStepSize` | `64` | Every n-th disk record is kept in memory to narrow searches; smaller is faster and uses more memory |
| `compressDiskSegments` | `true` | Zstd compression of disk segments; off reads faster and uses more disk |
| `compressionBlockSize` | `4MiB` | The size of a compressed block, 1 MiB to 64 MiB |
| `keyCacheSize`, `valueCacheSize` | `1024` | Cache slots per disk segment part |
| `rowCacheSize` | `65536` | Rows and index entries kept for reads by key; `0` turns it off |
| `scanCacheBudget` | No limit | Bytes a table scan reads through the block cache; `0` caches nothing for scans |
| `ingestLargeTransactions` | `true` | Large inserts merge straight into disk segments at commit |
| `outOfRowThreshold` | `4096` | The longest TEXT or BLOB value, in bytes, kept inside its row |
| `parallelScanThreshold` | `100000` | Records a scan must span before it runs in parallel |
| `planBufferLimit` | `16MiB` | The most memory a statement's plan keeps in its batches between executions. A larger plan, such as a join of dozens of tables, is released after it runs and planned again next time. `0` keeps every plan. |

New records collect in memory, logged to the write-ahead log, until 1 million of them (`mutableSegmentMaxItemCount`)
or a checkpoint moves them to disk. Besides the periodic checkpoint, `PRAGMA wal_checkpoint` starts one at once and
`PRAGMA wal_checkpoint(FULL)` waits for it; on a server with users, it needs the Owner role.

A database in one file also takes `singleFile` settings for its container, such as
`"singleFile": { "journalSize": "4MiB" }` (`ZTSQLD_STORAGE_SINGLE_FILE_JOURNAL_SIZE`):

| Setting | Default | What it controls |
| --- | --- | --- |
| `maximumExtentSize` | `4MiB` | The largest extent a file gets at once; a multiple of 4096 |
| `journalSize` | `1MiB` | The journal of a new container; a multiple of 4096 from 64 KiB to 1 GiB |
| `rangeSyncLimit` | `1MiB` | The most unsynced data of one file a sync writes back on its own |
| `wholeSyncThreshold` | `256KiB` | Below this much unsynced data elsewhere, a sync covers the whole container; negative for never |
| `truncateThreshold` | `16MiB` | The free tail at which the file is truncated |
| `maximumPreallocation` | `256MiB` | The most space allocated ahead of use; a multiple of 4096, `0` for none |
| `punchThreshold` | `0` | Freed extents at least this large are punched out of the file; `0` for never |

### Manage the systemd service

Run `sudo ./ztsqld install` for the wizard or `./ztsqld install --help` for all options.
For unattended setup, supply the administrator password in a protected file.

```bash
sudo ./ztsqld install --non-interactive --admin-password-file /run/secrets/ztsqld_password
ztsqld status
ztsqld logs --follow
sudo ztsqld restart
```

Back up your data and run `sudo ./ztsqld upgrade` from the new release to upgrade.
`sudo ztsqld uninstall` removes the service and keeps your data, configuration and service account.

### systemd, Docker and shutdown

Samples of a systemd unit, a socket unit and a Dockerfile are in
[tools/ZoneTree.Sql.Server.Daemon/deploy](https://github.com/ZoneTree/ZoneTree.Sql.Server/tree/main/tools/ZoneTree.Sql.Server.Daemon/deploy);
the release archives include the two units. Under systemd, ztsqld reports readiness and accepts socket-activated
sockets.

`SIGTERM`, `SHUTDOWN` or an administrator's drain stops ztsqld gracefully: it accepts no new connections or
sessions, lets running statements and transactions finish within the drain timeout, rolls back the rest,
checkpoints and closes the databases, and exits with 0.

### Tuning a host for latency

For bursts of short calls over plain loopback TCP, the client can read replies on the synchronous calling
thread and the server can temporarily use a dedicated thread for the connection. At low concurrency the
two ends briefly poll for data to reduce wake-up latency. This can use more CPU. Polling backs off for
slower replies and higher concurrency. Idle connections, TLS and Unix sockets use asynchronous reads.

- **Deep CPU idle states** can take up to a millisecond to wake from, and a request that wakes a sleeping core waits
  for it. On the machine in [perf.md](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf.md), they
  moved a range query's p99 from about 100 µs to 500 µs. Cap them as you would for any database: a
  `latency-performance` tuned profile, `cpupower idle-set`, or a PM QoS request through `/dev/cpu_dma_latency`.
- **Inline socket completions** (`DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=1`) complete TCP reads and writes on
  .NET's socket threads instead of the thread pool. A point query over TCP ran about 15% faster, with p99 down from
  about 40 µs to 17 µs. Those threads are few, and with TLS they also decrypt, so measure under your own load. Unix
  sockets do not need it.

## Observability

- **Metrics** are published under the meter `ZoneTree.Sql.Server`, beside PureGate.Socket's `PureGate.Socket`:
  execute durations, statements, errors by code, rows sent, connections, sessions, open transactions and the age of
  the oldest. Collect them with OpenTelemetry (`AddMeter("ZoneTree.Sql.Server")`) or
  `dotnet-counters monitor --counters ZoneTree.Sql.Server`. Nothing is measured until a listener subscribes.
- **The slow-statement log** reports each request that runs longer than a threshold, with its session, user,
  client address, database, SQL, duration, rows and error (`slowStatementMs` in ztsqld; `SlowStatementThreshold` and
  `SlowStatementLog` in the library).
- **Sessions** are listed live, with what each one runs and for how long, by `zt_sessions()`, `.sessions` in ztsql
  and `ListSessionsAsync`.

## Correctness

- **SQL result parity.** Running SQLite's sqllogictest corpus (5.9 million records) through the server produces
  byte-identical results to running it directly through ZoneTree.Sql, including with every value stored out of row
  and every result streamed a row at a time. This measures server-to-engine parity, not SQLite compatibility.
- **Transaction and crash recovery.** Chaos tests cut connections and kill sessions during money transfers; crash
  tests kill ztsqld with `SIGKILL` mid-commit. Every acknowledged transfer in these tests is present exactly once
  after recovery.
- **Protocol robustness.** The protocol fuzzer has exercised more than 200 million malformed and valid frames,
  both at the request handler and over sockets.

The tools, their options and their results are in
[testing.md](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/testing.md).

## Documentation

- [protocol.md](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/protocol.md): the wire protocol, and
  how it stays compatible across releases.
- [perf.md](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/perf.md): benchmarks and measurements.
- [testing.md](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/testing.md): how correctness is
  checked.
- [plan.md](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/docs/plan.md): the design and the decisions
  behind it.
- [ZoneTree.Sql](https://github.com/ZoneTree/ZoneTree.Sql): the SQL dialect, types, and the ztsql shell.

## Building from source

```bash
git clone https://github.com/ZoneTree/ZoneTree.Sql.Server.git
cd ZoneTree.Sql.Server
dotnet build -c Release
dotnet test -c Release
```

The build uses the ZoneTree.Sql and PureGate.Socket packages, or their sources when the repositories are cloned next
to this one (`../ZoneTree.Sql`, `../PureGate.Socket`); `-p:UsePackages=true` forces the packages.

For service installation, publish the standalone native executable. On Linux, Native AOT needs `clang`
and `zlib1g-dev`. From the repository root, run

```bash
cd tools/ZoneTree.Sql.Server.Daemon
dotnet publish -c Release -r linux-x64
sudo ./bin/Release/net11.0/linux-x64/publish/ztsqld install
```

For Arm64, replace `linux-x64` with `linux-arm64`. Both `publish/` and `native/` contain the standalone executable.

## License

[MIT](https://github.com/ZoneTree/ZoneTree.Sql.Server/blob/main/LICENSE)
