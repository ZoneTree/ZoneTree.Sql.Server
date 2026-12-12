![ZoneTree.Sql.Server: high-performance SQL database server](https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/docs/images/banner.png)

# ZoneTree.Sql.Server

**A server for [ZoneTree.Sql](https://github.com/ZoneTree/ZoneTree.Sql) databases: the same SQL, types and
transactions, from any number of processes, over TCP or a Unix socket.**

![License](https://img.shields.io/badge/license-MIT-blue.svg)
![.NET](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4.svg)

ZoneTree.Sql runs inside one process: the first process to open a database locks it, and the transaction state
lives in that process's memory. ZoneTree.Sql.Server is that process, serving sessions to others. It runs on
[PureGate.Socket](https://github.com/PureGate/PureGate.Socket), so one connection carries any number of
sessions, and the client needs no connection pooler.

- **Embedded semantics:** a statement returns the same rows, types and errors through the server as embedded.
- **Fast paths:** a repeated statement sends its number and its parameters, not its text; a point query is one
  frame each way; results travel in columnar batches that the client reads in place; a large result streams at
  the reader's pace; a large value is read from the server only when, and as far as, the reader asks for it.
- **Round trips:** a batch of statements runs in one, and an atomic batch runs as one transaction that the server
  retries on conflicts, so a short transaction costs one round trip.
- **Serve the database you have open:** the server is a library, so an application can serve its own database,
  with its own functions and collations, to tools and other processes.

Status: in development; see [docs/plan.md](docs/plan.md).

## Quick start

### Serve a database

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

### Connect

```csharp
using ZoneTree.Sql.Client;

await using var client = await ZoneTreeSqlClient.ConnectAsync("Server=localhost;Database=shop");
await using var session = await client.OpenSessionAsync();

await session.ExecuteAsync("INSERT INTO products (name, price) VALUES (?1, ?2)", "Keyboard", 49.90m);

var query = session.Prepare("SELECT name, price FROM products WHERE price < ?1 ORDER BY name");
query.Bind(1, 30m);
while (await query.StepAsync())
    Console.WriteLine($"{query.GetString(0)}: {query.GetDecimal(1)}");
```

The client's statements are shaped like ZoneTree.Sql's native ones: typed binders and getters that do not box,
`GetUtf8` that reads text without making a string, and errors as `ZoneTreeSqlException` with the engine's codes.

### One round trip for a transaction

```csharp
var transfer = session.CreateBatch();
transfer.Atomic = true;
transfer.Add("UPDATE accounts SET balance = balance - ?1 WHERE id = ?2", 25, 1);
transfer.Add("UPDATE accounts SET balance = balance + ?1 WHERE id = ?2", 25, 2);
await transfer.ExecuteAsync();   // the server retries it if it conflicts
```

### ADO.NET and Dapper

```csharp
using Dapper;
using ZoneTree.Sql.Client;

await using var connection = new ZoneTreeSqlClientConnection("Server=localhost;Database=shop");
await connection.OpenAsync();
var cheap = await connection.QueryAsync<Product>("SELECT name, price FROM products WHERE price < @max", new { max = 30m });
```

`ZoneTreeSqlClientConnection`, `ZoneTreeSqlClientCommand`, `ZoneTreeSqlClientDataReader` and the rest behave as
ZoneTree.Sql's own ADO.NET provider: the same parameters, values, transactions and errors. Connections with the same
connection string share one connection to the server; a closed connection's session goes back to a pool and is reset
on the server with its next request (`Pooling`, `Max Sessions`). A command made per call, as Dapper makes them, sends
its statement's number and parameters, not its text; a `DbBatch` runs in one round trip, and with `Atomic` as one
transaction that the server retries on conflicts.

## Security

```csharp
var users = new ZoneTreeSqlUserList();
users.Set(ZoneTreeSqlServerUser.Create("app", password, new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Write }));
users.Set(ZoneTreeSqlServerUser.CreateForCertificate("reports", new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Read }));
options.Users = users;
options.TlsCertificate = certificate;   // TLS on TCP endpoints
options.TlsClientCertificateMode = ZoneTreeSqlClientCertificateMode.VerifyFull;   // mutual TLS, users bound to certificates
options.TlsClientCertificateRoots.Add(clientAuthority);
```

- **Users** authenticate with SCRAM-SHA-256 in the connection's handshake: the password never travels, the server
  stores salted keys only, and the client refuses a server that cannot prove it holds the user's credential.
- **Roles per database:** `Read` (a read-only session), `Write` (no settings of the whole database, no access to the
  server's files), `Owner` (the database's settings too); administrators own every database. The server's caps on
  memory and parallelism hold for every role.
- **TLS** on TCP endpoints with `TlsCertificate`; the client's `Tls` key is `Auto` (no TLS on loopback and Unix
  sockets, `VerifyFull` elsewhere), `Disable`, `Require`, `VerifyCA` or `VerifyFull`, with `Tls Root Certificate` for a
  private authority.
- **Mutual TLS:** `TlsClientCertificateMode` `VerifyCA` requires a client certificate for client authentication,
  unexpired, that `TlsClientCertificateRoots` sign (required: the system's store is not trusted for clients); `VerifyFull` requires
  too that it names the user: a DNS subject alternative name, or without one the common name, equal to the user's
  name exactly. A user with a password then needs both. A client without such a certificate fails in the TLS
  handshake, before anything reaches the server, with a `Connection` error; a certificate that names another user
  fails the login with `Perm`. Revocation is not checked: remove the user, or replace the authority. Unix sockets
  carry no TLS and ask for no certificate.
- **Certificate-only users** (`CreateForCertificate`, as PostgreSQL's `cert`) have no password and log in with the
  certificate alone, only through a `VerifyFull` endpoint. Anywhere else, as on a TCP endpoint that does not bind
  users, their login fails like a wrong password, so no setting lets one be claimed without its certificate; and a
  user with a password needs it, whatever the client sends, except through peer logins.
- **Peer logins** (`UnixPeerLogins`, Linux, as PostgreSQL's `peer`): on Unix sockets the kernel tells the server
  which operating system user runs the client, and a connection logs in only as the user of that name, without a
  password (a password given is checked too). TCP endpoints are not affected.
- **Failed logins back off** per user name, known or not: after a wrong password, the name's next attempts take
  turns 250 ms apart, doubling to 2 s, so many connections guess no faster than one; a right password clears it.
- **Secure by default:** a server without users, or without TLS, refuses network addresses other than loopback
  unless told otherwise (`AllowUnauthenticatedNetworkAccess`, `AllowPlaintextNetworkAccess`).

Connection strings: `Server=db.example.com;Database=shop;User=app;Password=...;Tls=VerifyFull`, and with a client
certificate, a PFX (`Tls Client Certificate=reports.pfx;Tls Client Certificate Password=...`) or PEM files
(`Tls Client Certificate=reports.crt;Tls Client Key=reports.key`, the key encrypted with `Tls Client Certificate
Password` or not): `Server=db.example.com;Database=shop;User=reports;Tls Client Certificate=reports.pfx`. A client with
a certificate uses TLS on loopback too under `Auto`.

## The daemon: ztsqld

`ztsqld` is one native executable that serves every database of a data root (`databases/<name>` directories and
`<name>.ztdb` files) to the users of its `_system` database.

```bash
ztsqld init --data /var/lib/ztsqld --admin admin   # the password from ZTSQLD_ADMIN_PASSWORD, or typed
ztsqld run --data /var/lib/ztsqld                  # reads the ztsqld.json init wrote
ztsql zt://admin@localhost/main                    # main, which init made: CREATE DATABASE and the rest from here
```

Settings come from `ztsqld.json`, then `ZTSQLD_*` environment variables, then flags (`ztsqld --help`): the data
root, the endpoints (`"127.0.0.1:9663"`, `"unix:/run/ztsqld/ztsqld.sock"`), TLS (a PFX, or PEM certificate and key;
client certificates with `tls.clientCertificates`, `none`, `verify-ca` or `verify-full`, and `tls.clientCa`, the PEM
file of the authorities that sign them, which they require), connection and session limits, the caps on query memory and parallelism,
the drain timeout, and `slowStatementMs`, which logs each request that runs longer, with its SQL (off by default). Under systemd it reports readiness and takes socket-activated sockets; SIGTERM drains it: no
new connections or sessions, running statements and transactions finish within the drain timeout, the rest roll back, and the
databases are checkpointed and closed. `_system` keeps each user's SCRAM keys (never a password), or none for a
certificate-only user, in a directory only the daemon's user may open (0700).
Samples of a systemd unit and socket and a Dockerfile are in
[tools/ZoneTree.Sql.Server.Daemon/deploy](tools/ZoneTree.Sql.Server.Daemon/deploy).

### Tuning a host for latency

- **Deep idle states.** A core in a deep C-state takes hundreds of microseconds to a millisecond to wake, and a
  request that wakes a thread on one waits for it: on the CPU of docs/perf.md, a range query's p99 went from about
  100 µs to 500 µs with six of eight cores idle. A latency-sensitive host caps them, as for any database: a
  `latency-performance` tuned profile, `cpupower idle-set -d <state>`, or a PM QoS request through
  `/dev/cpu_dma_latency`.
- **Inline socket completions.** .NET completes a TCP socket's reads and writes on the thread pool;
  `DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=1` completes them on the socket engine's threads, one hop less per
  message: a point query over TCP ran about 15% faster, with p99 from about 40 µs to 17 µs. The socket engine's
  threads are few, and with TLS they would decrypt too, so measure under your own load before setting it. Unix
  sockets need neither: PureGate.Socket completes them in place.

## Administration

An administrator manages a running server through the client:

```csharp
await using var client = await ZoneTreeSqlClient.ConnectAsync("Unix Socket=/run/ztsqld/ztsqld.sock;User=admin;Password=...");
await client.Admin.CreateDatabaseAsync("shop");
await client.Admin.SetUserAsync("app", password, isAdmin: false,
    new Dictionary<string, ZoneTreeSqlClientRole> { ["shop"] = ZoneTreeSqlClientRole.Write });
await client.Admin.SetCertificateUserAsync("reports", isAdmin: false,      // logs in with its certificate alone
    new Dictionary<string, ZoneTreeSqlClientRole> { ["shop"] = ZoneTreeSqlClientRole.Read });
foreach (var s in await client.Admin.ListSessionsAsync())
    Console.WriteLine($"{s.Id} {s.User} {s.Database} {s.Statement} {s.StatementDuration}");
await client.Admin.KillSessionAsync(id);
var backup = await client.Admin.BackupDatabaseAsync("shop");             // online; ztsqld: <dataRoot>/backups/
await client.Admin.DrainAsync(TimeSpan.FromSeconds(30));
```

The client derives the user's SCRAM credential from the password, so the password never reaches the server. A
certificate-only user has no credential; a server that binds no users to certificates refuses to make one. A host
of the server library gives it `ZoneTreeSqlServerOptions.Administration` (`IZoneTreeSqlServerAdministration`) to
create, drop and back up databases and keep users; listing and killing sessions and draining are the server's own.

### Through SQL

Every administration function is SQL too, for any client: the native one, ADO.NET and Dapper, ztsql. An
administrator runs it from a session on any database:

```sql
CREATE DATABASE IF NOT EXISTS shop;                    -- [SINGLE FILE]
CREATE USER app PASSWORD 'SCRAM-SHA-256$4096:...';     -- a verifier, never the password; [ADMIN]
CREATE USER reports WITH CERTIFICATE;                  -- logs in with its client certificate alone
GRANT WRITE ON DATABASE shop TO app;                   -- READ | WRITE | OWNER, ON DATABASE x | ON ALL DATABASES
REVOKE ON DATABASE shop FROM app;
ALTER USER app PASSWORD 'SCRAM-SHA-256$4096:...';      -- or WITH CERTIFICATE, ADMIN, NOADMIN
DROP USER IF EXISTS app;
BACKUP DATABASE shop TO 'nightly' AS SINGLE FILE;      -- one row: where the backup is; [AS DIRECTORY]
DROP DATABASE IF EXISTS shop;
KILL SESSION 42;
SHUTDOWN WITH TIMEOUT 30;                              -- seconds; one row: the sessions it interrupted

SELECT * FROM zt_databases();                          -- name, sessions
SELECT * FROM zt_users();                              -- name, admin, login ('password' or 'certificate')
SELECT * FROM zt_grants();                             -- user, database ('*' for all), role
SELECT id, user, statement, statement_ms FROM zt_sessions() WHERE running ORDER BY statement_ms DESC;
```

- **Passwords never reach the server:** `PASSWORD` takes only a SCRAM-SHA-256 verifier in PostgreSQL's format,
  `SCRAM-SHA-256$<iterations>:<salt>$<StoredKey>:<ServerKey>`, which the client makes:
  `ZoneTreeSqlClientAdmin.CreatePasswordVerifier(password)`, or ztsql's `.verifier`. Anything else is refused. The
  session list and the slow-statement log show the statement with its `PASSWORD` string masked.
- **Parameters:** `PASSWORD`, `TO`, `KILL SESSION` and `WITH TIMEOUT` take one in place of the literal, so the
  verifier never appears in the statement's text: `connection.ExecuteAsync("CREATE USER app PASSWORD @verifier",
  new { verifier })` with Dapper, or `KILL SESSION ?` with a bound id. A value of the wrong type is refused before
  anything is done.
- **Administrators only,** as for the protocol's operations: anyone else gets `Auth`, for the statements and the
  `zt_` functions alike. A server without users trusts every connection.
- **Outside transactions:** they fail in an explicit transaction and in an atomic batch, since nothing can roll
  them back. `IF EXISTS` and `IF NOT EXISTS` do nothing when they apply; `CREATE USER` of an existing user fails
  (`ALTER USER` changes it), and `GRANT` needs a database the server serves.
- **Nothing waits for itself:** a session cannot drop its own database, kill itself, or drop the user its
  connection logged in as. `SHUTDOWN` drains the server without waiting for the session that runs it, which ends
  once its response is sent; its client learns at its next request. Without `WITH TIMEOUT` the server's
  `DrainTimeout` applies. ztsqld then exits, once the row is sent.
- **`zt_sessions()`** has `id`, `user`, `database`, `application`, `client`, `age_ms`, `transaction_ms` (NULL
  outside a transaction), `statement` and `statement_ms` (NULL when idle), `cursors`, and the flags
  `in_transaction`, `read_only` and `running`. Durations are INTEGER milliseconds. The functions are views of a
  moment, and filter, sort and join as any rows.
- A session needs a database. `ztsqld init` makes one, `main`, so a new daemon is administered through SQL from
  the start; it is an ordinary database, which `DROP DATABASE` drops. On a server that serves none,
  `client.Admin.CreateDatabaseAsync` or ztsql's `.create-database` makes the first.

## Observability

The server publishes metrics under the meter `ZoneTree.Sql.Server` (`ZoneTreeSqlServer.MeterName`), beside
PureGate.Socket's `PureGate.Socket`: execute durations, statements, errors by code (conflicts are `Busy`), rows sent,
connections, sessions, open transactions and the oldest one's age. Collect them with OpenTelemetry's
`AddMeter("ZoneTree.Sql.Server")` or `dotnet-counters monitor --counters ZoneTree.Sql.Server`; nothing is measured
until a listener subscribes. `SlowStatementThreshold` and `SlowStatementLog` report requests that run longer than
the threshold, with their session, user, client address, database, text, time, rows and error. Administrators list and kill sessions
through `client.Admin`, or with `zt_sessions()` and `KILL SESSION`.

## Correctness

A statement must return the same through the server as embedded. `tools/ZoneTree.Sql.Server.Slt` runs SQLite's
sqllogictest corpus through a server inside the runner's process, a fresh database and server per file, under the
`skipif` and `onlyif` rules of ZoneTree.Sql's runner. With `--both` it runs each record embedded too: both must
match the expected result, and the remote result must be the embedded one byte for byte: every value with its type
and all its digits, the columns, the changes and the errors.

```bash
python3 scripts/fetch-slt-corpus.py select     # or evidence, index, random, all: into tests/corpus/
dotnet build tools/ZoneTree.Sql.Server.Slt -c Release
dotnet tools/ZoneTree.Sql.Server.Slt/bin/Release/net11.0/ZoneTree.Sql.Server.Slt.dll tests/corpus --both --quiet
```

Other options: `--embedded`, `--transport unix|tcp`, `--socket <path>`, `--filter <text>` (files whose path has
it), `--stop-on-first`, `--batch-bytes <n>` (the rows of a response and of each streamed batch; 1 streams every
result a row at a time), `--failures <n>`, `--quiet`, `--slow <ms>`. `ZTSQL_OUT_OF_ROW_THRESHOLD=n` and
`ZTSQL_SLT_DISK=1` run ZoneTree.Sql's modes of those names; its other forced modes need its internals. CI runs the
select and evidence files both ways, then with every value out of row and a row per batch.

The whole corpus, 5,939,794 records, gives the embedded results through the server, as it is and with every value
out of row and a row per batch: the same 82 records fail both ways, the `COALESCE` and `CASE` typing difference of
ZoneTree.Sql's [differences.md](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/differences.md).

Two campaigns check that commits are kept, and kept once. In both, clients transfer money between accounts, each
transfer an atomic batch with a ledger row of its own; afterwards every acknowledged transfer must be in the
ledger, every ledger row must be a transfer a client made, and each balance must be what the ledger says, so no
transfer is lost, applied twice or applied in part. `ChaosTests` runs them through a proxy that cuts connections
at random while an administrator kills sessions, and checks that the server lets go of every session
(`ZTSQL_CHAOS_SECONDS`, `ZTSQL_CHAOS_SEED`). `AKilledDaemonKeepsEveryAcknowledgedCommit` kills ztsqld with
SIGKILL in the middle of commits and starts it again, round after round (`ZTSQL_CRASH_ROUNDS`,
`ZTSQL_CRASH_SEED`). The test runs keep them short; longer runs go by the variables.

A malformed request must get the protocol's error, and nothing a client sends may crash, hang or exhaust the server.
`tools/ZoneTree.Sql.Server.Fuzz` runs a server in its process, with users of every role and an administration
host, and sends it frames two ways. At the request handler, called directly: random bytes, valid requests changed
field by field (varints at the edges of the types they are read as, lengths that are not their data's, value tags,
flags, statement numbers, keys and counts, nested and garbled SQL), and valid requests that drive sessions, statement
numbers, cursors, large values and transactions on the same sessions. Over TCP and a Unix socket: the same frames
through PureGate.Socket, with cancels, deadlines, connections cut while requests run, and raw bytes before and after
the handshake. Every response and stream must be well-formed, with no Internal error and no failure in the transport;
no frame may hang; a control session on its own connection must keep answering its query; new connections must log
in; the live heap must not grow; and at the end a drain and the shutdown must finish, leaving no session or
connection, and `PRAGMA integrity_check` must pass. A worker's frames repeat with the seed; a failure is written,
with its frame and the worker's last frames, under `--out`.

```bash
dotnet build tools/ZoneTree.Sql.Server.Fuzz -c Release
dotnet tools/ZoneTree.Sql.Server.Fuzz/bin/Release/net11.0/ZoneTree.Sql.Server.Fuzz.dll --mode both --frames 1000000 --seed 1
```

Other options: `--socket-frames <n>` (a twentieth of `--frames` by default), `--parallel <n>`, `--first-worker <n>`
(with `--parallel 1`, one worker of a run), `--max-nesting <n>`, `--hang-seconds <n>`, `--progress <s>`,
`--out <directory>` (`$TMPDIR/ztsql-fuzz`), `--stop-on-failure`, `--trace` (every frame, to `--out`) and
`--replay <trace>`. An Internal error that one of ZoneTree.Sql's bugs listed in `KnownBugs.cs` makes is counted,
not failed; none is listed now. SQL is nested up to 2,000 levels, past ZoneTree.Sql's limit of 400, which must refuse
it with its error. CI runs 200,000 frames at the handler and 20,000 over sockets with seed 1.

With the fixes it led to, 100,000,000 frames at the handler (seed 20261213, 18 workers, 50 minutes) and 5,000,000
over sockets (seed 20261212) failed nothing but for ZoneTree.Sql's bugs, which were then fixed there: deep nesting
overflowed the stack, a statement re-planned between steps, the parse cache was bounded by count alone, and a few
functions threw on unusual values.

## Documentation

- [plan.md](docs/plan.md): goals, decisions, features and phases.
- [protocol.md](docs/protocol.md): the wire protocol.

## Building

The server builds against ZoneTree.Sql and PureGate.Socket cloned next to this repository when they are there
(`../ZoneTree.Sql`, `../PureGate.Socket`), and against their packages otherwise (`-p:UsePackages=true`).

```bash
dotnet build -c Release
dotnet test -c Release
```

## License

[MIT](LICENSE)
