#!/usr/bin/env python3
"""Measure server engines one at a time over loopback TCP and update the published query comparison.

  python3 scripts/refresh-perf.py                    # ZoneTree.Sql.Server only
  python3 scripts/refresh-perf.py --engine postgres  # or mysql, or all three in turn
  python3 scripts/refresh-perf.py --from-run .tmp/perf-refresh/run-... [--check]

Engines that are not measured keep their published results.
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
from server_instances import prepare_mysql
from server_report import render
from server_results import ENGINES, NAMES, Run, csv_rows, csv_text, published, reference_hashes

ROOT = Path(__file__).resolve().parents[1]
SCRIPTS = ROOT / "scripts"
TABLES = ("check", "warm", "readers", "imports")


def sources():
    lines = []
    for name in ("ZoneTree.Sql.Server", "ZoneTree.Sql", "PureGate.Socket"):
        path = ROOT if name == "ZoneTree.Sql.Server" else ROOT.parent / name
        result = subprocess.run(["git", "describe", "--always", "--dirty", "--abbrev=12"], cwd=path,
                                capture_output=True, text=True) if path.is_dir() else None
        lines.append(f"{name} {result.stdout.strip() if result and result.returncode == 0 else 'unknown'}\n")
    return "".join(lines)


def measure(parent, dumps, engines):
    parent.mkdir(parents=True, exist_ok=True)
    run = Path(tempfile.mkdtemp(prefix="run-", dir=parent))
    print(f"Saving measurements in {run}", flush=True)
    (run / "date").write_text(date.today().isoformat() + "\n")
    (run / "sources").write_text(sources())
    logs = run / "logs"
    logs.mkdir()
    work = run / "work"
    if "mysql" in engines:
        # Keep the unpacked MySQL server next to the runs instead of downloading it for each one.
        prepare_mysql(parent)
    env = dict(os.environ, PYTHONDONTWRITEBYTECODE="1", PYTHONUNBUFFERED="1", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    tables = {name: [] for name in TABLES}
    for engine in engines:
        log = logs / f"{engine}.log"
        print(f"Measuring {NAMES[engine]}. Full output in {log}", flush=True)
        # The standard runner builds, imports fresh databases, validates both modes and times one engine.
        command = [sys.executable, SCRIPTS / "bench-server.py", "--phase", "queries", "--engine", engine,
                   "--work", work, "--dumps", dumps]
        with log.open("w") as out, subprocess.Popen(command, cwd=ROOT, env=env, stdout=subprocess.PIPE,
                                                    stderr=subprocess.STDOUT, text=True, errors="replace") as process:
            for line in process.stdout:
                out.write(line)
                # Show the runner's progress, warnings and errors, but not the indented build output.
                if line.strip() and not line[0].isspace():
                    print("  " + line.rstrip(), flush=True)
        if process.returncode:
            tail = "".join(log.read_text().splitlines(keepends=True)[-30:])
            raise ValueError(f"{NAMES[engine]} failed. The workspace stays in {work}. See {log}\n{tail}")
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
    shutil.rmtree(work)
    return run


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--engine", choices=[*ENGINES, "all"],
                        help="Engine to measure, zonetree by default. With --from-run, all engines in the run")
    parser.add_argument("--work", type=Path, default=ROOT / ".tmp/perf-refresh", help="Parent for fresh run directories")
    parser.add_argument("--dumps", type=Path, help="Sample dump cache, by default dumps/ under --work")
    parser.add_argument("--from-run", type=Path, help="Apply a saved run or bench-server.py results without measuring")
    parser.add_argument("--check", action="store_true", help="Verify the published files against --from-run without writing")
    args = parser.parse_args()
    if args.check and not args.from_run:
        parser.error("--check needs --from-run")
    if args.from_run:
        run = Run(args.from_run.resolve())
        engines = run.engines if args.engine in (None, "all") else [args.engine]
        if args.engine == "all" and engines != list(ENGINES):
            parser.error("The run does not contain all three engines.")
        if args.check:
            render(run, engines, True)
            return
    elif sys.platform != "linux" or os.uname().machine != "x86_64" or len(os.sched_getaffinity(0)) != 20:
        parser.error("The published comparison uses 20 CPUs on Linux x64.")
    import fcntl
    with open(__file__) as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            parser.error("A benchmark refresh is already running in this checkout.")
        if not args.from_run:
            engines = list(ENGINES) if args.engine == "all" else [args.engine or "zonetree"]
            if len(engines) < len(ENGINES) and reference_hashes() is None:
                parser.error("Missing reference hashes. Measure --engine all to record them.")
            work = args.work.resolve()
            dumps = args.dumps.resolve() if args.dumps else work / "dumps"
            run = Run(measure(work, dumps, engines))
        text = render(run, engines, False)
        if not args.from_run:
            (run.path / "comparison.md").write_text(text)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, RuntimeError) as error:
        raise SystemExit(f"Performance refresh failed: {error}") from error
