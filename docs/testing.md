# Testing ZoneTree.Sql.Server

Besides the unit and integration tests (`dotnet test`), three tools check what tests alone cannot: that the server
returns exactly what the embedded engine returns, that commits survive dropped connections and crashes, and that no
request a client can send harms the server.

## Test the daemon

The [daemon tests](../tests/ZoneTree.Sql.Server.Daemon.Tests) exercise real
listeners, authentication, backups, process recovery and graceful shutdown.
Linux installer tests simulate systemd and service accounts in a temporary
directory. Windows path and preview tests run without service registration.

On disposable Linux, Windows and macOS runners, `NativeInstanceTests` installs
two named services under the same OS account on separate ports. It verifies distinct PIDs, SQL credentials
and data, then holds one SQL session open while it stops, starts, upgrades and
removes the other service. The test removes the registrations. Data, service
accounts and logs can remain on the host. Normal local test runs skip native
service registration unless you set the matching environment variable below.

On a disposable Linux host with systemd and passwordless `sudo`, run

```sh
dotnet publish tools/ZoneTree.Sql.Server.Daemon -c Release -r linux-x64 -o ./publish/linux
ZTSQLD_TEST_LINUX_SERVICE="$PWD/publish/linux/ztsqld" \
  dotnet test tests/ZoneTree.Sql.Server.Daemon.Tests -c Release --filter FullyQualifiedName~NativeInstanceTests
```

The Windows CI runner also publishes a native executable and exercises
installation, startup, SQL, restart, upgrade, administrator drain, logging
and removal through the Windows Service Control Manager. To run that test
locally, use an elevated PowerShell on a disposable Windows host with no
`ztsqld-integration` service installed. It creates a real service and test directories
under Program Files and ProgramData.

```powershell
dotnet publish tools/ZoneTree.Sql.Server.Daemon -c Release -r win-x64 -o ./publish/windows
$env:ZTSQLD_TEST_WINDOWS_SERVICE = (Resolve-Path .\publish\windows\ztsqld.exe).Path
dotnet test tests/ZoneTree.Sql.Server.Daemon.Tests -c Release --filter "FullyQualifiedName~WindowsServiceTests|FullyQualifiedName~NativeInstanceTests"
Remove-Item Env:ZTSQLD_TEST_WINDOWS_SERVICE
```

The macOS jobs install the native .NET tool from a local NuGet feed on
Apple Silicon and Intel. They register a real LaunchDaemon, connect over TLS,
write and read SQL data, exercise manual and automatic registration, restart
after a crash, upgrade, drain and reinstall with the original data.

To run the service test locally, use a disposable Mac with passwordless
`sudo` and no existing `dev.zonetree.ztsqld.integration` service. Run the tests as the
ordinary user. Only service operations use `sudo`. The test removes its
registration and data. The dedicated account and service logs remain.

```sh
dotnet publish tools/ZoneTree.Sql.Server.Daemon -c Release -r osx-arm64 -o ./publish/macos
ZTSQLD_TEST_MACOS_SERVICE="$PWD/publish/macos/ztsqld" \
  dotnet test tests/ZoneTree.Sql.Server.Daemon.Tests -c Release --filter "FullyQualifiedName~MacOSServiceTests|FullyQualifiedName~NativeInstanceTests"
```

Use `osx-x64` on an Intel Mac. Without `ZTSQLD_TEST_MACOS_SERVICE`, the test
suite leaves launchd untouched.

## Same results as embedded: the remote sqllogictest runner

A statement must return the same rows, types and errors through the server as it does embedded.
`tools/ZoneTree.Sql.Server.Slt` runs SQLite's sqllogictest corpus through a server inside the runner's process, with
a fresh database and server for each file, under the `skipif` and `onlyif` rules of ZoneTree.Sql's own runner. With
`--both`, it also runs each record embedded: both results must match the expected one, and the remote result must
match the embedded one byte for byte, including every value's type and digits, the columns, the change counts and
the errors.

```bash
python3 scripts/fetch-slt-corpus.py select     # or evidence, index, random, all; into tests/corpus/
dotnet build tools/ZoneTree.Sql.Server.Slt -c Release
dotnet tools/ZoneTree.Sql.Server.Slt/bin/Release/net11.0/ZoneTree.Sql.Server.Slt.dll tests/corpus --both --quiet
```

| Option | Effect |
| --- | --- |
| `--embedded` | Runs the records embedded only |
| `--transport unix\|tcp`, `--socket <path>` | How the runner reaches its server |
| `--batch-bytes <n>` | The rows of a response and of each streamed batch; `1` streams every result a row at a time |
| `--filter <text>` | Runs only the files whose path contains the text |
| `--stop-on-first`, `--failures <n>` | Stops at the first failure, or lists up to n |
| `--slow <ms>` | Reports records slower than this |
| `--quiet` | Prints the summary only |

`ZTSQL_OUT_OF_ROW_THRESHOLD=n` and `ZTSQL_SLT_DISK=1` run ZoneTree.Sql's modes of those names. CI runs the select
and evidence files both ways, then again with every value stored out of row and one row per batch.

The whole corpus, 5,939,794 records, gives the embedded results through the server, as it is and with every value
out of row and a row per batch. The same 82 records fail both ways: the `COALESCE` and `CASE` typing difference
documented in ZoneTree.Sql's
[differences.md](https://github.com/ZoneTree/ZoneTree.Sql/blob/main/docs/differences.md).

## Commits kept, and kept once: chaos and crash campaigns

In both campaigns, clients transfer money between accounts, each transfer an atomic batch with a ledger row of its
own. Afterwards every acknowledged transfer must be in the ledger, every ledger row must be a transfer a client
made, and each balance must be what the ledger says: no transfer is lost, applied twice or applied in part.

- **`ChaosTests`** runs the clients through a proxy that cuts connections at random while an administrator kills
  sessions, and checks that the server lets go of every session. `ZTSQL_CHAOS_SECONDS` and `ZTSQL_CHAOS_SEED` set
  its length and seed.
- **`AKilledDaemonKeepsEveryAcknowledgedCommit`** terminates ztsqld in the middle of commits, restarts it
  and verifies the ledger and account balances after each crash. `ZTSQL_CRASH_ROUNDS` and `ZTSQL_CRASH_SEED`
  set its rounds and seed.

Test runs keep both short. A two-minute chaos run acknowledged 7.3 million transfers, and twelve crash rounds
146,000, with none lost, doubled or split.

## Nothing a client sends harms the server: the protocol fuzzer

A malformed request must get the protocol's error, and nothing a client sends may crash, hang or exhaust the
server. `tools/ZoneTree.Sql.Server.Fuzz` runs a server in its own process, with users of every role and an
administration host, and sends it frames in two ways:

- **At the request handler, called directly:** random bytes; valid requests changed field by field (varints at the
  edges of the types they are read as, lengths that do not match their data, value tags, flags, statement numbers,
  keys and counts, nested and garbled SQL, administration statements and their parameters); and valid requests that
  drive sessions, statement numbers, cursors, large values and transactions on the same sessions.
- **Over TCP and a Unix socket:** the same frames through PureGate.Socket, with cancels, deadlines, connections cut
  while requests run, and raw bytes before and after the handshake.

Every response and stream must be well formed, with no `Internal` error and no failure in the transport, and no
frame may hang. Throughout, a control session on its own connection must keep answering, new connections must log
in, and the live heap must not grow. At the end, a drain and the shutdown must finish with no session or connection
left, and `PRAGMA integrity_check` must pass. A worker's frames repeat with the seed; a failure is written, with its
frame and the worker's last frames, under `--out`.

```bash
dotnet build tools/ZoneTree.Sql.Server.Fuzz -c Release
dotnet tools/ZoneTree.Sql.Server.Fuzz/bin/Release/net11.0/ZoneTree.Sql.Server.Fuzz.dll --mode both --frames 1000000 --seed 1
```

| Option | Effect |
| --- | --- |
| `--mode handler\|socket\|both` | Where the frames go |
| `--frames <n>`, `--socket-frames <n>` | Frames at the handler, and over sockets (a twentieth of `--frames` by default) |
| `--parallel <n>`, `--first-worker <n>` | Workers; with `--parallel 1`, one worker of a run |
| `--max-nesting <n>` | How deep generated SQL nests; 2,000 by default, past ZoneTree.Sql's limit of 400, which must refuse it |
| `--hang-seconds <n>`, `--progress <s>` | When a frame counts as hung; how often progress prints |
| `--out <directory>` | Where failures go; `$TMPDIR/ztsql-fuzz` by default |
| `--stop-on-failure`, `--trace`, `--replay <trace>` | Stop at the first failure; record every frame; replay a recording |

An `Internal` error caused by one of ZoneTree.Sql's bugs listed in `KnownBugs.cs` is counted rather than failed;
none is listed now. CI runs 200,000 frames at the handler and 20,000 over sockets with seed 1.

The campaigns so far found nine bugs in the server and eleven in ZoneTree.Sql, each fixed with a test: among them a
statement-number memory bomb, timeouts that overflowed, deep nesting that overflowed the stack, a parse cache bounded
by count alone, and a query that read on after its read-only transaction ended. The longest runs were 100 million
frames at the handler and 5 million over sockets, whose only failures were ZoneTree.Sql bugs since fixed, and, after
the last fix, 52 million frames at the handler with no failure.
