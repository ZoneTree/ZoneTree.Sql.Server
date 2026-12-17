"""Update the query report, README highlights, reference CSVs and charts together from one run."""
import csv
import io
import math
import re
import subprocess

import native_report
import readme_charts
import server_charts
from server_charts import LABELS, READERS
from server_results import COLUMNS, ENGINES, MODES, NAMES, ROOT, SAMPLES, csv_text, published, require

SHORT = {"zonetree": "ZT", "postgres": "PG", "mysql": "MySQL"}
REPRESENTATIVE = ("S3", "N4", "E1")
FIELDS = ("median_us", "p95_us")


def number(value, digits=2):
    return f"{value:_.{digits}f}"


class Document:
    """Edit the existing Markdown in memory. Refuse to guess when the text no longer matches."""
    def __init__(self, path):
        self.text = (ROOT / path).read_text()

    def update(self, template, *values):
        pattern = r"\d(?:[\d_.-]*\d)?".join(map(re.escape, template.split("{}")))
        self.text, count = re.subn(pattern, lambda _: template.format(*values), self.text)
        require(count == 1, f"Expected one match for {template!r}, found {count}")

    def table(self, anchor, rows, lead=None):
        """Replace the trailing cells of each row in the first table after anchor.

        With lead, each row's leading cells must match, so a value can never land in another case's row.
        """
        require(self.text.count(anchor) == 1, f"Expected one {anchor!r}")
        separator = self.text.index("\n| ---", self.text.index(anchor)) + 1
        start = self.text.index("\n", separator) + 1
        end = self.text.index("\n\n", start)
        lines = self.text[start:end].split("\n")
        require(len(lines) == len(rows), f"Expected {len(rows)} rows after {anchor!r}, found {len(lines)}")
        for i, (line, values) in enumerate(zip(lines, rows)):
            cells = line[2:-2].split(" | ")
            require(0 < len(values) < len(cells), f"Invalid row for {anchor!r}")
            require(lead is None or cells[:len(lead[i])] == lead[i], f"Unexpected row {line!r} after {anchor!r}")
            cells[-len(values):] = values
            lines[i] = "| " + " | ".join(cells) + " |"
        self.text = self.text[:start] + "\n".join(lines) + self.text[end:]


def leader(values, best):
    top = best(values)
    require(values.count(top) == 1, f"Review the tie in {values}")
    return values.index(top)


def query_report(warm_rows, reader_rows, import_rows, inputs, doc, readme):
    warm = {(r["query"], r["mode"], r["engine"]): r for r in warm_rows}
    rates = {(r["query"], int(r["readers"]), r["engine"]): float(r["queries_per_second"]) for r in reader_rows}

    def latency(q, mode="prepared", field="median_us"):
        return [float(warm[q, mode, e][field]) for e in ENGINES]

    def throughput(q, n=20):
        return [rates[q, n, e] for e in ENGINES]

    def cells(values, best, digits):
        top = leader(values, best)
        return [f"**{number(v, digits)}**" if i == top else number(v, digits) for i, v in enumerate(values)]

    def wins(groups, best):
        counts = [0] * len(ENGINES)
        for values in groups:
            counts[leader(values, best)] += 1
        return counts

    lowest = {(mode, field): wins([latency(q, mode, field) for q in LABELS], min) for field in FIELDS for mode in MODES}
    highest = wins([throughput(q, n) for q in REPRESENTATIVE for n in READERS], max)
    medians = sum(lowest[mode, "median_us"][0] for mode in MODES)
    p95 = sum(lowest[mode, "p95_us"][0] for mode in MODES)
    cases, tests = len(LABELS) * len(MODES), len(REPRESENTATIVE) * len(READERS)
    times = {(r["sample"], r["engine"]): float(r["seconds"]) for r in import_rows}
    loads = wins([[times[s, e] for e in ENGINES] for s in SAMPLES], min)[0]

    def us(q):
        return [number(v) for v in latency(q)]

    def ms(q):
        return [number(v / 1000) for v in latency(q)]

    def rate(q, engine=0):
        return number(throughput(q)[engine], 0)

    doc.update("lowest median latency in {} of {} query cases", medians, cases)
    doc.update("the highest throughput in {} of {} reader tests", highest[0], tests)
    doc.update("returned matching results for all {} inputs", inputs)
    doc.update("lowest 95th percentile latency in **{} of {} cases**", p95, cases)
    doc.update("Looking up a film title by ID took ZoneTree.Sql.Server **{} µs**,\n"
               "  PostgreSQL {} µs and MySQL {} µs.", *us("S1"))
    doc.update("For the three-table rental count (S7),\n"
               "  ZoneTree.Sql.Server took {} µs, PostgreSQL {} µs and MySQL {} µs.", *us("S7"))
    doc.update("The four-table order lookup took **{} µs** in ZoneTree.Sql.Server,\n"
               "  {} µs in PostgreSQL and {} µs in MySQL.", *us("N4"))
    doc.update("returned every row to the client in **{} ms**.\n"
               "  PostgreSQL took {} ms and MySQL took {} ms.", *ms("E6"))
    doc.update("current salaries above 100_000 in {} ms, compared with\n"
               "  {} ms for PostgreSQL and {} ms for MySQL.", *ms("E5"))
    doc.update("ZoneTree.Sql.Server completed **{} employee lookups**,\n"
               "{} film range queries and {} four-table order lookups per second.", rate("E1"), rate("S3"), rate("N4"))
    doc.table("| Readers | S3 ZT |", [[c for q in REPRESENTATIVE for c in cells(throughput(q, n), max, 0)]
                                     for n in READERS])
    doc.table("| Lowest latency |", [list(map(str, lowest[mode, field])) for field in FIELDS for mode in MODES])
    for field, anchor in zip(FIELDS, ("<summary>Median latency in µs</summary>",
                                      "<summary>95th percentile latency in µs</summary>")):
        doc.table(anchor, [[c for mode in MODES for c in cells(latency(q, mode, field), min, 2)] for q in LABELS])

    readme.update("led PostgreSQL and MySQL in {} of {} median query latency comparisons, {} of {} reader "
                  "throughput tests and {} of {} SQL dump imports.", medians, cases, highest[0], tests, loads, len(SAMPLES))
    readme.update("MySQL on median latency for **{} of {} query cases**", medians, cases)
    readme.update("With\n20 readers, it completed **{} employee lookups per second**.", rate("E1"))
    readme.update("Results matched across **{} inputs**", inputs)
    readme.update("ZoneTree.Sql.Server led on **{} of {} medians** and\n**{} of {} p95 latencies**.",
                  medians, cases, p95, cases)
    readme.update("**{} ms**, PostgreSQL {} ms and MySQL {} ms. A prepared film title lookup\n"
                  "took {} µs, {} µs and {} µs, respectively.", *ms("E6"), *us("S1"))
    readme.update("ZoneTree.Sql.Server completed **{} four-table order lookups\n"
                  "per second**. PostgreSQL completed {} and MySQL completed {}. Employee\n"
                  "lookups reached **{} queries per second**", *(rate("N4", e) for e in range(3)), rate("E1"))


def import_report(import_rows, engine_rows, doc, readme):
    data = {(r["sample"], r["engine"]): r for r in import_rows}

    def seconds(sample, digits, engine="zonetree"):
        return number(float(data[sample, engine]["seconds"]), digits)

    def mib(value):
        return number(int(value) / 1024 / 1024)

    doc.table("| Database | Server | Seconds |", [
        [number(float(r["seconds"]), 3), number(float(r["rows_per_second"]), 0), number(float(r["cpu_seconds"])),
         mib(r["peak_bytes"]), mib(r["disk_bytes"])] for r in import_rows])
    doc.update("**ZoneTree.Sql.Server loaded 3_919_015 Employees rows in {} seconds** with `ztsql`.\n"
               "The same records took {} seconds with PostgreSQL and `psql`, and {} seconds with\n"
               "MySQL and `mysql`.", *(seconds("employees", 2, e) for e in ENGINES))
    loaded = "ZoneTree.Sql.Server loaded Sakila in {} seconds, Northwind in {} seconds and Employees in {} seconds."
    times = [seconds(s, 3) for s in SAMPLES]
    doc.update(loaded, *times)
    for r in engine_rows:
        # The settings table names each engine's release, such as 1.0.8 for 1.0.8.0 or 18.7 for 18.7 (Ubuntu ...).
        version = re.match(r"\d+(?:\.\d+){0,2}", r["version"])
        require(version, f"Unexpected {NAMES[r['engine']]} version {r['version']}")
        doc.update(f"| {NAMES[r['engine']]} {{}} |", version[0])
    readme.update(loaded, *times)
    readme.update("It also loaded **3_919_015 Employees rows in {} seconds**.", seconds("employees", 2))
    readme.update("ZoneTree.Sql.Server loaded **{} rows per second**",
                  number(float(data["employees", "zonetree"]["rows_per_second"]), 0))


def report_files(run, engines, suites):
    """Every published file of the selected suites, as the run would leave it."""
    docs, files, tables = {}, {}, {}

    def doc(path):
        return docs.setdefault(path, Document(path))

    if "comparison" in suites:
        tables = published(run, engines)
        imports = tables["imports"]
        query_report(tables["warm"], tables["readers"], imports, len(tables["check"]), doc("docs/perf-query.md"),
                     doc("README.md"))
        import_report(imports, tables["engines"], doc("docs/perf-imports.md"), doc("README.md"))
        for name, rows in tables.items():
            files[f"benchmarks/reference/servers/{name}.csv"] = csv_text(rows, COLUMNS[name])
        charts = server_charts.render(tables["warm"], tables["readers"], imports)
        charts |= readme_charts.render(tables["warm"], tables["readers"], imports)
        for name, svg in charts.items():
            files[f"docs/images/{name}.svg"] = svg
    if "native" in suites:
        tables["native"] = native_report.load(run.native)
        native_report.native_report(tables["native"], doc("docs/perf.md"), doc("README.md"))
        files["benchmarks/reference/servers/native.csv"] = csv_text(tables["native"], native_report.COLUMNS)
    files |= {path: d.text for path, d in docs.items()}
    return files, tables


def committed(name):
    """A reference CSV as of HEAD, or None."""
    try:
        text = subprocess.run(["git", "show", f"HEAD:benchmarks/reference/servers/{name}.csv"], cwd=ROOT,
                              capture_output=True, text=True, check=True).stdout
    except (OSError, subprocess.CalledProcessError):
        return None
    return list(csv.DictReader(io.StringIO(text)))


def comparison(engines, suites, tables):
    """Markdown comparing each refreshed suite with HEAD."""
    parts = []
    if "comparison" in suites:
        parts.append(engine_comparison(engines, tables))
    if "native" in suites:
        parts.append(native_report.comparison(committed("native"), tables["native"]))
    return "\n".join(parts)


def engine_comparison(engines, tables):
    """The refreshed engines and ZoneTree.Sql.Server's leads against HEAD."""
    head = {name: committed(name) for name in ("warm", "readers", "imports")}
    if None in head.values():
        return "HEAD has no published query results to compare with.\n"
    try:
        return compare(engines, tables, head)
    except KeyError:
        return "HEAD's published results cover a different workload. No comparison.\n"


def compare(engines, tables, head):
    rivals = [e for e in ENGINES if e != "zonetree"]

    def index(rows, field, readers=False):
        return {(r["query"], int(r["readers"]) if readers else r["mode"], r["engine"]): float(r[field]) for r in rows}

    def change(new, old):
        return f"{100 * (new / old - 1):+.1f}%"

    def geomean(pairs):
        return math.exp(sum(math.log(new / old) for new, old in pairs) / len(pairs))

    def leads(data, cases, best):
        return sum(all(best(data[c + ("zonetree",)], data[c + (e,)]) == data[c + ("zonetree",)] != data[c + (e,)]
                       for e in rivals) for c in cases)

    out = []

    def table(header, rows):
        out.extend(["| " + " | ".join(header) + " |", "| " + " | ".join("---" for _ in header) + " |"])
        out.extend("| " + " | ".join(row) + " |" for row in rows)
        out.append("")

    latency = [(q, mode) for q in LABELS for mode in MODES]
    readers = [(q, n) for q in REPRESENTATIVE for n in READERS]
    def loads(rows):
        return {(r["sample"], r["engine"]): float(r["seconds"]) for r in rows}

    old = {f: index(head["warm"], f) for f in FIELDS} | {"qps": index(head["readers"], "queries_per_second", True),
                                                         "import": loads(head["imports"])}
    new = {f: index(tables["warm"], f) for f in FIELDS} | {"qps": index(tables["readers"], "queries_per_second", True),
                                                           "import": loads(tables["imports"])}
    samples = [(s,) for s in SAMPLES]

    out.append("Median latency in µs. Speedups divide each competitor's time by ZoneTree.Sql.Server's, HEAD → run.\n")
    header = ["Query", "Mode", *(f"{SHORT[e]} {h}" for e in engines for h in ("HEAD", "run", "change")),
              *(f"{SHORT[e]} ÷ ZT" for e in rivals)]
    data = old["median_us"], new["median_us"]
    table(header, [
        [q, mode, *(cell for e in engines for cell in (
            number(data[0][q, mode, e]), number(data[1][q, mode, e]), change(data[1][q, mode, e], data[0][q, mode, e]))),
         *(" → ".join(f"{d[q, mode, e] / d[q, mode, 'zonetree']:.2f}×" for d in data) for e in rivals)]
        for q, mode in latency])

    out.append("Queries per second. Ratios divide ZoneTree.Sql.Server's rate by each competitor's, HEAD → run.\n")
    header = ["Query", "Readers", *(f"{SHORT[e]} {h}" for e in engines for h in ("HEAD", "run", "change")),
              *(f"ZT ÷ {SHORT[e]}" for e in rivals)]
    data = old["qps"], new["qps"]
    table(header, [
        [q, str(n), *(cell for e in engines for cell in (
            number(data[0][q, n, e], 0), number(data[1][q, n, e], 0), change(data[1][q, n, e], data[0][q, n, e]))),
         *(" → ".join(f"{d[q, n, 'zonetree'] / d[q, n, e]:.2f}×" for d in data) for e in rivals)]
        for q, n in readers])

    out.append("Import seconds. Speedups divide each competitor's time by ZoneTree.Sql.Server's, HEAD → run.\n")
    header = ["Sample", *(f"{SHORT[e]} {h}" for e in engines for h in ("HEAD", "run", "change")),
              *(f"{SHORT[e]} ÷ ZT" for e in rivals)]
    data = old["import"], new["import"]
    table(header, [
        [s, *(cell for e in engines for cell in (
            number(data[0][s, e], 3), number(data[1][s, e], 3), change(data[1][s, e], data[0][s, e]))),
         *(" → ".join(f"{d[s, e] / d[s, 'zonetree']:.2f}×" for d in data) for e in rivals)]
        for s, in samples])

    for e in engines:
        parts = []
        for key, cases, label, better in [("median_us", latency, "median latency", "faster"),
                                          ("p95_us", latency, "p95 latency", "faster"),
                                          ("qps", readers, "reader throughput", "higher"),
                                          ("import", samples, "import time", "faster")]:
            pairs = [(new[key][c + (e,)], old[key][c + (e,)]) for c in cases]
            improved = sum((n < o) if key != "qps" else (n > o) for n, o in pairs)
            parts.append(f"{label} {100 * (geomean(pairs) - 1):+.1f}% ({improved} of {len(pairs)} {better})")
        out.append(f"{NAMES[e]} against HEAD, geometric mean: " + ", ".join(parts) + ".")
    summary = []
    for key, cases, label, best in [("median_us", latency, "lowest median", min), ("p95_us", latency, "lowest p95", min),
                                    ("qps", readers, "highest throughput", max),
                                    ("import", samples, "fastest import", min)]:
        summary.append(f"{label} {leads(old[key], cases, best)} → {leads(new[key], cases, best)} of {len(cases)}")
    out.append("ZoneTree.Sql.Server leads, HEAD → run: " + ", ".join(summary) + ".")
    return "\n".join(out) + "\n"


def render(run, engines, suites, check):
    """Return the comparison with HEAD after writing, or verifying with check, every published file."""
    files, tables = report_files(run, engines, suites)
    changed = [name for name, text in files.items()
               if not (ROOT / name).exists() or (ROOT / name).read_text() != text]
    if check:
        require(not changed, "Outdated files: " + ", ".join(changed))
        measured = [NAMES[e] for e in engines] + (["the native API benchmark"] if "native" in suites else [])
        print(f"Verified all {len(files)} files for {', '.join(measured)}.")
        return None
    text = comparison(engines, suites, tables)
    for name in changed:
        (ROOT / name).write_text(files[name])
    print(text)
    print(f"Refreshed {len(files)} files ({len(changed)} changed) from {run.path}")
    return text
