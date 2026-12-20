# ZoneTree.Sql.Server administration and configuration

[Quick start](../README.md#quick-start) · [Install](#install-the-daemon) · [Connect](#connection-strings) · [Security](#security) · [Administration](#administration) · [Settings](#configuration) · [Storage](#storage-settings) · [Monitoring](#observability)

## Install the daemon

Use [named instances](ztsqld.md#named-instances) to run isolated server processes
on one host. The service examples in this guide target `default`.

See the [ztsqld guide](ztsqld.md) for the .NET tool, Windows services,
systemd, macOS LaunchDaemons, unattended installation, upgrades and troubleshooting.

### Verify a Linux archive

The [releases](https://github.com/ZoneTree/ZoneTree.Sql.Server/releases)
include archives for Linux x64 and Arm64, sample systemd units
and a separate SHA-256 checksum file. Use a host with glibc 2.39 or later, such as
Ubuntu 24.04 or Debian 13. The daemon runs without a .NET runtime.

In a new directory, run the Bash commands below. Enter the release number without
its leading `v`. Set `platform=linux-arm64` for Arm64.

```bash
read -r -p "Release number (without v): " version
platform=linux-x64
release="https://github.com/ZoneTree/ZoneTree.Sql.Server/releases/download/v$version"
archive="ztsqld-${version}-${platform}.tar.gz"
checksums="ztsqld-${version}-SHA256SUMS.txt"

wget -O "$archive" "$release/$archive" &&
  wget -O "$checksums" "$release/$checksums" &&
  sha256sum --check --ignore-missing "$checksums" &&
  tar -xzf "$archive"
```

Run `./ztsqld --help` for the available commands and `./ztsqld run --help` for all
settings. You can [build from source](../README.md#building-from-source) or use the
[Dockerfile](../tools/ZoneTree.Sql.Server.Daemon/deploy/Dockerfile).

### Start in the foreground

Choose a directory the daemon can write. Initialize it once, then start the server.

```bash
./ztsqld init --data ./data --admin admin
./ztsqld run --data ./data
```

`init` creates the administrator, a database called `main` and a sample
`ztsqld.json`. It prompts for the administrator password or reads it from
`ZTSQLD_ADMIN_PASSWORD`. Install the matching shell with
`dotnet tool install --global ZoneTree.Sql.Cli`. In another terminal, run
`ztsql zt://admin@127.0.0.1/main`.

### Manage the Windows service

In PowerShell as Administrator, run `ztsqld install` to start the wizard.
Use `ztsqld status` and `ztsqld logs --follow` to inspect the running service.
See [Windows service setup](ztsqld.md#windows-service) for paths and permissions.

### Manage the macOS service

Run `sudo "$HOME/.dotnet/tools/ztsqld" install` to register a system LaunchDaemon.
Check readiness with `ztsqld status`. The [macOS service guide](ztsqld.md#macos-service)
covers the service account, private log, startup settings and data permissions.

### Manage the systemd service

Preview installation with `./ztsqld install --dry-run`. Run `sudo ./ztsqld install`
for the wizard or `./ztsqld install --help` to list the installer options. For an
unattended installation, put the administrator password in a protected file.

```bash
sudo ./ztsqld install --non-interactive --admin-password-file /run/secrets/ztsqld_password
./ztsqld status
./ztsqld logs --follow
sudo ./ztsqld restart
```

Back up your databases before upgrading. Run `sudo ./ztsqld upgrade` from the
new release. `sudo ./ztsqld uninstall` removes the service and keeps its account,
configuration and data.

Under systemd, the daemon signals readiness and accepts sockets opened by
the service manager. See the [service and socket units](../tools/ZoneTree.Sql.Server.Daemon/deploy).

### Graceful shutdown

On Ctrl+C, `SIGTERM`, a Windows service stop, `SHUTDOWN` or an
administrator's drain request, the daemon stops
accepting new connections and sessions. It gives running statements and transactions
until the drain timeout to finish, rolls back the remainder, checkpoints the
databases and closes them. A successful drain exits with status 0.

## Connection strings

Use `ZoneTreeSqlClientConnectionStringBuilder` for programmatic configuration.
`ZoneTreeSqlClient.ConnectAsync` and `ZoneTreeSqlClientConnection` both accept
connection strings.

| Key | Meaning | Default |
| --- | --- | --- |
| `Server` | Host name or address. Use `host:port` to specify the port or a path starting with `/` for a Unix socket. | `localhost` |
| `Port` | TCP port | `9663` |
| `Unix Socket` | Path of the server's Unix socket, instead of TCP | |
| `Database` | The database sessions open | The server's default |
| `User`, `Password` | Credentials for SCRAM-SHA-256. The client sends a proof and keeps the password local. | |
| `Tls` | `Auto`, `Disable`, `Require`, `VerifyCA` or `VerifyFull` | `Auto` |
| `Tls Root Certificate` | A certificate file (PEM or DER) trusted as a root besides the system's | |
| `Tls Client Certificate` | A PFX or PEM file containing the client certificate and key | |
| `Tls Client Key` | The PEM key of a PEM client certificate, when it is in a file of its own | |
| `Tls Client Certificate Password` | The password of a PFX file or of an encrypted PEM key | |
| `Application Name` | A name administrators see for the connection's sessions | |
| `Read Only` | Sessions open read-only | `false` |
| `Command Timeout` | Timeout in seconds for each step of a command. Use `0` for no limit. | `30` |
| `Connect Timeout` | Seconds connecting may take, and how long an open waits for a pooled session | `15` |
| `Fetch Size` | Maximum bytes of rows in a response. Use `0` for the server default. | `0` |
| `Pooling` | Closed connections' sessions return to a pool | `true` |
| `Max Sessions` | The most sessions a connection string's pool holds | `100` |

`Tls=Auto` selects `VerifyFull` for remote TCP and for loopback when a client
certificate is configured. Other loopback connections and Unix sockets use no TLS.

## Security

| Feature | What it does |
| --- | --- |
| **Users** | Log in with SCRAM-SHA-256 during the connection handshake. The server stores salted keys only, never a password, and the client refuses a server that cannot prove it holds the user's credential. |
| **Roles per database** | `Read` (read-only sessions), `Write` (queries, DML and DDL, without database-wide settings or access to the server's files) and `Owner` (database-wide settings too). Administrators own every database and run the administration. |
| **TLS** | On TCP endpoints, with the server's certificate. Unix sockets are protected by their file permissions. |
| **Mutual TLS** | `VerifyCA` requires a client certificate signed by the authorities you trust. `VerifyFull` also requires that it names the user (a DNS subject alternative name, or else the common name). A user with a password then needs both. |
| **Certificate-only users** | Log in with their certificate alone, on a `VerifyFull` endpoint. Other endpoints reject the login. |
| **Peer logins** | On Linux and macOS, a Unix socket client may log in as the user named like its operating system user, without a password. |
| **Login backoff** | After a wrong password, further attempts for that user name take turns 250 ms apart, doubling to 2 s, however many connections try. |
| **Safe defaults** | A server without users, or without TLS, refuses addresses other than loopback unless explicitly allowed (`AllowUnauthenticatedNetworkAccess`, `AllowPlaintextNetworkAccess`). |

The server does not check client certificate revocation. Remove the user or
replace the trusted authority to withdraw access. Query memory and parallelism
limits apply to every role.

For a self-hosted server, assign users and certificates before starting the
listener. In this example `certificate` is the server certificate with its key,
`clientAuthority` is the trusted client CA and `password` comes from a secret store.

```csharp
var users = new ZoneTreeSqlUserList();
users.Set(ZoneTreeSqlServerUser.Create("app", password,
    new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Write }));
users.Set(ZoneTreeSqlServerUser.CreateForCertificate("reports",
    new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Read }));
options.Users = users;
options.TlsCertificate = certificate;
options.TlsClientCertificateMode = ZoneTreeSqlClientCertificateMode.VerifyFull;
options.TlsClientCertificateRoots.Add(clientAuthority);
```

A certificate-only client can connect with
`Server=db.example.com;Database=shop;User=reports;Tls Client Certificate=reports.pfx`.

## Administration

Administrators can issue these commands through a session on any database.
They run outside transactions and atomic batches. Other users receive an
`Auth` error for administration statements and the `zt_` functions.

The daemon implements the full administration interface. When hosting the server
in an application, supply `ZoneTreeSqlServerOptions.Administration` for operations
that manage databases and users. Session monitoring, interruption and drain are
built in.

### With ztsql

The shell prompts for a password or reads `ZTSQL_PASSWORD`. Keep passwords out
of connection URLs.

```bash
ztsql zt://admin@127.0.0.1/main
ztsql "zt+unix://admin@/var/lib/ztsqld/default/ztsqld.sock?database=main"
ztsql --server "Server=127.0.0.1;Database=main;User=admin"
```

| Task | Shell commands |
| --- | --- |
| List and switch databases | `.databases`, `.use` |
| Manage databases | `.create-database`, `.drop-database` |
| Manage accounts | `.users`, `.set-user`, `.remove-user`, `.verifier` |
| Monitor and stop work | `.sessions`, `.kill`, `.drain` |

Use `.set-user app --role shop=write` to set a password and roles interactively.
Use `.verifier` to generate a SCRAM-SHA-256 verifier for a SQL statement.

### With SQL

Run the following examples individually. `PASSWORD` accepts a PostgreSQL-format
SCRAM-SHA-256 verifier. Generate it on the client with `.verifier` or
`ZoneTreeSqlClientAdmin.CreatePasswordVerifier(password)`. Supply it as a bound
parameter in application code. The session list and slow log mask the verifier.

```sql
CREATE DATABASE IF NOT EXISTS shop;
CREATE DATABASE IF NOT EXISTS archive SINGLE FILE;
BACKUP DATABASE shop TO 'nightly' AS SINGLE FILE;
ALTER DATABASE archive SET OFFLINE;
ALTER DATABASE archive SET ONLINE;

CREATE USER app PASSWORD @verifier;
GRANT WRITE ON DATABASE shop TO app;
CREATE USER reports WITH CERTIFICATE;
GRANT READ ON DATABASE shop TO reports;

SELECT * FROM zt_databases();
SELECT * FROM zt_users();
SELECT * FROM zt_grants();
SELECT id, user, database, statement, statement_ms
FROM zt_sessions() WHERE running ORDER BY statement_ms DESC;
```

You can add `ADMIN` when creating a user, grant roles `ON ALL DATABASES`, or
change credentials and privileges later. These examples change access, interrupt
work or remove data. Substitute your own names and session IDs.

```sql
ALTER USER app PASSWORD @newVerifier;
ALTER USER reports WITH CERTIFICATE;
ALTER USER app NOADMIN;
REVOKE ON DATABASE shop FROM app;
DROP USER IF EXISTS app;
DROP DATABASE IF EXISTS archive;
KILL SESSION 42;
SHUTDOWN WITH TIMEOUT 30;
```

- `PASSWORD`, backup destinations, session IDs and drain timeouts accept parameters.
- `KILL 42` and `KILL SESSION 42` interrupt the session and roll back its open
  transaction. A session cannot kill itself, drop its current database or remove
  its own user.
- `ALTER DATABASE shop SET OFFLINE` ends the database's sessions, rolls back their
  transactions and closes it. See [Take a database offline](#take-a-database-offline).
- `zt_databases()` exposes `name`, `sessions` and `state`, which is `online` or `offline`.
- `SHUTDOWN` drains the other sessions, reports the sessions it interrupted and
  ends its own session. The connection may close before the client receives the reply.
- `zt_sessions()` exposes `id`, `user`, `database`, `application`, `client`,
  `age_ms`, `transaction_ms`, `statement`, `statement_ms`, `cursors`,
  `in_transaction`, `read_only` and `running`. You can filter, join and sort these
  rows like a table.

### Take a database offline

Use this to copy or move one database's files, or to isolate a database, while the
server keeps serving the others.

```sql
ALTER DATABASE shop SET OFFLINE;
-- Copy, move or replace databases/shop in the data root.
ALTER DATABASE shop SET ONLINE;
```

- Going offline does not wait for running work. It interrupts statements and rolls
  back open transactions, as `DROP DATABASE` does. The files are released once the
  statement returns.
- No one can open an offline database, including administrators. Roles on it are kept
  and can be changed.
- A database stays offline across server restarts until you bring it online.
- `SET ONLINE` fails while the files are missing. It never creates an empty database in
  their place. Finish copying before you run it: it cannot tell that a copy is incomplete.
- If both `databases/shop` and `databases/shop.ztdb` hold a database, `SET ONLINE` and
  `DROP DATABASE` refuse until you move one away.
- Run the statement from a session on another database. The client API needs no session.
- A running backup must finish first.
- `DROP DATABASE` also works on an offline database. Use it to remove the entry and roles of
  a database whose files you moved away for good.

### With the client API

Connect as an administrator and use `client.Admin`. The following example assumes
a fresh server and a password obtained from a secret store.

```csharp
await client.Admin.CreateDatabaseAsync("shop");
await client.Admin.SetUserAsync("app", password, isAdmin: false,
    new Dictionary<string, ZoneTreeSqlClientRole> { ["shop"] = ZoneTreeSqlClientRole.Write });
foreach (var s in await client.Admin.ListSessionsAsync())
    Console.WriteLine($"{s.Id} {s.User} {s.Database} {s.Statement}");
var location = await client.Admin.BackupDatabaseAsync("shop");
```

Use `client.Admin.TakeDatabaseOfflineAsync("shop")` and
`client.Admin.BringDatabaseOnlineAsync("shop")` to change a database's state.
Use `client.Admin.KillSessionAsync(id)` to stop one session or
`client.Admin.DrainAsync(TimeSpan.FromSeconds(30))` to drain the server.

## Running ztsqld

### The data root

```text
/var/lib/ztsqld/default/
  databases/<name>        database directory
  databases/<name>.ztdb   single-file database
  backups/                backups that can open as databases
  _system/                user accounts, roles and which databases are offline
  temp/                   spill files for single-file databases
  ztsqld.json             server configuration
```

`CREATE DATABASE` adds a database under `databases/`. The daemon also discovers
databases copied there at the next start. Restrict access to the data root and
its `_system/` directory to the daemon account.

### Configuration

Command-line flags override `ZTSQLD_*` environment variables, which override
`ztsqld.json`. The parser accepts comments and trailing commas. An unknown
setting stops startup. `init` and `install` include a link to the
[JSON Schema](../schemas/ztsqld.schema.json) for editor completion. The daemon
ignores the optional `$schema` property and never downloads it.

```json
{
  "$schema": "https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/schemas/ztsqld.schema.json",
  "dataRoot": "/var/lib/ztsqld/default",
  "listen": ["0.0.0.0:9663", "unix:/var/lib/ztsqld/default/ztsqld.sock"],
  "tls": { "certificate": "/etc/ztsqld/server.crt", "key": "/etc/ztsqld/server.key" },
  "slowStatementMs": 100,
  "storage": {
    "synchronous": "normal"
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
| `maxConnections` | `ZTSQLD_MAX_CONNECTIONS` | `--max-connections` | `1_024` |
| `maxActiveSessionsPerConnection` | `ZTSQLD_MAX_ACTIVE_SESSIONS_PER_CONNECTION` | `--max-active-sessions-per-connection` | `256` |
| `maxQueryMemoryLimit` | `ZTSQLD_MAX_QUERY_MEMORY_LIMIT` | `--max-query-memory-limit` | No cap |
| `maxDegreeOfParallelism` | `ZTSQLD_MAX_DEGREE_OF_PARALLELISM` | `--max-degree-of-parallelism` | No cap |
| `allowPlaintextNetworkAccess` | `ZTSQLD_ALLOW_PLAINTEXT_NETWORK_ACCESS` | `--allow-plaintext-network-access` | `false` |
| `unixPeerLogins` | `ZTSQLD_UNIX_PEER_LOGINS` | `--unix-peer-logins` | `false` |
| `drainTimeoutSeconds` | `ZTSQLD_DRAIN_TIMEOUT` | `--drain-timeout` | `30` |
| `slowStatementMs` | `ZTSQLD_SLOW_STATEMENT_MS` | `--slow-statement-ms` | Off |

- Endpoints take `host:port` with an IP address, `localhost` or `*`, or use
  `unix:/path`. A non-loopback listener requires TLS by default.
- Client certificate modes are `none`, `verify-ca` and `verify-full`. The two
  verification modes require a PEM file of trusted issuers in `tls.clientCa`.
- Specify sizes in bytes or with a unit such as `"64MiB"`.

### Storage settings

The `storage` object configures all databases. A key under `databases.<name>`
overrides it for that database. Omitted settings keep the engine defaults.
The tables use underscores to group digits. Omit them in numeric JSON values.
Changes apply when the database next opens. Each setting also has a flag and
environment variable. For example, `rowCacheSize` maps to
`--storage-row-cache-size` and `ZTSQLD_STORAGE_ROW_CACHE_SIZE`.

| Setting | Default | What it controls |
| --- | --- | --- |
| `synchronous` | `normal` | With `off`, a crash may lose recent commits. With `normal`, commits survive a process crash. With `full`, commits wait for a disk sync. |
| `autoSyncIntervalMs` | `0` | Interval between write-ahead log syncs under `normal`. Set to `0` to disable periodic syncs. |
| `writeConcurrency` | `optimistic` | With `optimistic`, writers run in parallel and conflicts can be retried. With `serialized`, writers take turns. |
| `busyTimeoutMs` | `5_000` | How long a writer waits for another |
| `rowCacheSize` | `65_536` | Rows and index entries kept for reads by key. Set to `0` to disable. |
| `scanCacheBudget` | No limit | Bytes a table scan reads through the block cache. Set to `0` to bypass it for scans. |
| `ingestLargeTransactions` | `true` | Large inserts merge straight into disk segments at commit |
| `outOfRowThreshold` | `4_096` | The longest TEXT or BLOB value, in bytes, kept inside its row |
| `parallelScanThreshold` | `100_000` | Records a scan must span before it runs in parallel |
| `planBufferLimit` | `16MiB` | The most memory a statement's plan keeps in its batches between executions. A larger plan, such as a join of dozens of tables, is released after it runs and planned again next time. `0` keeps every plan. |

New records accumulate in memory with a write-ahead log. A full mutable segment or
a checkpoint moves records to disk. The periodic compaction, hourly by default,
limits log replay at startup: see `maintainerOptions` below. `PRAGMA wal_checkpoint`
starts a checkpoint immediately. `PRAGMA wal_checkpoint(FULL)` waits for completion.
On an authenticated server, the operation requires the Owner role or an administrator.

#### ZoneTree settings

The storage engine's settings keep ZoneTree's names, so ZoneTree's documentation
describes them: [disk segments](https://zonetree.dev/docs/tuning/disk-segments/),
[read-path caching](https://zonetree.dev/docs/tuning/read-path-caching/) and
[write amplification](https://zonetree.dev/docs/tuning/write-amplification/).
Write times as `hh:mm:ss`, such as `"00:00:10"`. ZoneTree checks the ranges when
the server starts, and an error names the setting.

```json
"storage": {
  "diskSegmentMaxItemCount": 20000000,
  "diskSegmentOptions": { "compressionMethod": "Zstd", "keyCacheSize": 4096 },
  "maintainerOptions": { "periodicCompactionInterval": "00:30:00" }
}
```

Nested settings take their path as a flag and an environment variable: for example,
`--storage-disk-segment-options-key-cache-size` and
`ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_KEY_CACHE_SIZE`.

| Setting | Default | What it controls |
| --- | --- | --- |
| `mutableSegmentMaxItemCount` | `1_000_000` | Records held in memory before the mutable segment moves forward and a merge takes it to disk |
| `diskSegmentMaxItemCount` | `20_000_000` | A merge that makes the disk segment larger moves it into the bottom segments |

`diskSegmentOptions`:

| Setting | Default | What it controls |
| --- | --- | --- |
| `mode` | `MultiPartDiskSegment` | Parts that a merge can reuse, or one file per disk segment (`SingleDiskSegment`) |
| `compressionMethod` | `Zstd` | Compression of disk blocks. `None` can speed reads and increases disk use. |
| `compressionLevel` | `1` | The compression level |
| `compressionBlockSize` | `4MiB` | The size of a compressed block |
| `maximumRecordCount`, `minimumRecordCount` | `3_000_000`, `1_500_000` | Target record counts of a multi-part disk segment's parts |
| `keyCacheSize`, `valueCacheSize` | `1_024` | Keys and values in the circular caches checked before the block cache |
| `materializedEntryCacheSize` | `65_536` | Materialized 16-entry chunks cached per decompressed block. Set to `0` to disable. |
| `searchHintPrefetchSize` | `16` | Adjacent entries read ahead once lookups run in order. Set to `0` to disable. |
| `keyCacheRecordLifetime`, `valueCacheRecordLifetime` | `00:00:10` | How long a cached key or value stays |
| `defaultSparseArrayStepSize` | `64` | Spacing between disk records sampled in memory. Smaller steps narrow searches and use more memory. ZoneTree's own default is `1_024`. |

`maintainerOptions`, for the background merges and caches:

| Setting | Default | What it controls |
| --- | --- | --- |
| `mergeThreshold` | `0` | The record count in read-only segments that, once exceeded, starts a merge |
| `maximumReadOnlySegmentCount` | `64` | The read-only segment count that, once exceeded, starts a merge |
| `minimumBottomSegmentsToMerge` | `4` | Bottom segments that merge size-tiered. Below `2`, they do not merge. |
| `bottomSegmentsSizeRatio` | `2` | The size ratio of the bottom segments merge policy |
| `enableInactiveCacheCleanup` | `true` | Releases unread disk blocks and cached records past their lifetimes |
| `blockCacheLifetime` | `00:01:00` | How long an unread disk block stays cached |
| `inactiveBlockCacheCleanupInterval` | `00:00:30` | How often the inactive caches are cleaned |
| `enablePeriodicCompaction` | `true` | Moves the records in memory to disk on a timer, to limit log replay at startup |
| `periodicCompactionInterval` | `01:00:00` | The time between periodic compactions |

Single-file databases also accept container options under `storage.singleFile`.
For example, set `"singleFile": { "journalSize": "4MiB" }` or use
`ZTSQLD_STORAGE_SINGLE_FILE_JOURNAL_SIZE`.

| Setting | Default | What it controls |
| --- | --- | --- |
| `maximumExtentSize` | `4MiB` | The largest extent a file gets at once. Use a multiple of 4_096 |
| `journalSize` | `1MiB` | The journal of a new container. Use a multiple of 4_096 from 64 KiB to 1 GiB |
| `rangeSyncLimit` | `1MiB` | The most unsynced data of one file a sync writes back on its own |
| `wholeSyncThreshold` | `256KiB` | Below this much unsynced data elsewhere, a sync covers the whole container. A negative value disables it. |
| `truncateThreshold` | `16MiB` | The free tail at which the file is truncated |
| `maximumPreallocation` | `256MiB` | Preallocation limit in multiples of 4_096 bytes. Set to `0` to disable. |
| `punchThreshold` | `0` | Reclaim space for released extents at least this large. Set to `0` to disable. |

### Tuning a host for latency

For short bursts on plain loopback TCP, the client can read replies on the calling
thread and the server can temporarily assign a dedicated thread to the connection.
The transport reduces polling when replies slow down or concurrency rises.
See the [CPU and memory measurements](perf-query.md#cpu-and-memory-under-sustained-load).

CPU idle states can affect tail latency, as can the .NET option
`DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=1`. Inline completions put socket
work, including TLS decryption, on a small set of .NET threads. Measure with
your workload before changing host power settings or enabling inline completions.

## Observability

- Subscribe to the `ZoneTree.Sql.Server` and `PureGate.Socket` meters. The SQL meter
  reports execution time, statements, errors by code, rows sent, connections,
  sessions, open transactions and the age of the oldest transaction. Use
  `AddMeter("ZoneTree.Sql.Server")` in OpenTelemetry or run
  `dotnet-counters monitor --counters ZoneTree.Sql.Server`.
- Set `slowStatementMs` in the daemon or configure `SlowStatementThreshold` and
  `SlowStatementLog` in a host application. The log includes the session, user,
  client address, database, SQL, duration, rows and error.
- Inspect running work with `zt_sessions()`, `.sessions` or `ListSessionsAsync`.
