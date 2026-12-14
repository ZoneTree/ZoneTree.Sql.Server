#!/usr/bin/env python3
"""Compare SQL imports and queries over TCP, with one private server running at a time."""
import argparse
import csv
import fcntl
import json
import os
from pathlib import Path
import shutil
import subprocess as sp
import sys
import tempfile

from server_instances import Instance
from server_samples import ENGINES, SAMPLES, convert

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
SQL = REPO.parent / "ZoneTree.Sql"
APP = "ZoneTree.Sql.Server.Compare"
SCOPE = ["systemd-run", "--user", "--scope", "--quiet", "-p", "MemoryAccounting=yes", "--"]


def publish(work, project):
    sp.run(["dotnet", "publish", project, "-c", "Release", "-r", "linux-x64",
            "--disable-build-servers", "-m:1", "-p:UseSharedCompilation=false",
            "--artifacts-path", work / "artifacts", "-o", work / project.name], cwd=work, check=True)


def save(path, records):
    with tempfile.NamedTemporaryFile(mode="w", dir=path.parent, delete=False, newline="") as out:
        writer = csv.DictWriter(out, list(records[0]), lineterminator="\n")
        writer.writeheader()
        writer.writerows(records)
    Path(out.name).replace(path)


def size(path):
    return sum(f.stat().st_blocks * 512 for f in path.rglob("*") if f.is_file() and not f.is_symlink())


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


def load(work, dumps, sample, engine, scope):
    root = Path(tempfile.mkdtemp(prefix=f"{sample}-{engine}-", dir=work / "runs"))
    dump = root / engine / f"{sample}.sql"
    counts = convert(dumps / dump.name, dump)
    (dump.parent / "counts.json").write_text(json.dumps(counts))
    with dump.open("rb") as f:
        os.fsync(f.fileno())
        os.posix_fadvise(f.fileno(), 0, 0, os.POSIX_FADV_DONTNEED)
    server = Instance(work, root / "cluster", engine)
    server.initialize()
    baseline = size(server.data)
    sp.run([*scope, sys.executable, HERE / "server_instances.py", work, server.root,
            engine, dump, str(int(bool(scope)))], cwd=work, check=True)
    stats = json.loads((server.root / "measurement.json").read_text())
    # Net growth in all allocated cluster files, including changes in logs.
    stats["disk_bytes"] = size(server.data) - baseline
    stats["cluster"] = str(server.root.relative_to(work))
    dump.unlink()
    return dict(sample=sample, engine=engine, **stats)


def imports(work, dumps, samples, engines):
    sp.run([sys.executable, SQL / "scripts/fetch-import-dumps.py", dumps], cwd=work, check=True)
    scope = []
    if shutil.which("systemd-run") and Path("/sys/fs/cgroup/cgroup.controllers").exists():
        check = 'test -r "/sys/fs/cgroup$(cut -d: -f3 /proc/self/cgroup)/memory.peak"'
        if sp.run([*SCOPE, "sh", "-c", check], stderr=sp.DEVNULL).returncode == 0:
            scope = SCOPE
    if not scope:
        print("No systemd user scope. CPU time and peak memory will be unavailable.")
    location = work / "results/imports.csv"
    records = read(location) if location.exists() else []
    for sample in samples:
        for engine in engines:
            if any(r["sample"] == sample and r["engine"] == engine for r in records):
                print(f"Reusing {sample} / {engine}", flush=True)
                continue
            print(f"Importing {sample} / {engine}", flush=True)
            row = load(work, dumps, sample, engine, scope)
            records.append(row)
            save(location, records)
            print(f"  {row['seconds']:.3f} s, {row['rows_per_second']:_.0f} rows/s", flush=True)


def read(path):
    with path.open() as f:
        return list(csv.DictReader(f))


def driver(work, server, sample, phase):
    command = [work / APP / "server-compare", phase, server.engine, sample, server.port]
    env = dict(server.env, BENCH_PASSWORD=server.secret.read_text())
    path = server.root / (phase + ".csv")
    with path.open("w") as out:
        sp.run(command, env=env, cwd=server.root, check=True, stdout=out)
    return read(path)


def queries(work, samples, engines, check_only, report):
    results = work / "results"
    imports = {(r["sample"], r["engine"]): r for r in read(results / "imports.csv")}
    servers = []
    fingerprints = {}
    checks = []
    for sample in samples:
        for engine in engines:
            row = imports.get((sample, engine))
            if row is None:
                raise SystemExit(f"Run --phase imports for {sample} / {engine} first.")
            root = (work / row["cluster"]).resolve()
            if not root.is_relative_to(work / "runs"):
                raise ValueError(f"Unexpected cluster path: {root}")
            server = Instance(work, root, engine)
            servers.append((sample, server))
            counts = json.loads((root.parent / engine / "counts.json").read_text())
            print(f"Preparing and validating {sample} / {engine}", flush=True)
            with server.running():
                server.check_durability()
                if server.version() != row["version"]:
                    raise ValueError("The server version changed. Choose a new workspace.")
                if not (root / "optimized").exists():
                    server.optimize(counts)
                    server.check(counts)
                    (root / "optimized").touch()
                check = driver(work, server, sample, "check")
            if not check or len({(r["query"], r["mode"], r["input"]) for r in check}) != len(check):
                raise ValueError("Empty or duplicate validation results")
            for r in check:
                key = (r["query"], r["input"])
                actual = (r["rows"], r["sha256"])
                expected = fingerprints.setdefault(key, actual)
                if expected != actual:
                    raise ValueError(f"{engine} {key} {r['mode']}: expected {expected}, got {actual}")
                checks.append(dict(engine=engine, **r))
    if len(checks) != 2 * len(engines) * len(fingerprints):
        raise ValueError("Missing validation results")
    if len(samples) == 3 and len(fingerprints) != 191:
        raise ValueError(f"Expected 191 inputs, got {len(fingerprints)}")
    print(f"Verified {len(fingerprints)} inputs in both modes", flush=True)
    save(report / "check.csv", checks)
    if check_only:
        return
    tables = {"warm": [], "readers": []}
    for sample, server in servers:
        with server.running():
            for phase, rows in tables.items():
                print(f"Timing {sample} / {server.engine} / {phase}", flush=True)
                rows.extend(driver(work, server, sample, phase))
                save(report / (phase + ".csv"), rows)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--phase", choices=["all", "imports", "check", "queries", "charts"], default="all")
    parser.add_argument("--work", type=Path, default=REPO / ".tmp/server-bench")
    parser.add_argument("--dumps", type=Path, help="Reuse a directory of verified ZoneTree.Sql dumps")
    parser.add_argument("--sample", choices=SAMPLES)
    parser.add_argument("--engine", choices=ENGINES)
    parser.add_argument("--no-build", action="store_true", help="Reuse the Release Native AOT binaries in --work")
    args = parser.parse_args()
    work = args.work.resolve()
    for name in ("t", "results", "runs"):
        (work / name).mkdir(parents=True, exist_ok=True)
    os.environ["TMPDIR"] = str(work / "t")
    lock = (work / "runner.lock").open("a")
    try:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        parser.error(f"An active benchmark is using {work}")
    samples = [args.sample] if args.sample else list(SAMPLES)
    engines = [args.engine] if args.engine else list(ENGINES)
    if not (SQL / "scripts/fetch-import-dumps.py").is_file():
        parser.error("Clone ZoneTree.Sql next to ZoneTree.Sql.Server for the shared SQL, CLI and charts.")
    partial = args.engine or args.sample
    report = work / "results"
    if partial:
        report = work / "focused" / f"{args.sample or 'all'}-{args.engine or 'all'}"
        report.mkdir(parents=True, exist_ok=True)
    if args.phase == "charts":
        if partial:
            parser.error("--phase charts requires full results")
        from server_charts import write_charts
        write_charts(report, report)
        return
    if "mysql" in engines:
        prepare_mysql(work)
    loaded = work / "results/imports.csv"
    present = {(r["sample"], r["engine"]) for r in read(loaded)} if loaded.exists() else set()
    missing = any((s, e) not in present for s in samples for e in engines)
    if not args.no_build and "zonetree" in engines:
        publish(work, REPO / "tools/ZoneTree.Sql.Server.Daemon")
        publish(work, SQL / "tools/ZoneTree.Sql.Cli")
    if args.phase in ("all", "imports") or missing:
        imports(work, args.dumps.resolve() if args.dumps else work / "dumps", samples, engines)

    if args.phase == "imports" and not partial:
        from server_charts import write_import_chart
        write_import_chart(report, report)
    if args.phase in ("all", "queries", "check"):
        if not args.no_build:
            publish(work, REPO / "benchmarks" / APP)
        queries(work, samples, engines, args.phase == "check", report)
        if not partial and args.phase != "check":
            from server_charts import write_charts
            write_charts(report, report)
    print(f"Results in {report if args.phase != 'imports' else work / 'results'}")


if __name__ == "__main__":
    main()
