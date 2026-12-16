# Running ztsqld on Windows and Linux

`ztsqld` is the ZoneTree.Sql database server. Use `ztsql`, the separate SQL
shell, to connect to it. A single daemon serves all databases in one data
directory. Each client chooses its database when it opens a session.

[Install](#install-the-command) · [First connection](#start-in-the-foreground) · [Windows service](#windows-service) · [Linux service](#linux-service) · [Commands](#command-reference) · [Configuration](#configuration) · [Upgrade](#upgrade) · [Troubleshooting](#troubleshooting)

## Install the command

### Install the .NET tool

With the .NET 10 SDK or later, install `ztsqld` from NuGet in PowerShell or Bash.

```sh
dotnet tool install --global ZoneTree.Sql.Server.Daemon
ztsqld --version
ztsqld --help
```

The SDK selects the native executable for Windows or Linux on x64 or Arm64.
The global tool belongs to your user account. You can now
[start in the foreground](#start-in-the-foreground) or
[install a service](#install-a-service).

### Use a standalone executable

The native executable runs without the .NET SDK or runtime.
[Download and verify a Linux archive](server-guide.md#verify-a-linux-archive)
or [build from source](../README.md#building-from-source) on the target OS.
Run the command for your platform from the repository root.
Choose the Arm64 identifier on an Arm64 build host.

| Host | x64 | Arm64 |
| --- | --- | --- |
| Windows | `win-x64` | `win-arm64` |
| Linux | `linux-x64` | `linux-arm64` |

```powershell
dotnet publish tools/ZoneTree.Sql.Server.Daemon -c Release -r win-x64 -o ./publish/windows
.\publish\windows\ztsqld.exe --version
```

```bash
dotnet publish tools/ZoneTree.Sql.Server.Daemon -c Release -r linux-x64 -o ./publish/linux
./publish/linux/ztsqld --version
```

The examples below assume `ztsqld` is on PATH. From the directory containing
the executable, use `.\ztsqld.exe` in PowerShell or `./ztsqld` in Bash.
A framework-dependent build can run in the foreground. Service installation
and upgrades require a native executable because the service gets its own copy.

## Start in the foreground

Choose a directory you can write. Run `init` once and enter an administrator
password twice at the hidden prompt. Keep the second command running.

```sh
ztsqld init --data ./data --admin admin
ztsqld run --data ./data
```

`init` creates `main`, the `_system` user database and a sample `ztsqld.json`.
It refuses to reinitialize an existing root. On subsequent starts, run only
`ztsqld run --data ./data`.

Open another terminal and check the connection. The shell prompts for the
password you just set. A successful query returns `42`.

```sh
dotnet tool install --global ZoneTree.Sql.Cli
ztsql zt://admin@127.0.0.1/main "SELECT 42"
```

For an application account, connect interactively with
`ztsql zt://admin@127.0.0.1/main`, then enter the following in the shell.
`.set-user` prompts for a separate password.

```text
CREATE DATABASE shop;
.set-user app --role shop=write
.quit
```

Connect as `app` with `ztsql zt://app@127.0.0.1/shop`. See
[administration](server-guide.md#administration) for users, roles and sessions.

Press **Ctrl+C** in the server terminal to stop it. Before starting a service,
stop any foreground process using the same port or data directory.

## Install a service

The wizard previews the executable, account, data directory, listeners and
startup settings. It asks for confirmation before applying the plan.
`install --dry-run` skips passwords and changes. The default installation
initializes fresh data, starts immediately and enables automatic startup.

| Setting | Windows | Linux |
| --- | --- | --- |
| Manager | Windows Service Control Manager | systemd |
| Service name | `ztsqld` | `ztsqld.service` |
| Default identity | `NT SERVICE\ztsqld` | `ztsqld` |
| Default executable | `C:\Program Files\ZoneTree.Sql\ztsqld.exe` | `/usr/local/bin/ztsqld` |
| Default data | `C:\ProgramData\ZoneTree.Sql` | `/var/lib/ztsqld` |
| Service log | Windows Application log, source `ztsqld` | systemd journal |

The service always uses its own executable. An update or removal of your
personal .NET tool leaves the installed service running its current version.

### Windows service

Open PowerShell as Administrator for installation and service changes.
Use the same Windows account that installed the global tool.

```powershell
ztsqld install --dry-run
ztsqld install
ztsqld status
ztsqld logs --follow
```

Windows manages the [virtual service account](https://learn.microsoft.com/windows-server/identity/ad-ds/manage/understand-service-accounts#virtual-accounts).
It needs no password from you. The wizard asks for the first **SQL**
administrator password on a new installation.

Use separate local directories for the executable and data. For example,
to place data on a second drive, run `ztsqld install --data 'D:\SQL Data'`.
Use an administrator-owned location with Windows access control lists (ACLs).
The installer checks the paths for links and junctions. New data and `_system`
directories grant access to the service, Administrators and SYSTEM. Grant the
service read access to any external TLS certificate and private key.

To inspect the service outside the daemon, use `Get-Service ztsqld` or open
**Services**. In Event Viewer, open **Windows Logs → Application** and filter
on the `ztsqld` source. The service reports running after its listeners are
ready. Windows is configured to restart it after an unexpected process failure.

### Linux service

For a global .NET tool, use the full tool path with `sudo`. This selects the intended version even when the administrator has a different PATH.

```bash
ztsqld install --dry-run
sudo "$HOME/.dotnet/tools/ztsqld" install
ztsqld status
ztsqld logs --follow
```

For a standalone executable, run `sudo ./ztsqld install` from the extracted
directory. The installer uses a dedicated account and a root-owned executable.
New data directories use mode `0750`. The credential directory uses `0700`.

Use `systemctl status ztsqld.service` or `journalctl -u ztsqld.service -n 50`
for direct inspection. The daemon sends readiness and stopping notifications
to systemd. For socket activation, use the [manual service and socket units](../tools/ZoneTree.Sql.Server.Daemon/deploy)
together. Activated sockets take precedence over `listen`. The installer
refuses to take over a manual unit or an enabled or active socket unit.

### Unattended installation

Store one nonempty line in a protected password file. The installer reads
`--admin-password-file` first, then `ZTSQLD_ADMIN_PASSWORD`. Keep the password
out of command arguments and shell history. The data root stores a SCRAM
verifier. You can remove the input file after successful initialization.

**PowerShell as Administrator**

```powershell
ztsqld install --non-interactive --admin-password-file 'C:\secrets\ztsqld.txt'
```

**Bash**

```bash
sudo "$HOME/.dotnet/tools/ztsqld" install --non-interactive \
  --admin-password-file /run/secrets/ztsqld
```

For foreground setup, `init` reads `ZTSQLD_ADMIN_PASSWORD`, a terminal prompt
or one line from redirected standard input. `--admin-password-file` belongs
to `install`.

### Installer options

| Option | Effect |
| --- | --- |
| `--bin-dir <dir>` | Choose the service executable directory. Use an absolute path. |
| `--data <dir>` | Choose the data directory. On first install, `ZTSQLD_DATA_ROOT` can supply the default. |
| `--admin <name>` | Set the first SQL administrator. The installer defaults to `admin`. |
| `--admin-password-file <file>` | Read the initial SQL password from a protected file. |
| `--listen <endpoint>` | Repeat for multiple listeners. A service socket path must be absolute and under the data directory. |
| `--tls-certificate <pem>`, `--tls-key <pem>` | Supply absolute paths to existing PEM files readable by the service. |
| `--no-start` | Skip starting now. An already running service keeps running. |
| `--no-enable` | Skip enabling automatic startup. An existing boot setting stays unchanged. |
| `--service-user <user>` | Choose a dedicated, unprivileged Linux account. |
| `--grant-data-access` | On Linux, allow the reviewed directory group and access changes. On Windows, allow replacing the data and `_system` directory ACLs. Review existing access before using it. |
| `--take-system-ownership` | On Linux, allow transferring the existing `_system` database to the service account. |
| `--dry-run` | Preview `install`, `upgrade` or `uninstall` without changes. |
| `--non-interactive` | Accept defaults and supplied flags without prompts. Required to apply changes with redirected input or output. |

### Reuse existing data

Stop the process using the data. Back up the entire root before changing
permissions. Give `install --data` the absolute path to the root containing
`_system`. Omit the administrator, password file, listener and TLS options.
The installer keeps the existing users, databases and configuration. It refuses
to initialize a nonempty directory that lacks `_system`.

Review the paths and permissions in the wizard. On Windows, child objects with
explicit permissions or disabled inheritance can require separate attention.
On Linux, make sure the service account can traverse parent directories and
read and write every database. Keep TLS files accessible to that account.

Running `install` again keeps the existing executable and service paths.
To change paths or the Linux account, uninstall while keeping the data, then
reinstall with the new settings. Moving data between paths requires reviewing
absolute paths in `ztsqld.json`, especially socket and certificate paths.

## Command reference

| Command | What it does |
| --- | --- |
| `ztsqld init --data <dir> --admin <name>` | Initialize an offline data root once. |
| `ztsqld run --data <dir>` | Serve the data in the foreground. |
| `ztsqld install` | Review and register the service. |
| `ztsqld status` | Show state, boot setting and paths. Returns zero when running. |
| `ztsqld logs` | Show the last 50 service entries. Add `--follow` for live output and press Ctrl+C to leave. |
| `ztsqld start` | Start the service and wait for readiness. |
| `ztsqld stop` | Drain sessions, checkpoint and stop the service. |
| `ztsqld restart` | Stop gracefully and start with the current configuration. |
| `ztsqld upgrade` | Replace the installed executable from the new version. |
| `ztsqld uninstall` | Remove the registered service and its executable. Keep the data. |
| `ztsqld --version` | Show the daemon, server and engine versions of the invoked executable. |
| `ztsqld <command> --help` | Show options, defaults and examples for a command. |

Use an elevated PowerShell or `sudo` for service changes. `--no-color` and
`NO_COLOR` disable terminal colors. Redirected foreground output contains
timestamped log lines. The CLI normally returns `0` on success, `1` on
operational failure and `2` for invalid arguments or configuration.

## Configuration

`run` reads `--config` or `ZTSQLD_CONFIG` when set. Otherwise it looks for
`ztsqld.json` in the specified data directory, then in the working directory.
Flags override environment variables, which override the file. The service
passes `--data` explicitly. Edit the service's file and restart to apply changes.
Environment variables in an interactive shell apply to processes it launches.
Configure service variables through the service manager.

`init` and `install` default to `127.0.0.1:9663` and add `ztsqld.sock` under
the data directory when the OS and path length permit. An explicit Unix socket
replaces that generated socket. For TCP alone, set `listen` to a list of TCP
addresses in the file, or override it for one foreground run.

```sh
ztsqld run --data ./data --listen 127.0.0.1:9777 --drain-timeout 45
```

Both platforms support password authentication, TLS and client certificates.
Unix socket **peer login** uses Linux credentials and is disabled by default.
Other platforms reject `unixPeerLogins: true`. Use TCP for a portable client
configuration.

For remote clients, use a certificate matching the server's DNS name and
restrict network access to the intended clients. The daemon requires TLS
outside loopback by default. This example replaces the listener and TLS
settings in a Windows service configuration. Use absolute Linux paths on Linux.

```json
{
  "listen": ["0.0.0.0:9663"],
  "tls": {
    "certificate": "C:/Certificates/db.example.com.crt",
    "key": "C:/Certificates/db.example.com.key"
  },
  "drainTimeoutSeconds": 30
}
```

Connect using `ztsql "zt://app@db.example.com/shop?tls=VerifyFull"`.
Keep the existing `dataRoot` if you also run with `--config` alone.
The [configuration reference](server-guide.md#configuration) lists every
server setting, flag and environment variable. See also
[storage settings](server-guide.md#storage-settings), [mutual TLS](server-guide.md#security)
and the [JSON schema](../schemas/ztsqld.schema.json).

## Shutdown and backups

Ctrl+C, SIGTERM on Linux, a Windows service stop and an administrator's
`SHUTDOWN` request all use the daemon's drain procedure. The server stops
accepting new work, allows active work to finish for up to `drainTimeoutSeconds`
(default 30), rolls back remaining transactions and checkpoints the databases.
Allow extra time for checkpoints when setting service or container timeouts.

An administrator can back up a running database from a different session.
Use a fresh destination name for each backup.

```sql
BACKUP DATABASE shop TO 'before-upgrade' AS SINGLE FILE;
```

The result is a path under `backups/` in the data root. Copy backups off the
host. A database backup covers that database. Preserve `_system/` and
`ztsqld.json` separately, for example in a full copy of the stopped server's
[data root](server-guide.md#the-data-root). To verify a single-file backup,
copy it into `databases/` under a new name ending in `.ztdb` while the server
is stopped. Start the server and query the restored database before relying
on it for recovery.

## Upgrade

Back up the data first. Update the global tool as the user who installed it.

```sh
dotnet tool update --global ZoneTree.Sql.Server.Daemon
```

For a foreground server, stop and start it with the updated tool.
For a service, run `upgrade` from the updated tool to replace the service copy.

**PowerShell as Administrator**

```powershell
& "$HOME\.dotnet\tools\ztsqld.exe" upgrade --dry-run
& "$HOME\.dotnet\tools\ztsqld.exe" upgrade
ztsqld status
```

**Bash**

```bash
sudo "$HOME/.dotnet/tools/ztsqld" upgrade --dry-run
sudo "$HOME/.dotnet/tools/ztsqld" upgrade
ztsqld status
```

With standalone executables, invoke `upgrade` from the new download directory.
A running service drains and restarts. A stopped service stays stopped.
If the new executable fails to start, the installer attempts to restore the
previous executable and restart it. Rollback covers the executable only.
Check the service log for the startup version and verify a query after upgrading.

## Remove a service or tool

Run `ztsqld uninstall --dry-run` to review the paths. Run `ztsqld uninstall`
in elevated PowerShell or `sudo ztsqld uninstall` on Linux. On Windows, use
the tool or a separate executable so Windows can remove the service copy.
The data, accounts, configuration and backups remain available for reuse.

**`uninstall --purge` permanently erases the entire data directory, including
backups.** It requires an interactive terminal and the exact path typed back
at the prompt. Verify your off-host backups first.

Remove the global tool separately with
`dotnet tool uninstall --global ZoneTree.Sql.Server.Daemon`.

## Troubleshooting

| Symptom | Check |
| --- | --- |
| The shell can't find `ztsqld` | Run `dotnet tool list --global`. Check `$HOME/.dotnet/tools` on Linux or `$HOME\.dotnet\tools` on Windows in PATH. |
| Startup reports no `_system` | Check `--data` and `status`. Use `init` only for a new root. |
| The port is busy | Stop the other foreground process or service, or pick a different TCP port and update the client. |
| The service starts but a database is missing | Read `ztsqld logs` for `cannot open database`. Verify its path, name and service account permissions. |
| TLS fails only under the service | Use absolute paths and verify the service identity can read the certificate and key. Check the DNS name and trust chain on the client. |
| The installer refuses a path or registration | Check ownership, links and mount points. Review any manually edited unit or service registration before replacing it. |
| A SQL statement appears in logs | `slowStatementMs` includes SQL text and can expose literal values. Set it to `0` to disable slow statement logging and restrict log access. |
