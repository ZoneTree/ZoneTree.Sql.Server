# Running ztsqld on Windows, Linux and macOS

`ztsqld` is the ZoneTree.Sql database server. Use `ztsql`, the separate SQL
shell, to connect to it. Each daemon serves the databases in one data
directory. Install multiple instances to run separate server processes.

[Install](#install-the-command) · [First connection](#start-in-the-foreground) · [Named instances](#named-instances) · [Windows service](#windows-service) · [Linux service](#linux-service) · [macOS service](#macos-service) · [Commands](#command-reference) · [Configuration](#configuration) · [Upgrade](#upgrade) · [Troubleshooting](#troubleshooting)

## Install the command

### Install the .NET tool

With the .NET 10 SDK or later, install `ztsqld` from NuGet in PowerShell, Bash or zsh.

```sh
dotnet tool install --global ZoneTree.Sql.Server.Daemon
ztsqld --version
ztsqld --help
```

The SDK selects the native executable for Windows, Linux or macOS on x64 or Arm64.
The global tool belongs to your user account. You can now
[start in the foreground](#start-in-the-foreground) or
[install a service](#install-a-service).

### Use a standalone executable

The native executable runs without the .NET SDK or runtime.
[Download and verify a Linux archive](server-guide.md#verify-a-linux-archive)
or [build from source](../README.md#building-from-source) on the target OS.
Run the command for your platform from the repository root.
Use `osx-arm64` on Apple Silicon and `osx-x64` on Intel Macs. Install the Xcode command line tools to build on macOS.

| Host | x64 | Arm64 |
| --- | --- | --- |
| Windows | `win-x64` | `win-arm64` |
| Linux | `linux-x64` | `linux-arm64` |
| macOS | `osx-x64` | `osx-arm64` |

```powershell
dotnet publish tools/ZoneTree.Sql.Server.Daemon -c Release -r win-x64 -o ./publish/windows
.\publish\windows\ztsqld.exe --version
```

```bash
dotnet publish tools/ZoneTree.Sql.Server.Daemon -c Release -r linux-x64 -o ./publish/linux
./publish/linux/ztsqld --version
```

```sh
dotnet publish tools/ZoneTree.Sql.Server.Daemon -c Release -r osx-arm64 -o ./publish/macos
./publish/macos/ztsqld --version
```

The examples below assume `ztsqld` is on PATH. From the directory containing
the executable, use `.\ztsqld.exe` in PowerShell or `./ztsqld` in Bash or zsh.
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

## Named instances

Install the tool once. Each `install --name <name>` registers a separate OS
service with its own process, executable, data directory, configuration,
SQL users and logs. Each process has its own managed heap. A garbage collection
in one process pauses only that process, even when both services run under the
same OS account. All processes still share the machine's CPU, memory and disk.
The installer doesn't set resource quotas.

Each instance can serve multiple databases. For example, put a reporting
database in its own instance to keep its GC pauses and maintenance windows
independent of an application database. Clients connect using the same API.

The installer asks for **Service name** first. Press Enter to select `default`
or type a name to create or reopen an instance. Supply `--name` to skip this
prompt. Unattended installs and other service commands without `--name`
select `default`, including for removal.

Names are case-insensitive and stored in lowercase. Start with an ASCII letter or digit.
You can also use dots, underscores and hyphens after the first character.
Avoid trailing dots and reserved device names such as `con` and `com1`.

### Run two servers on one machine

Choose two free ports. Skip the first installation if you already have
`default` on port 9663. Set a separate administrator password in each wizard.

**PowerShell as Administrator**

```powershell
ztsqld install --listen 127.0.0.1:9663
ztsqld install --name analytics --listen 127.0.0.1:9664
```

**Linux and macOS**

```sh
sudo "$HOME/.dotnet/tools/ztsqld" install --listen 127.0.0.1:9663
sudo "$HOME/.dotnet/tools/ztsqld" install --name analytics --listen 127.0.0.1:9664
```

The client selects the server by endpoint and the database by name. Both
servers below have a database called `main`. Use the password for the selected
server at each prompt.

```sh
ztsqld instances
ztsqld status --name analytics
ztsql zt://admin@127.0.0.1:9663/main "SELECT 1"
ztsql zt://admin@127.0.0.1:9664/main "SELECT 2"
```

`instances` lists installed services, including stopped ones. It shows the
name, state, [startup setting](#control-startup), PID when available, installed
version, configured listeners and data directory. Foreground processes are outside this list. Run with administrator
privileges to read private configurations and see Windows PIDs. When a config
is private, the listener list can reflect the last installation or upgrade.

### Manage one instance

Use the same name with `status`, `logs`, `start`, `stop`, `restart`,
`autostart`, `disable`, `enable`, `upgrade` and `uninstall`. For example, in elevated PowerShell run
`ztsqld restart --name analytics`. On Linux and macOS use
`sudo "$HOME/.dotnet/tools/ztsqld" restart --name analytics`. Use
`logs --name analytics --follow` to watch only its log.

Omit `--listen` to select an available loopback port starting at 9663.
The wizard offers another port if yours is busy. Press Enter to accept it or
enter a different port. In automation, specify `--listen` when clients expect
a fixed port. Use `--no-start` to register a service before the port is free.
A stopped instance with the same configured endpoint triggers a warning.
Use separate data trees and executable paths so each instance can be upgraded
and removed independently.

Keep ports distinct when editing `ztsqld.json` yourself. Restart the affected
service to apply changes. To reuse an existing data directory, omit `--listen`
and the initial administrator options.

### Listen only on a Unix socket

Supply a single `--listen unix:<absolute-path>` under the data directory.
The daemon opens no TCP port. In the wizard, enter the same `unix:...` value
at the listen address prompt. The client needs permission to traverse the
directory and connect to the socket.

This Linux example runs the instance under your current non-root account so
you can connect directly from the same account.

```sh
sudo "$HOME/.dotnet/tools/ztsqld" install --name local --service-user "$(id -un)" \
  --listen unix:/var/lib/ztsqld/local/ztsqld.sock
ztsql 'zt+unix://admin@/var/lib/ztsqld/local/ztsqld.sock?database=main' "SELECT 42"
```

On macOS, quote the path with spaces. The connection URL encodes each space as `%20`.

```sh
sudo "$HOME/.dotnet/tools/ztsqld" install --name local --service-user "$(id -un)" \
  --listen 'unix:/Library/Application Support/ZoneTree/local/data/ztsqld.sock'
ztsql 'zt+unix://admin@/Library/Application%20Support/ZoneTree/local/data/ztsqld.sock?database=main' "SELECT 42"
```

On Windows hosts with Unix domain socket support, use a local drive path.
Run both commands from elevated PowerShell so the client can reach the socket
in the service's data directory.

```powershell
ztsqld install --name local --listen 'unix:C:\ProgramData\ZoneTree.Sql\local\ztsqld.sock'
ztsql --server 'Unix Socket=C:\ProgramData\ZoneTree.Sql\local\ztsqld.sock;Database=main;User=admin' "SELECT 42"
```

For an existing service, set `listen` in its `ztsqld.json` to an array containing
only the socket endpoint and restart it. For example, on Linux use
`"listen": ["unix:/var/lib/ztsqld/local/ztsqld.sock"]`.

## Install a service

The wizard previews the executable, account, data directory, listeners and
startup settings. It asks for confirmation before applying the plan.
`install --dry-run` skips passwords and changes. The default installation
initializes fresh data, starts the server and sets it to start at boot.
Replace `<name>` below with the instance name, including `default`.

| Setting | Windows | Linux | macOS |
| --- | --- | --- | --- |
| Manager | Windows Service Control Manager | systemd | launchd |
| Service name | `ztsqld-<name>` | `ztsqld-<name>.service` | `dev.zonetree.ztsqld.<name>` |
| Default identity | `NT SERVICE\ztsqld-<name>` | `ztsqld` | `_ztsqld` |
| Default executable | `C:\Program Files\ZoneTree.Sql\<name>\ztsqld.exe` | `/usr/local/lib/ztsqld/<name>/ztsqld` | `/Library/Application Support/ZoneTree/<name>/bin/ztsqld` |
| Default data | `C:\ProgramData\ZoneTree.Sql\<name>` | `/var/lib/ztsqld/<name>` | `/Library/Application Support/ZoneTree/<name>/data` |
| Service log | Windows Application log, source `ztsqld-<name>` | systemd journal by unit | `/Library/Logs/ZoneTree/<name>/ztsqld.log` |

The service always uses its own executable. An update or removal of your
personal .NET tool leaves the installed service running its current version.

### Choose the service account

The service account runs the process. The SQL administrator manages users and
databases inside it. The default OS identities require no password from you.
Every fresh data directory still needs an SQL administrator password.

You can use the same `--service-user` for several instances. Processes under
one account have the file access granted to that account. Choose separate
accounts when you also need separate file permissions.

On Linux, supply an existing non-root username or let the installer create a
service account. On macOS, use an existing non-root short name or let the
installer create `_ztsqld`. For example, to use the account `dbsvc` on either OS, run

```sh
sudo "$HOME/.dotnet/tools/ztsqld" install --name sales --service-user dbsvc
sudo "$HOME/.dotnet/tools/ztsqld" install --name reports --service-user dbsvc
```

On Windows, use an existing local or domain user with the
[Log on as a service right](https://learn.microsoft.com/windows/win32/ad/granting-logon-as-service-right-on-the-host-computer).
The wizard prompts separately for the Windows password and the first SQL
password. For unattended setup, use two protected files.

```powershell
ztsqld install --name reports --service-user '.\dbsvc' --non-interactive --service-password-file 'C:\secrets\windows.txt' --admin-password-file 'C:\secrets\sql.txt'
```

The installer passes the service password directly to the
[Windows Service Control Manager](https://learn.microsoft.com/windows/win32/api/winsvc/nf-winsvc-createservicew).
It stays out of command arguments and `ztsqld.json`. Omit the service password
for the default virtual account, `NT AUTHORITY\LocalService`,
`NT AUTHORITY\NetworkService`, or a managed service account ending in `$`.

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

To inspect the service outside the daemon, use `Get-Service ztsqld-default` or open
**Services**. In Event Viewer, open **Windows Logs → Application** and filter
on the `ztsqld-default` source. The service reports running after its listeners are
ready. Windows is configured to restart it after an unexpected process failure.

### Linux service

For a global .NET tool, use the full tool path with `sudo`. `sudo` searches only
system directories, so `sudo ztsqld` does not find a tool in `~/.dotnet/tools`.
Run a command without `sudo` in a terminal and ztsqld offers to run it with
`sudo` itself, using the same executable.

```bash
ztsqld install --dry-run
sudo "$HOME/.dotnet/tools/ztsqld" install
ztsqld status
ztsqld logs --follow
```

For a standalone executable, run `sudo ./ztsqld install` from the extracted
directory. The installer uses a dedicated account and a root-owned executable.
New data directories use mode `0750`. The credential directory uses `0700`.

Use `systemctl status ztsqld-default.service` or `journalctl -u ztsqld-default.service -n 50`
for direct inspection. The daemon sends readiness and stopping notifications
to systemd. For socket activation, use the [manual service and socket units](../tools/ZoneTree.Sql.Server.Daemon/deploy)
together. The manual example uses `/var/lib/ztsqld-manual` to keep its
systemd-managed storage separate from the installed instances. Activated
sockets take precedence over `listen`. The installer refuses to take over a
manual unit or an enabled or active socket unit with the selected service name.

### macOS service

Install a system LaunchDaemon to run the database independently of a desktop login.
Use the full path to the global tool with `sudo`. For a standalone build, substitute
the absolute path to the downloaded or built executable.

```sh
ztsqld install --dry-run
sudo "$HOME/.dotnet/tools/ztsqld" install
ztsqld status
sudo "$HOME/.dotnet/tools/ztsqld" logs --follow
```

By default the installer uses the hidden, non-login account `_ztsqld`. It copies the
executable to a root-owned directory and initializes the database as the
service account. The data and log directories use mode `0700`. Use TCP on
`127.0.0.1:9663` from your own account. The default socket lives inside the
private data directory. Grant the service account read access to any TLS files.

The service reads `/Library/Application Support/ZoneTree/default/data/ztsqld.json`
by default. After editing the file, restart and verify readiness.

```sh
sudo "$HOME/.dotnet/tools/ztsqld" restart
ztsqld status
```

| First installation | Runs immediately | Starts at boot |
| --- | --- | --- |
| `install` | Yes | Yes |
| `install --no-start` | No | Yes |
| `install --no-autostart` | Yes | No |
| `install --no-start --no-autostart` | No | No |

Automatic registration uses `/Library/LaunchDaemons/dev.zonetree.ztsqld.default.plist`.
Manual registration keeps the same file under `/Library/Application Support/ZoneTree`.
`autostart on` and `autostart off` move it between the two. Use `stop` to stop the
server for this boot. The installer refuses to overwrite an edited registration.

`start` waits for SQL readiness. After a crash, launchd restarts the server.
An administrator's `SHUTDOWN` leaves it stopped. The launchd stop timeout is
120 seconds. Leave time for checkpoints when configuring `drainTimeoutSeconds`.

The service keeps one rotated log, `ztsqld.log.1`, alongside the current log.
It rotates at 16 MiB. Use `sudo` for `logs` and service changes. You can run
`status` from your own account.

### Control startup

Each instance has one of three startup settings. `status` and `instances` show it.

| Startup | Starts at boot | Starts with `start` |
| --- | --- | --- |
| Automatic | Yes | Yes |
| Manual | No | Yes |
| Disabled | No | No |

Run these commands in an elevated PowerShell, or with `sudo` and the full tool
path on Linux and macOS. Add `--name <name>` to select an instance.

```sh
ztsqld autostart off
ztsqld autostart on
ztsqld disable
ztsqld enable
```

`autostart` changes only the boot setting. A running server keeps running.

`disable` blocks every start: at boot, by `start` or `restart`, and after a crash.
A running server drains and stops as with `stop`. Use it to keep an instance
down during maintenance. `enable` allows starts again with the boot
setting from before. It starts nothing, so run `start` next. While an instance
is disabled, `autostart` changes the setting that `enable` restores, and running
`install` again leaves the instance stopped.

Each platform keeps the setting in its own service manager:

| | Boot setting | Disabled |
| --- | --- | --- |
| Windows | Startup type Automatic or Manual | Startup type Disabled. The previous type is kept in the service's registry key. |
| Linux | The unit is enabled or not | The drop-in `/etc/systemd/system/ztsqld-<name>.service.d/ztsqld-disabled.conf` makes systemd skip every start |
| macOS | The property list location | `launchctl disable`, and a `disabled` file in the instance directory |

`uninstall` removes the block, so a later installation under the same name starts normally.

### Unattended installation

Store one nonempty line in a protected password file. The installer reads
`--admin-password-file` first, then `ZTSQLD_ADMIN_PASSWORD`. Keep the password
out of command arguments and shell history. The data root stores a SCRAM
verifier. You can remove the input file after successful initialization.

**PowerShell as Administrator**

```powershell
ztsqld install --non-interactive --admin-password-file 'C:\secrets\ztsqld.txt'
```

**Linux and macOS**

```sh
sudo "$HOME/.dotnet/tools/ztsqld" install --non-interactive \
  --admin-password-file "$HOME/.ztsqld-password"
```

For a second, fresh instance, supply its name, endpoint and a separate password
file. For example, on Linux or macOS run

```sh
sudo "$HOME/.dotnet/tools/ztsqld" install --name analytics --non-interactive \
  --listen 127.0.0.1:9664 --admin-password-file "$HOME/.ztsqld-analytics-password"
```

For foreground setup, `init` reads `ZTSQLD_ADMIN_PASSWORD`, a terminal prompt
or one line from redirected standard input. `--admin-password-file` belongs
to `install`.

### Installer options

| Option | Effect |
| --- | --- |
| `--name <name>` | Select a [named instance](#named-instances). Defaults to `default`. |
| `--bin-dir <dir>` | Choose the service executable directory. Use an absolute path. |
| `--data <dir>` | Choose an absolute data directory. On first installation, `ZTSQLD_DATA_ROOT` overrides the suggested instance path. |
| `--admin <name>` | Set the first SQL administrator. The installer defaults to `admin`. |
| `--admin-password-file <file>` | Read the initial SQL password from a protected file. |
| `--listen <endpoint>` | Repeat for multiple listeners. A service socket path must be absolute and under the data directory. |
| `--tls-certificate <pem>`, `--tls-key <pem>` | Supply absolute paths to existing PEM files readable by the service. |
| `--no-start` | Skip starting now. An already running service keeps running. |
| `--no-autostart` | Start only on demand, not at boot. An existing boot setting stays unchanged. |
| `--service-user <user>` | Choose the [OS account](#choose-the-service-account) that runs this instance. Multiple instances can share it. |
| `--service-password-file <file>` | Windows only. Supply the OS account password for a new registration. Takes precedence over `ZTSQLD_SERVICE_PASSWORD`. |
| `--grant-data-access` | On Linux, allow the reviewed directory group and access changes. On Windows, allow replacing the data and `_system` directory ACLs. On macOS, allow transferring existing data outside `_system` to the selected service account with private permissions. Review existing access before using it. |
| `--take-system-ownership` | On Linux and macOS, allow transferring the existing `_system` database to the service account. |
| `--dry-run` | Preview `install`, `upgrade` or `uninstall` without changes. |
| `--non-interactive` | Accept defaults and supplied flags without prompts. Required to apply changes with redirected input or output. |

### Reuse existing data

Stop the process using the data. Back up the entire root before changing
permissions. Give `install --data` the absolute path to the root containing
`_system`. Omit `--admin`, `--admin-password-file`, `--listen` and TLS options.
Windows may still need the OS account password for a new service registration.
The installer keeps the existing users, databases and configuration. It refuses
to initialize a nonempty directory that lacks `_system`.

Review the paths and permissions in the wizard. On Windows, child objects with
explicit permissions or disabled inheritance can require separate attention.
On Linux, make sure the service account can traverse parent directories and
read and write every database. Keep TLS files accessible to that account.

On macOS, use a dedicated directory with root-owned parents that other users
cannot modify. Keep it separate from the executable directory. The installer
checks for links, mounted filesystems, special files and ACLs that grant access.
Review both ownership changes when importing data from a foreground server.
The installer can change ownership recursively, including databases and backups.
Back up the original permissions and contents before approving the transfer.

Running `install` again keeps the existing executable, service paths and account.
To change paths or the service account, uninstall while keeping the data, then
reinstall with the new settings. When changing the account, macOS keeps the
previous account's logs in a separate directory and prints the archive path.
Moving data between paths requires reviewing
absolute paths in `ztsqld.json`, especially socket and certificate paths.

## Command reference

Add `--name <name>` to any single-service command from `install` through
`uninstall`. Use `--data` for foreground commands.

| Command | What it does |
| --- | --- |
| `ztsqld init --data <dir> --admin <name>` | Initialize an offline data root once. |
| `ztsqld run --data <dir>` | Serve the data in the foreground. |
| `ztsqld instances` | List installed instances with state, startup setting, PID, version, listeners and data path. |
| `ztsqld install` | Review and register the service. |
| `ztsqld status` | Show state, boot setting and paths. Returns zero when running. |
| `ztsqld logs` | Show the last 50 service entries. Add `--follow` for live output and press Ctrl+C to leave. |
| `ztsqld start` | Start the service and wait for readiness. |
| `ztsqld stop` | Drain sessions, checkpoint and stop the service. |
| `ztsqld restart` | Stop gracefully and start with the current configuration. |
| `ztsqld autostart on\|off` | Start the service at boot, or only on `start`. |
| `ztsqld disable` | Block every start until `enable`, and drain and stop a running server. |
| `ztsqld enable` | Allow starts again with the previous boot setting. Starts nothing. |
| `ztsqld upgrade` | Replace the installed executable from the new version. |
| `ztsqld uninstall` | Remove the registered service and its executable. Keep the data. |
| `ztsqld --version` | Show the daemon, server and engine versions of the invoked executable. |
| `ztsqld <command> --help` | Show options, defaults and examples for a command. |

Use an elevated PowerShell or `sudo` for service changes. On Linux and macOS, a
service command run without root in a terminal offers to run itself with `sudo`.
`--no-color` and `NO_COLOR` disable terminal colors. Redirected foreground output
contains timestamped log lines. The CLI normally returns `0` on success, `1` on
operational failure and `2` for invalid arguments or configuration.

## Configuration

`run` reads `--config` or `ZTSQLD_CONFIG` when set. Otherwise it looks for
`ztsqld.json` in the specified data directory, then in the working directory.
Flags override environment variables, which override the file. The service
passes `--data` explicitly. Edit the service's file and restart to apply changes.
Environment variables in an interactive shell apply to processes it launches.
Configure service variables through the service manager.

`init` defaults to `127.0.0.1:9663`. The service wizard suggests the first
available loopback port starting at 9663. Both add `ztsqld.sock` under
the data directory when the OS and path length permit. An explicit Unix socket
replaces that generated socket. For TCP alone, set `listen` to a list of TCP
addresses in the file, or override it for one foreground run.

```sh
ztsqld run --data ./data --listen 127.0.0.1:9777 --drain-timeout 45
```

All three platforms support password authentication, TLS and client certificates.
Unix socket **peer login** uses the connecting process’s identity on Linux and macOS. It is disabled by default.
Other platforms reject `unixPeerLogins: true`. Use TCP for a portable client
configuration. A filesystem socket path can use up to 103 UTF-8 bytes on macOS and 107 on Linux.

For remote clients, use a certificate matching the server's DNS name and
restrict network access to the intended clients. The daemon requires TLS
outside loopback by default. This example replaces the listener and TLS
settings in a Windows service configuration. On Linux and macOS, use absolute Unix paths.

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

Ctrl+C, SIGTERM on Linux or macOS, a Windows service stop and an administrator's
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

To work on one database's files without stopping the server,
[take that database offline](server-guide.md#take-a-database-offline).

## Upgrade

Back up the data first. Update the global tool as the user who installed it.

```sh
dotnet tool update --global ZoneTree.Sql.Server.Daemon
```

For a foreground server, stop and start it with the updated tool.
For a service, run `upgrade` from the updated tool to replace the service copy.
Updating the tool does not change an installed service: until you upgrade it,
`ztsqld version`, `instances` and `status` point out that it runs an older
release, and a client of a release with a newer protocol refuses to connect to it.
The examples update `default`. Add `--name analytics` to each `upgrade` and
`status` command to update and check that instance instead. Repeat for each
instance you want to update.

**PowerShell as Administrator**

```powershell
& "$HOME\.dotnet\tools\ztsqld.exe" upgrade --dry-run
& "$HOME\.dotnet\tools\ztsqld.exe" upgrade
ztsqld status
```

**Linux and macOS**

```sh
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

Review the paths with `ztsqld uninstall --dry-run` for `default` or
`ztsqld uninstall --name analytics --dry-run` for `analytics`. Keep the same
name when applying the removal. To remove `default`, run `ztsqld uninstall`
in elevated PowerShell or `sudo "$HOME/.dotnet/tools/ztsqld" uninstall` on Linux and macOS. On Windows, use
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
| The shell can't find `ztsqld` | Run `dotnet tool list --global`. Check `$HOME/.dotnet/tools` on Linux and macOS or `$HOME\.dotnet\tools` on Windows in PATH. |
| macOS reports a launchd error | Check `ztsqld status`, `sudo "$HOME/.dotnet/tools/ztsqld" logs` and `sudo launchctl print system/dev.zonetree.ztsqld.default`. Check background item settings in System Settings. |
| Startup reports no `_system` | Check `--data` and `status`. Use `init` only for a new root. |
| The port is busy | Run `ztsqld instances` to check configured ports, including stopped services. Pick a free port and update the client. |
| The service starts but a database is missing | Read `ztsqld logs` for `cannot open database`. Verify its path, name and service account permissions. |
| TLS fails only under the service | Use absolute paths and verify the service identity can read the certificate and key. Check the DNS name and trust chain on the client. |
| The installer refuses a path or registration | Check ownership, links and mount points. Review any manually edited unit or service registration before replacing it. |
| A SQL statement appears in logs | `slowStatementMs` includes SQL text and can expose literal values. Set it to `0` to disable slow statement logging and restrict log access. |
