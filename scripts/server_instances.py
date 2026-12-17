"""Private, disposable servers on TCP loopback. Never connect to the system databases."""
from contextlib import contextmanager
import json
import os
from pathlib import Path
import secrets
import shutil
import signal
import socket
import subprocess as sp
import sys
import time


def postgres_bin():
    if os.getenv("PGBIN"):
        return Path(os.environ["PGBIN"])
    if shutil.which("postgres"):
        return Path(shutil.which("postgres")).parent
    installed = list(Path("/usr/lib/postgresql").glob("[0-9]*/bin/postgres"))
    if not installed:
        raise SystemExit("Install PostgreSQL or set PGBIN to the directory containing postgres and initdb.")
    return max(installed, key=lambda p: int(p.parent.parent.name)).parent


def prepare_mysql(work):
    # On Ubuntu the service binary's AppArmor profile only permits the system data path.
    # Use an unpacked, version-matched user installation for test clusters.
    if os.getenv("MYSQLD"):
        return
    if Path("/etc/apparmor.d/usr.sbin.mysqld").exists() and shutil.which("apt-get"):
        version = sp.check_output(["dpkg-query", "-W", "-f=${Version}", "mysql-server-core"], text=True)
        packages = work / "packages" / version
        packages.mkdir(parents=True, exist_ok=True)
        dest = packages / "mysql"
        if not (dest / "usr/sbin/mysqld").exists():
            sp.run(["apt-get", "download", "mysql-server-core=" + version], cwd=packages, check=True)
            package, = packages.glob("mysql-server-core_*.deb")
            sp.run(["dpkg-deb", "-x", package, dest], check=True)
        os.environ["MYSQLD"] = str(dest / "usr/sbin/mysqld")


def environment():
    # Ignore ambient database settings and credentials even for the import clients.
    return {k: v for k, v in os.environ.items() if not k.startswith(("ZTSQL", "MYSQL", "PG"))}


class Instance:
    def __init__(self, work, root, engine):
        self.work, self.root, self.engine = work, root, engine
        self.data = root / "data"
        self.secret = root / "password"
        self.daemon = work / "ZoneTree.Sql.Server.Daemon/ztsqld"
        self.shell = work / "ZoneTree.Sql.Cli/ztsql"
        self.env = environment()
        self.env["TMPDIR"] = str(root)
        self.log = root / "server.log"
        self.pg = postgres_bin() if engine == "postgres" else None
        self.mysql = [os.getenv("MYSQLD") or shutil.which("mysqld") or "/usr/sbin/mysqld", "--no-defaults",
                      f"--datadir={self.data}", f"--tmpdir={root}", "--secure-file-priv=NULL",
                      "--mysqlx=OFF", "--socket=mysql.sock", "--pid-file=mysqld.pid"]

    def initialize(self):
        self.root.mkdir(mode=0o700, parents=True, exist_ok=False)
        password = secrets.token_hex(24)
        self.secret.write_text(password)
        env = self.env.copy()
        if self.engine == "zonetree":
            env["ZTSQLD_ADMIN_PASSWORD"] = password
            cmd = [self.daemon, "init", "--data", self.data, "--admin", "bench", "--listen", "127.0.0.1:0"]
        elif self.engine == "postgres":
            cmd = [self.pg / "initdb", "-D", self.data, "-U", "bench", "--auth=scram-sha-256",
                   "--locale=C", "--encoding=UTF8", "--pwfile", self.secret]
        else:
            # Bootstrap without any TCP listener. Set a random password before the first normal start.
            init = self.root / "init.sql"
            init.write_text(f"ALTER USER 'root'@'localhost' IDENTIFIED BY '{password}';\n"
                            "CREATE DATABASE bench CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;\n")
            cmd = [*self.mysql, "--initialize-insecure", "--skip-networking", f"--init-file={init}"]
        with self.log.open("w") as log:
            if sp.run(cmd, env=env, cwd=self.root, stdout=log, stderr=sp.STDOUT).returncode:
                raise RuntimeError(f"Initialization failed. See {self.log}")
        if self.engine == "mysql":
            init.unlink()

    def cli(self):
        host = "127.0.0.1"
        if self.engine == "zonetree":
            return [self.shell, "-q", "--bail", "--no-header", "-m", "list",
                    f"zt://bench@{host}:{self.port}/main"]
        if self.engine == "postgres":
            return [self.pg / "psql", "-X", "-w", "-qAt", "-v", "ON_ERROR_STOP=1",
                    "-h", host, "-p", self.port, "-U", "bench", "-d", "postgres"]
        return ["mysql", "--no-defaults", "--no-login-paths", "--protocol=TCP",
                "-h", host, "-P", self.port, "-uroot", "--ssl-mode=DISABLED", "--get-server-public-key",
                "--batch", "--skip-column-names", "--default-character-set=utf8mb4", "bench"]

    def sql(self, sql, timeout=300):
        cmd = [*self.cli(), "-e" if self.engine == "mysql" else "-c", sql]
        return sp.check_output(cmd, cwd=self.root, env=self.client_env(), stderr=sp.PIPE,
                               timeout=timeout, text=True).strip()

    def client_env(self):
        key = {"zonetree": "ZTSQL_PASSWORD", "postgres": "PGPASSWORD", "mysql": "MYSQL_PWD"}[self.engine]
        return dict(self.env, **{key: self.secret.read_text()})

    @contextmanager
    def running(self):
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            self.port = str(sock.getsockname()[1])
        if self.engine == "zonetree":
            cmd = [self.daemon, "run", "--data", self.data, "--listen", "127.0.0.1:" + self.port,
                   "--storage-synchronous", "full"]
        elif self.engine == "postgres":
            cmd = [self.pg / "postgres", "-D", self.data, "-h", "127.0.0.1", "-p", self.port, "-k", ""]
        else:
            cmd = [*self.mysql, "--bind-address=127.0.0.1", "--port=" + self.port]
        with self.log.open("a") as log:
            process = sp.Popen(cmd, cwd=self.root, env=self.env, stdout=log, stderr=sp.STDOUT)
        try:
            for _ in range(300):
                if process.poll() is not None:
                    raise RuntimeError(f"Server exited. See {self.log}")
                try:
                    with socket.create_connection(("127.0.0.1", self.port), timeout=0.25):
                        break
                except OSError:
                    time.sleep(0.1)
            else:
                raise TimeoutError(f"Server did not start. See {self.log}")
            for retry in range(30):
                try:
                    if self.sql("SELECT 1;", timeout=5) == "1":
                        break
                except sp.CalledProcessError as e:
                    if retry == 29:
                        raise RuntimeError(e.stderr) from e
                time.sleep(0.1)
            else:
                raise RuntimeError("Unexpected server response")
            yield
        finally:
            if process.poll() is None:
                process.send_signal(signal.SIGTERM)
                try:
                    process.wait(timeout=120)
                except sp.TimeoutExpired:
                    process.kill()
                    process.wait()
                    raise
            if process.returncode:
                raise RuntimeError(f"Server exited with {process.returncode}. See {self.log}")

    def check(self, counts):
        for name, count in counts.items():
            if self.engine == "mysql":
                name = name.replace('"', "`")
            actual = self.sql(f"SELECT count(*) FROM {name};")
            if int(actual) != count:
                raise ValueError(f"{self.engine} {name} has {actual} rows, expected {count}")

    def optimize(self, counts):
        if self.engine == "zonetree":
            self.sql("VACUUM; ANALYZE; PRAGMA wal_checkpoint(FULL);")
        elif self.engine == "postgres":
            self.sql("VACUUM ANALYZE;")
            self.sql("CHECKPOINT;")
        else:
            names = ", ".join(counts).replace('"', "`")
            for op in ("OPTIMIZE", "ANALYZE"):
                result = self.sql(f"{op} TABLE {names};")
                if result.count("\tstatus\tOK") != len(counts):
                    raise RuntimeError(result)

    def check_durability(self):
        checks = {
            "zonetree": ("PRAGMA synchronous;", "2"),
            "postgres": ("SELECT current_setting('fsync'), current_setting('synchronous_commit');", "on|on"),
            "mysql": ("SELECT @@innodb_flush_log_at_trx_commit, @@sync_binlog;", "1\t1"),
        }
        sql, expected = checks[self.engine]
        actual = self.sql(sql)
        if actual != expected:
            raise RuntimeError(f"Unexpected commit settings for {self.engine}: {actual!r}")

    def version(self):
        if self.engine == "zonetree":
            return self.sql("SELECT zonetree_sql_version();")
        if self.engine == "postgres":
            return self.sql("SHOW server_version;")
        return self.sql("SELECT VERSION();")


def accounting(path, metric):
    return int(dict(line.split() for line in (path / "cpu.stat").read_text().splitlines())[metric])


def measure(instance, dump, scoped):
    group = None
    if scoped:
        path = Path("/proc/self/cgroup").read_text().strip().split("::")[1]
        group = Path("/sys/fs/cgroup") / path.lstrip("/")
    with instance.running():
        version = instance.version()
        instance.check_durability()
        args = instance.cli()
        if instance.engine != "mysql":
            args += ["-f", dump]
        with dump.open("rb") as source, (instance.root / "import.log").open("w") as log:
            env = instance.client_env()
            before = accounting(group, "usage_usec") if group else 0
            start = time.perf_counter()
            result = sp.run(args, stdin=source if instance.engine == "mysql" else sp.DEVNULL,
                            env=env, cwd=instance.root, stdout=log, stderr=sp.STDOUT)
            if result.returncode:
                raise RuntimeError(f"Import failed. See {log.name}")
            elapsed = time.perf_counter() - start
            cpu = (accounting(group, "usage_usec") - before) / 1e6 if group else None
            peak = int((group / "memory.peak").read_text()) if group else None
        counts = json.loads((dump.parent / "counts.json").read_text())
        instance.check(counts)
    return dict(version=version, seconds=elapsed, cpu_seconds=cpu, peak_bytes=peak,
                rows=sum(counts.values()), rows_per_second=sum(counts.values()) / elapsed)


if __name__ == "__main__":
    work, root, engine, dump, scoped = sys.argv[1:]
    instance = Instance(Path(work), Path(root), engine)
    metrics = measure(instance, Path(dump), scoped == "1")
    (instance.root / "measurement.json").write_text(json.dumps(metrics, indent=2))
