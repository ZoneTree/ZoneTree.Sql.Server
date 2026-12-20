# ZoneTree.Sql.Server plan

ZoneTree.Sql.Server serves ZoneTree.Sql databases to other processes, over the network or a Unix socket, through
PureGate.Socket. This document covers why the server exists, its principles and goals, the decisions, the
protocol, the features of 1.0, the work it needs in ZoneTree.Sql and PureGate.Socket, the phases and their exit
gates, the benchmarks, the correctness strategy and the risks. A design.md follows the plan, phase by phase, as
ZoneTree.Sql's does.

Status: phases 0 to 3 are built; phase 4, performance and the release, is under way (see Progress).

## Progress

As of 2026-12-12.

- **Phases 0 and 1** are done: Z1, Z5, Z9 (as `ZoneTreeSqlStatement.Kind`), Z10 and G0 landed; the server
  library, the protocol, the native client and ADO.NET; allocation tests at 0 B per request on the server.
- **Phase 2** is done: cursor streams, large values (Z3) with open `GetStream` streams kept as embedded's are,
  the session pool with reset (Z2), ADO.NET complete, the remote SLT runner (the whole corpus, 5.9M records, gives
  embedded's results), ztsql on a server (in ZoneTree.Sql), and batches encoded from the engine's chunks (Z8).
  ZoneTree.Sql's chunk reading is public (`ZoneTreeSqlStatement.GetChunkColumn`), measured first: a scan streams 2.3
  times the rows per second.
- **Phase 3** is done: SCRAM with the server's proof (G1), failed logins backing off per user, peer logins on
  Unix sockets, TLS, mutual TLS with certificate-only users, roles (Z4), parallelism caps (Z7); ztsqld with
  databases, `_system`, administration, configuration, systemd, Docker, native AOT, a drain that stops accepting
  connections (PureGate.Socket's `StopAcceptingAsync`), online backups (Z6); metrics, sessions with client
  addresses (`SocketPeer.RemoteEndPoint`), kill, and the slow-statement log. Protocol fuzzing ran 200 million frames
  at the handler and 5 million over sockets: the server bugs it found are fixed, and so are the ZoneTree.Sql bugs
  (deep nesting overflowed the stack, a statement re-planned between steps, the parse cache was bounded by count
  alone, a query read in a transaction COMMIT had ended, and smaller ones); 52 million frames since fail nothing.
- **Correctness campaigns:** connections cut and sessions killed during transfers (7.3 million acknowledged in two
  minutes), and ztsqld killed with SIGKILL in the middle of commits, twelve rounds: no commit lost, none applied
  twice or in part. A test of cancellation under load led to a PureGate.Socket fix: a Cancel frame for a request
  still queued for a handler was lost.
- **Performance:** perf.md has the current native API results, and `scripts/refresh-perf.py --suite native`
  refreshes them. Pinned to the performance cores, a point query over
  TCP runs at 87% of the floor with inline socket completions; range queries keep a tail that needs a profiler.
  With Z8, a scan's server time is the engine's scan and the stream's pacing, not the encoding.
- **SQL administration** landed: every administration function is SQL for any client (`CREATE DATABASE`, `CREATE
  USER ... PASSWORD` with a SCRAM verifier, `GRANT`, `KILL SESSION`, `SHUTDOWN`, `zt_sessions()` and the rest), over
  the same methods as the protocol's operations. ZoneTree.Sql parses the statements and runs them through a host
  interface (`ZoneTreeSqlSession.Administration`), and gained table-valued functions a host registers
  (`CreateTableFunction`); the wire is unchanged.
- **Left for 1.0:** the release. hello negotiates protocol versions and feature bits. Version 3 carries the
  session's state after a failed statement, so `changes()` reads as embedded after a failed write, and whether a
  database is offline; clients and servers speak version 3 only, as the project accepts breaking protocol changes while it is new. The soak run
  is postponed past the release: it is not a release blocker.
- **Releases:** ZoneTree.Sql and ZoneTree.Sql.Server stay two products in two repositories, released together at one
  version by ZoneTree.Sql's publish workflow: ZoneTree.Sql, ztsql, ZoneTree.Sql.Server and ZoneTree.Sql.Client. It
  checks out this repository next to its own and refuses to run while their versions differ, and makes each
  repository its tag and GitHub release, with the notes GitHub writes of its changes; this repository's release
  carries ztsqld as a native executable for Linux x64 and Arm64. The first is 1.0.1, since
  ZoneTree.Sql 1.0.0 is out.

## Why a server

ZoneTree.Sql runs inside one process: the first process to open a database locks it, through the `LOCK` file or
the database file itself, and the transaction state lives in that process's memory: ZoneTree's memory segments
and write-ahead log, the MVCC transaction state, the catalog snapshots, the writer gate and the caches. Within
that process many sessions run concurrently on separate threads, but other processes cannot open the database;
ZoneTree.Sql's plan lists access from several processes as after-1.0 work. A server process that owns the
database and serves sessions over a connection fills that gap, and the engine stays as it is.

That serves:

- several services, or several instances of one service, sharing a database;
- tools (ztsql, admin consoles, reporting) working on a database that a running application has open;
- an application that wants its database in a process of its own, with its own memory, restarts and upgrades.

## Principles

1. **Performance first.** Every design choice is measured against the floor: PureGate.Socket's round trip and
   the embedded engine's time.
2. **Zero allocation where it is possible and makes sense.** The server's and the client's own hot paths
   (binding, executing, encoding and decoding results) allocate nothing in steady state.
3. **We optimize this repository, not the libraries' internals.** ZoneTree, ZoneTree.Sql and PureGate.Socket are
   optimized already. The server's and the client's performance is this repository's work. Performance work in a
   library is an addition, a new API or setting that makes the server's path faster, never a rework of its
   internals.
4. **Unblock, don't work around.** The libraries are ours. When the server needs a capability one of them lacks,
   we add the feature to that library, with its tests, instead of working around its absence here.
5. **Only what 1.0 needs,** and nothing in 1.0 that blocks what comes later ([later](#later)).
6. **Not a PostgreSQL replacement.** The dialect is ZoneTree.Sql's.
7. **We compete with ourselves.** Benchmarks compare the server with embedded ZoneTree.Sql and with its own
   earlier runs. Comparisons with other servers come later.
8. **Benchmarks run on .NET 11 with Native AOT,** the way the daemon ships: the harness, the server and the
   client are native executables.

## Goals

1. **Embedded semantics over a connection.** The same SQL, types, errors, transactions and isolation as
   embedded. A statement returns the same rows, types and errors remotely as embedded, and the tests check it
   statement by statement.
2. **The network is the only cost.** A remote statement costs its embedded time, one round trip, and a measured
   protocol budget.
3. **Secure by default.** Nothing listens on a network address without authentication.
4. **Easy to run.** One native executable, a config file, systemd and Docker, metrics, backups and a graceful
   drain.
5. **Few dependencies.** The server depends on ZoneTree.Sql and PureGate.Socket; the client on ZoneTree.Sql and
   PureGate.Socket. Nothing else.

### What "fast" means

- **The floor** is PureGate.Socket's request round trip and stream throughput with the same payloads, on the
  same machine and transport (loopback TCP, Unix socket, TLS). The **protocol budget** is what the SQL protocol
  may add on top. Phase 0 measures both.
- **Against embedded:** every remote benchmark reports the embedded time of the same workload, so the cost of
  the connection stays visible.
- **Against ourselves:** every refresh prints each change from the committed results. A slower result needs a
  reason in the commit that publishes it. The reports describe the current results only.
- **Allocations:** the harness reports bytes allocated per operation on each side. The allocation tests
  ([correctness](#correctness-strategy)) hold the server's and the client's own paths at 0 bytes in steady state,
  excluding strings the application asks for. ADO.NET allocates what its API forces: the parameter objects the
  application creates, and boxing in `GetValue`.
- The targets in the [benchmark suite](#benchmark-suite) are first estimates; phase 0 resets them.

## Decisions

| Decision | Choice | Consequence |
| --- | --- | --- |
| Transport | PureGate.Socket over TCP and Unix domain sockets; TLS through its `TlsSocketStreamFilter` | Framing, multiplexing, flow control, deadlines, cancellation, heartbeats and the authenticating handshake come from PureGate.Socket. The server adds the SQL protocol only. |
| Protocol | A binary protocol of our own, as the PureGate service `sql`, with raw byte payloads | No JSON and no serializer. Values travel as the engine holds them. |
| Port | 9663, "ZONE" on a phone keypad; unassigned in IANA's registry | One default for the daemon, the client and ztsql |
| Threads | SQL runs in the handler that receives the request, on PureGate.Socket's worker thread. The engine awaits durable commits instead of blocking (Z1) | No thread hop per statement and no executor to tune. Nothing holds a thread while waiting for I/O. |
| Sessions | A server session wraps one `ZoneTreeSqlSession` and runs one request at a time. A connection authenticates one user and carries many sessions | A client process needs one connection per server, and no external pooler. |
| Round trips | Batches: one request carries any number of statements, optionally as one transaction retried on conflict in the server | `DbBatch`, scripts and short transactions cost one round trip. No pipelining machinery. |
| Statements | A session's statement texts are numbered on first use, inside the request that first uses them | Repeated statements send no text and cost the server no lookup by text, with no extra round trip. |
| Results | Columnar batches; the first in the response, the rest as a flow-controlled stream | A point query is one frame each way; a large result streams at the reader's pace. |
| Hosting | A library (`ZoneTreeSqlServer`) that any process hosts, and a daemon (`ztsqld`) built on it | An application can serve the database it already has open, with its own functions and collations. The daemon hosts many databases. |
| Dialect and administration | ZoneTree.Sql's dialect, unchanged. Administration is protocol operations, ztsql dot commands, and ZoneTree.Sql's administration statements and `zt_` table functions, which the server runs | No server dialect: the statements are ZoneTree.Sql's, run through a host interface. No PostgreSQL wire protocol. |
| Client | `ZoneTree.Sql.Client`, in this repository: a native API shaped like the embedded one, and an ADO.NET provider on it. It depends on ZoneTree.Sql | One `SqlType`, `SqlValue` and `ZoneTreeSqlException`, remote or embedded. |
| ADO.NET types | Types of their own: `ZoneTreeSqlClientConnection`, `ZoneTreeSqlClientCommand`, `ZoneTreeSqlClientDataReader` and the rest | Embedded and remote code can sit in one application without ambiguity. A shared connection type stays possible later. |
| Users and roles | A `_system` database in the daemon's data root; `ztsqld init` creates the first administrator | Users and roles change transactionally, without a restart. |
| ztsql | ztsql connects to servers too; the change lives in ZoneTree.Sql's repository | One shell for files and servers. |
| Frameworks | `net10.0` and `net11.0`, AOT-compatible and trimmable; `ztsqld` ships as a native executable | Both dependencies are AOT-compatible already. |
| Compatibility | A protocol version and feature bits, exchanged in `hello`. While the project is new, a breaking change raises the version and peers of another version are refused | Clients and servers of one release upgrade together; later features may add bits. |

**Naming:** server types take the prefix `ZoneTreeSqlServer` in `ZoneTree.Sql.Server`; client types take
`ZoneTreeSqlClient` in `ZoneTree.Sql.Client`.

## Architecture at a glance

```text
 Client process                                 Server process: ztsqld, or any application hosting ZoneTreeSqlServer
 ────────────────────────────────────────       ────────────────────────────────────────────────────────────────────
 ADO.NET: ZoneTreeSqlClientConnection …         Listeners ─── TCP and Unix sockets; TLS; the authenticating handshake
 Native: client, sessions, statements              │
   │                                            Connections ─ the user and the sessions on the connection
 Session pool: many sessions on one connection     │
   │                                            Handlers ──── on PureGate.Socket's workers; SQL runs here, inline
 PureGate.Socket: one connection per server,       │
   reconnecting                  ◄─ frames ─►   Sessions ──── ZoneTreeSqlSession, numbered statements, cursors
                                                   │
                                                Databases ─── opened on demand, closed when idle
                                                   │
                                                ZoneTree.Sql
```

## The protocol

A sketch; protocol.md fixes the bytes in phase 1.

### On PureGate.Socket

| PureGate.Socket | Used for |
| --- | --- |
| Handshake | Authenticating the connection's user: SCRAM-SHA-256 or Unix peer credentials ([security](#security)) |
| Requests | Every session operation, as raw bytes; the server reads each payload in place |
| Streams | The rows of a large result after its first batch, and large values. Flow control holds the server to the reader's pace. |
| Events | Server to client: the drain notice, and a session ended by an administrator |
| Deadlines and cancel frames | Statement timeouts and cancellation: the deadline sets `ZoneTreeSqlStatement.Timeout`; a cancelled handler token calls `ZoneTreeSqlSession.Interrupt()` |
| Handler lanes | A `control` lane for closing sessions and cursors and for administration, so they are served while SQL holds every general handler |
| Compression | Brotli per connection, off by default, for slow links |

### Operations

| Operation | Carries | Returns |
| --- | --- | --- |
| `hello` | Protocol version, feature bits, application name | Server and protocol versions, feature bits, limits |
| `session.open`, `session.close` | Database; session settings | A session id |
| `execute` | Session; flags (atomic with attempts, reset first); statements, each a number, its text on first use, and its parameters | Per statement: columns when they changed, the first batch of rows, changes, last rowid, and a cursor id when rows remain |
| `cursor.stream`, `cursor.close` | Cursor id | The remaining rows as a stream; nothing |
| `value.stream` | Cursor, column, offset, count | The bytes of one large value of the row the cursor stays on |
| `admin.*` | Databases, users, roles, sessions, backup, drain | |

### Statements and parameters

- **Numbering:** the client numbers each distinct text per session and sends the text only with the number's
  first use. The server keeps the session's `ZoneTreeSqlStatement`s in an array by number. ZoneTree.Sql's plan
  cache is database-wide, so a text another session prepared is planned already.
- **Auto-prepare:** the client numbers every text it sends, so Dapper-style code that makes a new command per
  call gets the prepared path without asking.
- **Parameters** are decoded straight into the typed `Bind` overloads, without boxing. Text and blobs bind as
  `SqlValue.Text(array, offset, length)` over the received buffer, without a copy; the server binds every
  parameter on every execution, so no binding outlives its buffer.
- **Columns** go to the client with a statement's first execution, and again only when a schema change alters
  them.

### Results

- **Columnar batches,** modelled on ZoneTree.Sql's spill-file blocks: per column, a null bitmap when the batch has
  NULLs, then fixed-width values little-endian, or lengths and bytes. The server encodes into pooled buffers a
  column at a time, copying the spans of the engine's current chunk (Z8), and goes through the typed getters
  only for a row with references and for a chunk the copy cannot take as they read it. The client reads values
  in place: `GetUtf8` returns a span and makes no string, as embedded.
- **The first batch rides in the response,** up to the fetch size. When rows remain, the client opens
  `cursor.stream` once, and the rest arrives as the reader consumes it.
- **Large values** past a limit (`LargeValueBytes`, 1 MiB by default) travel as references and are read through
  `value.stream` only when the reader asks, as out-of-row values are read embedded (Z3); protocol.md has the
  bytes and the limits.
- **An open cursor holds its snapshot,** as an embedded reader does. The idle transaction timeout covers it, and
  an idle session releases its cached read snapshot (`ReleaseCachedSnapshot`).

### Errors

A `ZoneTreeSqlException` crosses the connection whole: code, extended code, message, `IsTransient`, and the line
and column of a syntax error. Connection failures use codes ZoneTree.Sql gains for them (Z5): cannot connect,
authentication failed, permission denied, connection lost.

## Features of 1.0

### Threads

- PureGate.Socket's read loop hands each request to a handler worker, a thread-pool work item. The handler runs
  the SQL there: decode, bind, execute, encode, return.
- **Nothing waits for I/O on a thread:** a durable commit and a wait for the writer gate are awaited (Z1), which
  ZoneTree's `TryCommitDurableAsync` and `HybridLock` already support. Disk reads stay synchronous, as embedded.
- **A session runs one request at a time:** the client keeps one request in flight per session, and a session
  lock orders a close against a running request.
- **Concurrency per connection** is PureGate.Socket's `MaxConcurrentHandlers`, which is the active-session limit
  per connection. More requests wait in PureGate.Socket's queue, and its credits hold the client back.
- **Parallel query** runs on ZoneTree.Sql's workers, as embedded.

### Transactions

- `BEGIN`, `COMMIT`, `ROLLBACK` and savepoints work as embedded. Autocommit statements retry their conflicts in
  the server, so a retry costs no round trip.
- **Atomic batches:** an `execute` flagged atomic runs its statements in one transaction and runs the whole batch
  again on a conflict, up to its attempts, through `ZoneTreeSqlSession.Execute(tx => ..., maxAttempts)`. Checks are
  SQL's own: a `CHECK` constraint or any failing statement rolls the batch back. A bank transfer is one round trip.
- **A closed connection** rolls back its sessions' transactions and closes the sessions.
- **Idle transaction timeout:** an open transaction or cursor pins the versions it may read, so one that waits too
  long for its client is rolled back.

### Security

- **Users** authenticate in PureGate.Socket's handshake, so nothing but the handshake reaches the server before
  authentication.
  - **SCRAM-SHA-256** (RFC 7677), mutual: `hello` carries the user and the client's nonce; `challenge` the
    server's nonce, the salt and the iteration count; `proof` the client's proof; and a final authenticator
    message with `ready` carries the server's proof (G1). The server stores the salt, the iteration count and
    the derived keys, never the password or an equivalent.
  - **Unix peer credentials** (`UnixPeerLogins`, done): on Linux and macOS, a Unix socket's client logs in only as the user
    named as the operating system user its process runs as, which the kernel tells the server; without a
    password, as PostgreSQL's `peer`.
  - **Client certificates** (mutual TLS, done for 1.0): a TLS endpoint may require a client certificate that the
    host's authorities sign (`VerifyCA`), and that names the user the handshake authenticated (`VerifyFull`): a
    DNS subject alternative name, or without one the common name, equal to the user's name exactly. PureGate.Socket's
    `TlsSocketStreamFilter` checks the certificate in the TLS handshake and the name after the proof, before
    `ready` (its `RemoteNodeValidation`). With a password, a bound user has two factors.
  - **Certificate-only users**, as PostgreSQL's `cert`: no credential; the client sends an empty proof, which only
    a `VerifyFull` endpoint's authenticator accepts, so the certificate that names the user is the login. Anywhere
    else, as on a TCP endpoint that binds no users, the login fails like a wrong password; a user with a password
    needs it, but for peer logins.
- **TLS** encrypts. The daemon refuses a network address without TLS unless configured to allow it.
- **Roles per database:** `owner`, `write` and `read`, plus a server-wide `admin`. A `read` session is the
  engine's read-only session. `write` and `read` sessions are restricted (Z4): they cannot reach the server's
  files (`VACUUM INTO`), change settings of the whole database (`PRAGMA write_concurrency`), or raise their
  memory limit past the server's cap. Backups go through the admin operation.
- **Before authentication:** PureGate.Socket's handshake frame limit, handshake timeout, and limits on pending
  handshakes and connections; failed logins back off per user (done: turns from 250 ms to 2 s apart).

### Hosting

**The library** serves databases from any process. For example (names not final):

```csharp
using var db = ZoneTreeSqlDatabase.Open("data/shop");
db.CreateFunction("slugify", 1, SqlType.Text, Slugify);

await using var server = await ZoneTreeSqlServer.StartAsync(new ZoneTreeSqlServerOptions
{
    UnixSocket = "/run/shop/sql.sock",
    Databases = { ["shop"] = db },
});
```

**The daemon, `ztsqld`:**

- **A data root** holds one directory or file per database, and the `_system` database for users and roles.
- **Listens** on port 9663 by default, and on a Unix socket.
- **Configuration:** `ztsqld.json`, environment variables and flags, validated at start.
- **Databases** open on their first session and close after a time without one.
- **Administration** through protocol operations, which ztsql exposes as dot commands, and through SQL: databases
  (create, drop, list), users and roles, sessions (list, kill), backup and drain.
- **systemd** readiness notification and socket activation (PureGate.Socket's `StartFromListenerAsync`), and a
  Docker image. One native executable that needs no .NET installed.
- **Drain:** on SIGTERM or `admin.drain`, stop accepting, send the drain event, let running statements and
  transactions finish within the drain timeout, roll back the rest, checkpoint, close the databases and exit.
- **Backup** streams a consistent copy to the client, taken with ZoneTree's live backup while reads and writes
  continue (Z6). Restore streams a copy into a new database.

### Limits

| Limit | Bounds |
| --- | --- |
| Connections; active sessions per connection; sessions per user | What the server holds open |
| Statement timeout: a default and a maximum | Each step of a statement, as `ZoneTreeSqlStatement.Timeout` does |
| Query memory: a default and a maximum per session | Spilling statements, through the engine's `QueryMemoryLimit` |
| Degree of parallelism: a default and a maximum per session (Z7) | The cores one query takes |
| Idle session and idle transaction timeouts | Sessions, snapshots and versions that clients pin |
| PureGate.Socket's connection memory, in-flight and write-stall limits | The transport; a client that stops reading is cut off |

### Observability

- **Metrics** under the meter `ZoneTree.Sql.Server`, beside PureGate.Socket's: sessions, statements and their
  durations, errors by code, conflicts, open transactions and the oldest one's age, open cursors. Nothing is
  measured until a listener subscribes.
- **Sessions:** a list with user, database, client, the running statement and the transaction's age; and kill,
  which interrupts the statement and closes the session.
- **Slow statements** are logged with their duration and rows. ZoneTree's logger passes through.

### The client

```csharp
await using var client = await ZoneTreeSqlClient.ConnectAsync("Server=db.example.com;User=ada;Database=shop");
await using var session = await client.OpenSessionAsync();
await using var query = await session.PrepareAsync("SELECT name, price FROM products WHERE price < ?1");
query.Bind(1, 30m);
while (await query.StepAsync())
    Console.WriteLine($"{query.GetString(0)}: {query.GetDecimal(1)}");
```

- **`StepAsync`** completes synchronously within a batch, and every async method returns a `ValueTask` on pooled
  sources, so reading rows allocates nothing.
- **ADO.NET** runs on the native API. Its async methods are truly asynchronous; `DbBatch` is one `execute`.
- **The pool** keeps sessions, many on each connection. A session taken from the pool is reset on the server
  with its next request (Z2), without a round trip of its own, so temporary tables and settings never leak to
  the next user.
- **Connection string keys:** `Server`, `Port` (default 9663), `Unix Socket`, `Database`, `User`, `Password`, `Tls` (`Disable`,
  `Require`, `VerifyCA`, `VerifyFull`), `Tls Root Certificate`, `Tls Client Certificate` (a PFX, or a PEM
  certificate with `Tls Client Key`), `Tls Client Certificate Password`, `Pooling`, `Max Sessions`, `Command
  Timeout`, `Fetch Size`, `Compression`, `Application Name`.

### ztsql

ztsql takes a server address where it takes a path today, and runs the same shell against it. The admin
operations become dot commands (`.databases`, `.users`, `.sessions`, `.kill`, `.backup`). ztsql references
`ZoneTree.Sql.Client`; the client and ztsql are released together, from ZoneTree.Sql's publish workflow.

## Work in the other repositories

Features the server needs and the libraries lack, and additions that make the server's paths faster. Each lands in
its own repository with its own tests. The server builds against the repositories cloned next to it, from source,
so it uses a change as soon as it lands, never waiting for a release. PureGate.Socket's release goes before the
server's; ZoneTree.Sql's goes with it.
None reworks a library's internals. No ZoneTree change is needed so far.

### ZoneTree.Sql

| Id | Change | For | Phase |
| --- | --- | --- | --- |
| Z1 | Asynchronous execution: `ExecuteAsync`, `StepAsync` and `CommitAsync` that await durable commits and the writer gate instead of blocking. The ADO.NET async methods use them. | Handlers that never hold a thread while waiting for a sync; without it the server would need a thread pool of its own | 0 |
| Z5 | Error codes for connection failures (`Perm`, `Protocol`, `Auth`, `Connection`), and a syntax error's message without its location (`SqlSyntaxException.Reason`) | One exception type, remote or embedded; the client rebuilds a syntax error exactly | 0 |
| Z9 | `ZoneTreeSqlStatement.Syntax` public | The server tells an INSERT, UPDATE or DELETE from other statements, as the ADO.NET provider does, without parsing the text again | 0 |
| Z10 | `SqlValue.ToInt64`, `ToDouble` and `ToDecimal`, with the statement getters' conversions | The client's getters convert exactly as the embedded ones | 0 |
| Z2 | `ZoneTreeSqlSession.Reset()`: roll back, end every statement's iteration, drop TEMP objects, restore settings; prepared statements stay | Pooled sessions | 2 |
| Z3 | Partial reads of large values in the native API (`GetBytes` at an offset, a stream), as the ADO.NET reader has | Large values without reading them whole | 2 |
| — | ztsql: server addresses and admin dot commands | ztsql on a server | 2 |
| Z4 | Session restrictions: no file access, no database-wide settings, a cap on the memory limit | Roles | 3 |
| Z6 | Online backup on ZoneTree's live backup | Backups while the database runs | 3 |
| Z7 | A degree of parallelism per session (a session property and a pragma), read where the database's degree is read today | Sharing cores between concurrent queries: the server gives each session a default and a cap | 3 |
| Z8 | Reading results a chunk at a time: typed spans over the current chunk's columns, with their NULLs | Encoding large results by copying columns instead of a getter call per value; phase 2 measures the gain before the API is public | 2 |

### PureGate.Socket

| Id | Change | For | Phase |
| --- | --- | --- | --- |
| G0 | `Timeout.InfiniteTimeSpan` as no deadline for requests and no idle limit for streams; a stream open ended by a closing connection reports `connection_closed` (1.1.2, done) | Statements run as long as they need, and a cursor streams at the pace of the query and the reader; the server bounds idle cursors itself | 0 |
| G1 | A final authenticator message with `ready` | SCRAM's server proof, so a client authenticates the server | 3 |

## Phases

| Phase | Content | Exit gate |
| --- | --- | --- |
| 0. Foundations | Repository, CI, the benchmark harness; Z1, Z5, Z9, Z10 and G0; the floor | Floor and protocol budget written down; Z1, Z5, Z9, Z10 and G0 landed |
| 1. Walking skeleton | The server library with one database; `hello`, sessions, `execute` with numbered statements, batches and atomic batches; results in the response; errors, cancellation and deadlines; the native client; ADO.NET basics, enough for Dapper | R-O1 to R-O7 within the protocol budget; the allocation tests pass; the differential against embedded clean on the SLT smoke subset |
| 2. Complete | Cursor streams; encoding from result chunks (Z8); large values (Z3); the session pool with reset (Z2); ADO.NET complete; the remote SLT runner; ztsql on a server | The whole SLT corpus passes remotely with embedded's results; chaos runs lose no commit and apply none twice |
| 3. Security and the daemon | SCRAM (G1), peer credentials, TLS and mutual TLS (client certificates, users bound to them, certificate-only users), roles (Z4), parallelism caps (Z7); `ztsqld` with databases, `_system`, administration, configuration, systemd, Docker, native AOT, drain and backup (Z6); metrics, sessions, kill, slow log | A test per threat of the threat model; protocol fuzzing finds no crash in 100 million frames; operations scenarios automated |
| 4. Performance and release | Profiling and optimizing the server and the client, crash and soak campaigns, documentation, the protocol frozen | Every target met; zero known correctness bugs; 1.0 |

Every phase starts with a plan check-in and ends at its gate. A phase that misses its performance gate fixes the
cause before the next phase widens the surface.

## Benchmark suite

The remote suite runs ZoneTree.Sql's workloads through a connection, keeping their ids with an `R-` prefix, and
adds the ones only a server has. Each runs over loopback TCP and Unix sockets, at 1 and 64 clients, through the
native client and ADO.NET, and reports the embedded result and the bytes allocated per operation on each side.
Targets are against the floor and embedded ZoneTree.Sql; phase 0 resets them.

| Id | Workload | Target |
| --- | --- | --- |
| R-O1 to R-O3 | Point `SELECT` by primary key and by unique index; index range with `LIMIT 50` | Latency within the embedded time plus the floor plus the protocol budget |
| R-O4 to R-O6 | Autocommit `INSERT`, `UPDATE` and `DELETE` | As R-O1 |
| R-O7 | Bulk insert in batches, in one transaction | Within 1.25× of embedded's time |
| R-O8 | TPC-C-like mix, interactive and as atomic batches | Atomic batches: one round trip per transaction, and throughput at 64 clients within 1.25× of embedded's at the same concurrency |
| R-O9 | Durable commits at 64 clients | Within 1.1× of embedded's throughput: the shared sync dominates |
| R-A1 to R-A7 | Aggregates, grouping, top-N, joins, distinct, windows, `LIKE` | Within 1.1× of embedded's time |
| R-A5 | TPC-H-derived, scale factor 1, all 22 queries | Within 1.1× of embedded's total |
| N1 | A new connection: connect, authenticate, first query | Reported, with a budget |
| N2 | 1,000 idle connections beside 64 active clients | The active clients' p99 within 1.2× of a run without them |
| N3 | Streaming a large result (10M rows) | At least 80% of the floor's stream throughput |

The benchmark policy is ZoneTree.Sql's: reference runs on a quiet machine with server GC, a fresh process per
engine, equal checksums between embedded and remote runs, and only curated results committed. Every process
runs on .NET 11, compiled with Native AOT in Release.

## Correctness strategy

1. **Remote sqllogictest.** A runner here (`tools/ZoneTree.Sql.Server.Slt`) runs each file of SQLite's corpus
   embedded and remotely, with a fresh database and server per file; both must match the expected results, under
   the same `skipif` and `onlyif` rules as ZoneTree.Sql's runner, and the remote results must be the embedded ones
   byte for byte. Of ZoneTree.Sql's forced modes it runs those that public options reach (values out of row,
   databases on disk); the others (scalar kernels, forced parallel partitions, the forced memory limit) need
   ZoneTree.Sql's internals and stay with its runner. A mode of its own sends a row per batch, so every result
   streams. Every pull request runs the select and evidence files; the whole corpus runs locally.
2. **Differential against embedded.** Every statement of the test suites runs both ways: the same rows, types,
   changes and errors, byte for byte.
3. **Allocation tests.** Unit tests run the server's and the client's own paths (bind, execute, encode, decode)
   after a warm-up, without the transport, and fail on any byte allocated, so a regression fails CI rather than a
   benchmark.
4. **Protocol fuzzing.** The decoders end in a result or a protocol error, never another exception or a hang.
5. **Chaos.** A proxy that fragments, delays and resets connections, as PureGate.Socket's tests use: no commit
   lost or applied twice, and every error the client saw matches what happened on the server.
6. **Crashes.** The server is killed at random points under a commit-heavy load. After each restart, every
   commit a client saw acknowledged is present (by the durability mode), and `PRAGMA integrity_check` passes.
7. **Soak.** 72 hours of mixed traffic with chaos, after which every connection's state and pooled buffer
   drains.

## Risks

| Risk | Mitigation |
| --- | --- |
| A synchronous wait in the engine holds a thread-pool thread | Z1 makes durable commits and the writer gate asynchronous; the remaining waits (DDL against running statements) are rare; thread-pool metrics in the overload runs |
| Open cursors and long transactions pin versions | The idle transaction timeout; the oldest transaction's age as a metric; kill |
| Allocations creep back into our own paths | Allocation tests in CI on both sides |
| An expensive query slows the others | Statement timeouts, memory limits and parallelism caps per session (Z7) |
| The protocol needs to change after release | Versions and feature bits from the first release; tests of each server against the previous client |
| Changes span several repositories | Each lands with its tests in its own repository, and the server builds against it from source at once; PureGate.Socket releases first; ZoneTree.Sql, ztsql, the server and the client release together, from one workflow at one version |

## Later

Not in 1.0. The design keeps room for each.

| Later | What 1.0 keeps for it |
| --- | --- |
| Session resumption: a session and its transaction survive a reconnect, and a commit whose reply was lost has a known outcome | Session ids are server-wide, not per connection; feature bits |
| Notifications at commit, change subscriptions, read replicas | Server-to-client events; they need a commit hook and a change feed in ZoneTree.Sql |
| Grants per table and column | Roles resolve to session restrictions; an authorizer callback in ZoneTree.Sql extends them |
| Traces and statement statistics | A flags field in each request |
| Pipelining beyond batches | Feature bits; a sequence number can join the request |
| The EF Core provider | The ADO.NET provider |

## Code layout

```text
ZoneTree.Sql.Server.slnx
Directory.Build.props  Directory.Packages.props  .editorconfig
src/Protocol/                            the wire format, compiled into the server and the client
src/ZoneTree.Sql.Server/                 listeners, authentication, sessions, hosting, administration
src/ZoneTree.Sql.Client/                 the native client and the ADO.NET provider
tools/ZoneTree.Sql.Server.Daemon/        ztsqld: configuration, systemd, native AOT
tools/ZoneTree.Sql.Server.Slt/           the remote sqllogictest runner
tests/ZoneTree.Sql.Server.Tests/         NUnit, including the allocation tests
benchmarks/ZoneTree.Sql.Server.Benchmarks/
scripts/                                 fetch-slt-corpus.py: SQLite's corpus into tests/corpus/
docs/                                    plan.md, design.md, protocol.md, security.md, perf.md
```

## How we work

- **Before each phase:** a plan check-in.
- **Every pull request:** unit tests, the allocation tests and the remote SLT smoke subset. A change that may
  affect performance shows benchmark results before and after.
- **The protocol:** hello negotiates the version and feature bits. While the project is new, a breaking change
  raises the version and both sides refuse peers of another version (docs/protocol.md, Compatibility); a
  compatible addition may take a feature bit.
- **Style:** ZoneTree's conventions: `.editorconfig`, analyzers, NUnit, central package versions.
