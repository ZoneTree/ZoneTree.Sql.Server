"""Validate saved server query measurements and merge them into the published reference CSVs."""
import csv
from datetime import date
import io
import math
from pathlib import Path

from server_samples import ENGINES, SAMPLES

ROOT = Path(__file__).resolve().parents[1]
REFERENCE = ROOT / "benchmarks/reference/servers"
NAMES = {"zonetree": "ZoneTree.Sql.Server", "postgres": "PostgreSQL", "mysql": "MySQL"}
MODES = ("prepared", "adhoc")
COLUMNS = {
    "warm": ["query", "mode", "engine", "executions", "median_us", "p95_us", "queries_per_second"],
    "readers": ["query", "engine", "readers", "executions", "median_us", "p95_us", "queries_per_second"],
    "check": ["query", "input", "rows", "sha256"],
    "engines": ["engine", "version", "date"],
    "imports": ["sample", "engine", "version", "seconds", "cpu_seconds", "peak_bytes", "rows", "rows_per_second",
                "disk_bytes"],
}
WORKLOAD_CHANGE = ("If the queries or inputs changed on purpose, delete benchmarks/reference/servers/check.csv "
                   "and refresh all engines.")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def csv_rows(path):
    with path.open(newline="") as stream:
        return list(csv.DictReader(stream))


def csv_text(rows, columns):
    out = io.StringIO()
    writer = csv.DictWriter(out, columns, lineterminator="\n", extrasaction="ignore")
    writer.writeheader()
    writer.writerows(rows)
    return out.getvalue()


def positive(value):
    n = float(value)
    require(0 < n < math.inf, f"Invalid measurement {value}")
    return n


class Run:
    """A refresh-perf.py run, a complete bench-server.py results directory, or the native API harness's output.

    The engine comparison is check.csv, warm.csv, readers.csv and imports.csv, each with an engine column.
    The native API benchmark is tcp.json and unix.json with the harness's reports, in native/ for a refresh run.
    """
    def __init__(self, path):
        self.path = path
        self.suites, self.tables, self.engines = [], {}, []
        if (path / "warm.csv").exists():
            self.tables = {name: csv_rows(path / f"{name}.csv") for name in ("check", "warm", "readers", "imports")}
            self.engines = [e for e in ENGINES if any(r["engine"] == e for r in self.tables["warm"])]
            require(self.engines, f"No engine measurements in {path}")
            self.suites.append("comparison")
        self.native = path / "native" if (path / "native").is_dir() else path
        if (self.native / "tcp.json").exists():
            self.suites.append("native")
        require(self.suites, f"No measurements in {path}")
        stamp = path / "date"
        first = path / "warm.csv" if self.engines else self.native / "tcp.json"
        day = date.fromisoformat(stamp.read_text().strip()) if stamp.exists() else date.fromtimestamp(first.stat().st_mtime)
        self.date = day.isoformat()

    def fingerprints(self, engine):
        """Map (query, input) to the row count and digest, after checking that both modes agree."""
        modes = {mode: {} for mode in MODES}
        for r in self.tables["check"]:
            if r["engine"] != engine:
                continue
            require(r["mode"] in modes, f"Unexpected mode {r['mode']}")
            key = r["query"], int(r["input"])
            require(key not in modes[r["mode"]], f"Duplicate {NAMES[engine]} result for {key}")
            modes[r["mode"]][key] = int(r["rows"]), r["sha256"].upper()
        require(modes["prepared"], f"No {NAMES[engine]} results in check.csv")
        require(modes["prepared"] == modes["adhoc"], f"{NAMES[engine]} prepared and ad hoc results differ")
        return modes["prepared"]

    def version(self, engine):
        rows = [r for r in self.tables["imports"] if r["engine"] == engine]
        require(sorted(r["sample"] for r in rows) == sorted(SAMPLES), f"Missing {NAMES[engine]} imports")
        versions = {r["version"] for r in rows}
        require(len(versions) == 1, f"{NAMES[engine]} version changed during the run: {sorted(versions)}")
        return versions.pop()


def reference_hashes():
    path = REFERENCE / "check.csv"
    if not path.exists():
        return None
    return {(r["query"], int(r["input"])): (int(r["rows"]), r["sha256"]) for r in csv_rows(path)}


def verified_hashes(run, engines):
    """Every engine must return the reference results. Without a reference, all three must agree."""
    expected = reference_hashes()
    if expected is None:
        require(set(engines) == set(ENGINES), "Missing reference hashes. Refresh all engines to record them.")
        expected = run.fingerprints(ENGINES[0])
    for engine in engines:
        actual = run.fingerprints(engine)
        diff = sorted(k for k in expected.keys() | actual.keys() if expected.get(k) != actual.get(k))
        inputs = ", ".join(f"{q} input {i}" for q, i in diff[:4])
        require(not diff, f"{NAMES[engine]} results differ from the reference for {len(diff)} inputs "
                          f"({inputs}). {WORKLOAD_CHANGE}")
    return expected


def replace(name, run, engines, key):
    """Substitute the selected engines' rows in the published order. Keep every other engine's rows."""
    published = csv_rows(REFERENCE / f"{name}.csv")
    keys = [key(r) for r in published]
    require(len(set(keys)) == len(keys), f"Duplicate rows in the published {name}.csv")
    measured = {}
    for r in run.tables[name]:
        if r["engine"] in engines:
            require(key(r) not in measured, f"Duplicate {name} result {key(r)}")
            measured[key(r)] = r
    expected = {k for k in keys if k[-1] in engines}
    missing, extra = sorted(expected - measured.keys()), sorted(measured.keys() - expected)
    require(not missing and not extra, f"Incomplete or changed {name} workloads. "
                                       f"Missing {missing[:4]}, unexpected {extra[:4]}")
    rows = [measured.get(key(r), r) for r in published]
    trials = {}
    for r in rows:
        require(positive(r["median_us"]) <= positive(r["p95_us"]), f"Median above p95 for {key(r)}")
        positive(r["queries_per_second"])
        # Every engine must complete the same number of timed executions for each case.
        case = key(r)[:-1]
        require(trials.setdefault(case, r["executions"]) == r["executions"], f"Trial counts differ for {case}")
    return rows


def imports(run, engines):
    """Substitute the selected engines' import measurements, taken in the same run as their queries."""
    rows = csv_rows(REFERENCE / "imports.csv")
    measured = {(r["sample"], r["engine"]): r for r in run.tables["imports"] if r["engine"] in engines}
    expected = {(r["sample"], r["engine"]) for r in rows if r["engine"] in engines}
    require(measured.keys() == expected, f"Incomplete or changed imports: {sorted(measured.keys() ^ expected)}")
    rows = [measured.get((r["sample"], r["engine"]), r) for r in rows]
    for r in rows:
        name = f"{r['sample']} / {NAMES[r['engine']]}"
        require(int(r["rows"]) == SAMPLES[r["sample"]], f"Unexpected row count for {name}")
        require(r["cpu_seconds"] and r["peak_bytes"],
                f"No CPU time or peak memory for {name}. The import needs a systemd user scope with cgroup v2.")
        for field in ("seconds", "cpu_seconds", "peak_bytes", "disk_bytes"):
            positive(r[field])
        require(math.isclose(float(r["rows_per_second"]), int(r["rows"]) / float(r["seconds"]), rel_tol=1e-9),
                f"Inconsistent import rate for {name}")
    return rows


def published(run, engines):
    """The reference tables after replacing the given engines' measurements. Raise on any doubt."""
    require(set(engines) <= set(run.engines), f"The run has no results for {sorted(set(engines) - set(run.engines))}")
    hashes = verified_hashes(run, engines)
    tables = {
        "warm": replace("warm", run, engines, lambda r: (r["query"], r["mode"], r["engine"])),
        "readers": replace("readers", run, engines, lambda r: (r["query"], int(r["readers"]), r["engine"])),
        "check": [dict(query=q, input=i, rows=n, sha256=h) for (q, i), (n, h) in hashes.items()],
        "imports": imports(run, engines),
    }
    path = REFERENCE / "engines.csv"
    previous = {r["engine"]: r for r in csv_rows(path)} if path.exists() else {}
    tables["engines"] = []
    for engine in ENGINES:
        if engine in engines:
            tables["engines"].append(dict(engine=engine, version=run.version(engine), date=run.date))
        else:
            require(engine in previous, f"Missing the published {NAMES[engine]} version in {path.name}")
            tables["engines"].append(previous[engine])
    return tables
