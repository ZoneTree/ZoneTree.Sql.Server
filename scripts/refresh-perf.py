#!/usr/bin/env python3
"""Measure ZoneTree.Sql.Server, and optionally PostgreSQL and MySQL, and update the published reports.

  python3 scripts/refresh-perf.py                      # ZoneTree.Sql.Server imports and queries
  python3 scripts/refresh-perf.py --engine postgres    # or mysql, or all three in turn
  python3 scripts/refresh-perf.py --suite native       # the native API benchmark, or --suite all for both
  python3 scripts/refresh-perf.py --from-run .tmp/perf-refresh/run-... [--check]

The comparison suite measures imports and queries over TCP against PostgreSQL and MySQL. The native API suite
measures ZoneTree.Sql.Server against embedded ZoneTree.Sql. Engines and suites that are not measured keep their
published results.
"""
import argparse
from datetime import date
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
import native_report
from server_instances import prepare_mysql
from server_report import render
from server_results import ENGINES, NAMES, Run, csv_rows, csv_text, published, reference_hashes, require

ROOT = Path(__file__).resolve().parents[1]
SCRIPTS = ROOT / "scripts"
TABLES = ("check", "warm", "readers", "imports")
SUITES = ("comparison", "native")


def sources():
    lines = []
    for name in ("ZoneTree.Sql.Server", "ZoneTree.Sql", "PureGate.Socket"):
        path = ROOT if name == "ZoneTree.Sql.Server" else ROOT.parent / name
        result = subprocess.run(["git", "describe", "--always", "--dirty", "--abbrev=12"], cwd=path,
                                capture_output=True, text=True) if path.is_dir() else None
        lines.append(f"{name} {result.stdout.strip() if result and result.returncode == 0 else 'unknown'}\n")
    return "".join(lines)


def execute(name, command, log, work, env, progress=False):
    """Run one step with its output in log. With progress, show the unindented lines, not the build output."""
    with log.open("a") as out, subprocess.Popen(command, cwd=ROOT, env=env, stdout=subprocess.PIPE,
                                                stderr=subprocess.STDOUT, text=True, errors="replace") as process:
        for line in process.stdout:
            out.write(line)
            if progress and line.strip() and not line[0].isspace():
                print("  " + line.rstrip(), flush=True)
    if process.returncode:
        tail = "".join(log.read_text().splitlines(keepends=True)[-30:])
        raise ValueError(f"{name} failed. The workspace stays in {work}. See {log}\n{tail}")


def comparison(run, work, logs, env, dumps, engines):
    tables = {name: [] for name in TABLES}
    for engine in engines:
        log = logs / f"{engine}.log"
        print(f"Measuring {NAMES[engine]}. Full output in {log}", flush=True)
        # The standard runner builds, imports fresh databases, validates both modes and times one engine.
        execute(NAMES[engine], [sys.executable, SCRIPTS / "bench-server.py", "--phase", "queries", "--engine", engine,
                                "--work", work, "--dumps", dumps], log, work, env, progress=True)
        focused = work / "focused" / f"all-{engine}"
        for name in ("check", "warm", "readers"):
            tables[name] += csv_rows(focused / f"{name}.csv")
        tables["imports"] += [r for r in csv_rows(work / "results/imports.csv") if r["engine"] == engine]
        for name, rows in tables.items():
            columns = [c for c in rows[0] if c != "cluster"]
            (run / f"{name}.csv").write_text(csv_text(rows, columns))
        if reference_hashes() is not None:
            # Stop before the next engine if this one returned different results or an incomplete run.
            published(Run(run), engines[:engines.index(engine) + 1])


def native(run, work, logs, env):
    log = logs / "native.log"
    print(f"Measuring the native API benchmark. Full output in {log}", flush=True)
    output = run / "native"
    output.mkdir()
    bench = work / "ztsql-bench"
    execute("The harness build", ["dotnet", "publish", ROOT / "benchmarks/ZoneTree.Sql.Server.Benchmarks", "-c", "Release",
                                  "-r", "linux-x64", "--disable-build-servers", "-m:1", "-p:UseSharedCompilation=false",
                                  "--artifacts-path", work / "artifacts", "-o", bench], log, work, env)
    # Runtime switches such as inline socket completions would change what the harness measures.
    clean = {k: v for k, v in env.items() if not k.startswith(("DOTNET_", "ZTSQL"))} | {"TMPDIR": str(work)}
    for transport in native_report.TRANSPORTS:
        print(f"  Timing {transport}", flush=True)
        socket = work / f"{transport}.sock"
        require(len(bytes(socket)) < 100, f"The socket path {socket} is too long. Choose a shorter --work.")
        execute(f"The native API benchmark over {transport}",
                [bench / "ztsql-bench", "run", *native_report.SETTINGS, "--transport", transport, "--socket", socket,
                 "--out", output / f"{transport}.md"], log, work, clean)
    native_report.load(output)


def measure(parent, dumps, engines, suites):
    parent.mkdir(parents=True, exist_ok=True)
    run = Path(tempfile.mkdtemp(prefix="run-", dir=parent))
    print(f"Saving measurements in {run}", flush=True)
    (run / "date").write_text(date.today().isoformat() + "\n")
    (run / "sources").write_text(sources())
    logs = run / "logs"
    logs.mkdir()
    work = run / "work"
    work.mkdir()
    if "mysql" in engines:
        # Keep the unpacked MySQL server next to the runs instead of downloading it for each one.
        prepare_mysql(parent)
    env = dict(os.environ, PYTHONDONTWRITEBYTECODE="1", PYTHONUNBUFFERED="1", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    if "comparison" in suites:
        comparison(run, work, logs, env, dumps, engines)
    if "native" in suites:
        native(run, work, logs, env)
    shutil.rmtree(work)
    return run


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--suite", choices=[*SUITES, "all"],
                        help="Benchmarks to refresh, comparison by default. With --from-run, all suites in the run")
    parser.add_argument("--engine", choices=[*ENGINES, "all"],
                        help="Comparison engine to measure, zonetree by default. With --from-run, all engines in the run")
    parser.add_argument("--work", type=Path, default=ROOT / ".tmp/perf-refresh", help="Parent for fresh run directories")
    parser.add_argument("--dumps", type=Path, help="Sample dump cache, by default dumps/ under --work")
    parser.add_argument("--from-run", type=Path,
                        help="Apply a saved run, bench-server.py results or native API output without measuring")
    parser.add_argument("--check", action="store_true", help="Verify the published files against --from-run without writing")
    args = parser.parse_args()
    if args.check and not args.from_run:
        parser.error("--check needs --from-run")
    if args.suite == "native" and args.engine in ("postgres", "mysql"):
        parser.error("The native API suite measures only ZoneTree.Sql.Server.")
    if args.from_run:
        run = Run(args.from_run.resolve())
        suites = run.suites if args.suite in (None, "all") else [args.suite]
        if not set(suites) <= set(run.suites):
            parser.error(f"The run has no {args.suite} results.")
        engines = []
        if "comparison" in suites:
            engines = run.engines if args.engine in (None, "all") else [args.engine]
            if args.engine == "all" and engines != list(ENGINES):
                parser.error("The run does not contain all three engines.")
        if args.check:
            render(run, engines, suites, True)
            return
    elif sys.platform != "linux" or os.uname().machine != "x86_64" or len(os.sched_getaffinity(0)) != 20:
        parser.error("The published results use 20 CPUs on Linux x64.")
    import fcntl
    with open(__file__) as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            parser.error("A benchmark refresh is already running in this checkout.")
        if not args.from_run:
            engines = list(ENGINES) if args.engine == "all" else [args.engine or "zonetree"]
            suites = list(SUITES) if args.suite == "all" else [args.suite or "comparison"]
            if "zonetree" not in engines:
                suites = [s for s in suites if s != "native"]
            if "comparison" not in suites:
                engines = []
            if "comparison" in suites and len(engines) < len(ENGINES) and reference_hashes() is None:
                parser.error("Missing reference hashes. Measure --engine all to record them.")
            work = args.work.resolve()
            dumps = args.dumps.resolve() if args.dumps else work / "dumps"
            run = Run(measure(work, dumps, engines, suites))
        text = render(run, engines, suites, False)
        if not args.from_run:
            (run.path / "comparison.md").write_text(text)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, RuntimeError) as error:
        raise SystemExit(f"Performance refresh failed: {error}") from error
