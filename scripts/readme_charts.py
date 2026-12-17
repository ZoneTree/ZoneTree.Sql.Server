#!/usr/bin/env python3
"""Regenerate the server overview and CPU figures from the checked-in measurements."""
from pathlib import Path

from server_charts import COLORS, ENGINES, LABELS, READERS, SAMPLES, legend, rows
from bench_charts import Chart, GRID, MUTED, WHITE, scale

ROOT = Path(__file__).resolve().parents[1]
DATA = ROOT / "benchmarks/reference/servers"
IMAGES = ROOT / "docs/images"


def overview(warm, readers, imports):
    def wins(data, best):
        return sum(values[0] == best(values) for values in data.values())

    chart = Chart(428, "SQL over loopback TCP", "Sakila, Northwind and Employees   ·   One 20-core host   ·   Each panel has its own scale",
                  "Counts show how often ZoneTree.Sql.Server led. Each panel also compares one example across the three engines.")
    legend(chart, 48)
    panels = [
        (warm, min, "lowest median latency", "Four-table order lookup", "Prepared   ·   Lower is better", warm["N4", "prepared"], "µs"),
        (readers, max, "highest throughput", "Employee lookup", "20 readers   ·   Higher is better", readers["E1", 20], "queries/s"),
        (imports, min, "fastest SQL dump load", "Employees import", "One INSERT per row   ·   Lower is better", imports["employees"], "s"),
    ]
    for i, (data, best, metric, case, note, values, unit) in enumerate(panels):
        x = 36 + i * 344
        if i:
            chart.line(x - 22, 126, x - 22, 402)
        chart.text(x, 160, f"{wins(data, best)} / {len(data)}", 34, COLORS[0], 700)
        chart.text(x, 187, metric, 18, WHITE, 600)
        chart.text(x, 232, case, 21, WHITE, 700)
        chart.text(x, 256, note, 15, MUTED)
        for j, (name, value, color) in enumerate(zip(("ZoneTree", "PostgreSQL", "MySQL"), values, COLORS)):
            y = 294 + 45 * j
            caption = f"{value:_.0f} {unit}" if best is max else f"{value:.2f} {unit}"
            chart.text(x, y, name, 16, WHITE)
            chart.text(x + 300, y, caption, 17, color, 700, "end")
            chart.rect(x, y + 9, 300, 8, GRID, 4)
            chart.rect(x, y + 9, 300 * value / max(values), 8, color, 4)
    return chart.render()


def prepared(warm):
    chart = Chart(596, "Prepared query speedups",
                  "Faster of PostgreSQL and MySQL ÷ ZoneTree.Sql.Server   ·   Median latency   ·   Higher is better",
                  "The 24 core queries share one scale. A ratio of 2 means ZoneTree.Sql.Server returned the result in half the time.")
    groups = [
        ("S", "Sakila", ["Film title", "Missing film", "50 film IDs", "Last-name lookup", "Customer rentals",
                         "Latest rentals", "Rentals by film range", "Customer payments"]),
        ("N", "Northwind", ["Customer by ID", "Order line", "Lines for one order", "Order details",
                            "Orders in 2016", "Units by product", "Gross amount by order", "Top customers"]),
        ("E", "Employees", ["Employee by ID", "Salary history", "Latest salary", "Average salary",
                            "Pay over 100_000", "Peak pay per employee", "Top 100 salaries", "Department averages"]),
    ]
    ratios = {key: min(v[1:]) / v[0] for (key, mode), v in warm.items() if mode == "prepared" and not key.endswith("w")}
    limit = scale(max(ratios.values()))
    for i, (prefix, name, labels) in enumerate(groups):
        x = 36 + i * 344
        if i:
            chart.line(x - 22, 126, x - 22, 567)
        chart.text(x, 153, name, 23, WHITE, 700)
        for j, label in enumerate(labels):
            key = prefix + str(j + 1)
            y = 193 + 50 * j
            ratio = ratios[key]
            chart.text(x, y, key, 15, MUTED, 600)
            chart.text(x + 32, y, label, 16, WHITE)
            chart.text(x + 300, y, f"{ratio:.2f}×", 17, COLORS[0], 700, "end")
            chart.rect(x, y + 9, 300, 8, GRID, 3)
            chart.rect(x, y + 9, 300 * ratio / limit, 8, COLORS[0], 3)
            chart.rect(x + 300 / limit, y + 6, 1, 14, WHITE, 0)
    chart.rect(771, 34, 1, 19, WHITE, 0)
    chart.text(783, 49, "1× = equal latency", 17, WHITE)
    return chart.render()


def transport():
    data = {}
    for r in rows(DATA / "transport.csv"):
        seconds = float(r["server_cpu_seconds"]) + float(r["client_cpu_seconds"])
        data[r["query"], int(r["readers"]), r["mode"]] = seconds * 1_000_000 / int(r["executions"])
    chart = Chart(470, "CPU per query", "Client + server CPU time in µs   ·   Lower is better   ·   Independent vertical scales",
                  "Three ZoneTree.Sql.Server transport configurations under continuous load. All clients use synchronous ADO.NET calls.")
    modes = [("async", "Async reader", COLORS[1]), ("blocking", "Synchronous", COLORS[2]), ("adaptive", "Adaptive", COLORS[0])]
    for x, (_, name, color) in zip((515, 697, 881), modes):
        chart.rect(x, 38, 12, 12, color, 3)
        chart.text(x + 20, 50, name, 18, color, 600)
    for i, (key, name) in enumerate([("E1", "Employee by ID"), ("S3", "50 film IDs"), ("N4", "Order details")]):
        x = 36 + i * 344
        chart.text(x, 151, f"{key}   {name}", 20, WHITE, 600)
        counts = (1, 4, 8, 20)
        limit = scale(max(data[key, n, mode] for n in counts for mode, _, _ in modes))
        for tick in range(5):
            y = 377 - tick * 47
            chart.line(x + 40, y, x + 300, y)
            chart.text(x + 30, y + 5, f"{limit*tick/4:g}", 15, anchor="end")
        for j, count in enumerate(counts):
            cx = x + 72 + 65 * j
            for index, (mode, _, color) in enumerate(modes):
                h = 188 * data[key, count, mode] / limit
                chart.rect(cx - 23 + index * 16, 377 - h, 14, h, color, 2)
            chart.text(cx, 403, count, 16, WHITE, anchor="middle")
        chart.text(x + 170, 436, "Readers", 16, anchor="middle")
    return chart.render()


def render(warm_rows, reader_rows, import_rows):
    """The two README figures that depend on the query comparison."""
    timings = {(r["query"], r["mode"], r["engine"]): float(r["median_us"]) for r in warm_rows}
    warm = {(q, m): [timings[q, m, e] for e in ENGINES] for q in LABELS for m in ("prepared", "adhoc")}
    rates = {(r["query"], int(r["readers"]), r["engine"]): float(r["queries_per_second"]) for r in reader_rows}
    readers = {(q, n): [rates[q, n, e] for e in ENGINES] for q in ("S3", "N4", "E1") for n in READERS}
    times = {(r["sample"], r["engine"]): float(r["seconds"]) for r in import_rows}
    imports = {s: [times[s, e] for e in ENGINES] for s in SAMPLES}
    return {"readme-overview": overview(warm, readers, imports), "readme-queries": prepared(warm)}


def main():
    charts = render(rows(DATA / "warm.csv"), rows(DATA / "readers.csv"), rows(DATA / "imports.csv"))
    charts["server-cpu"] = transport()
    IMAGES.mkdir(parents=True, exist_ok=True)
    for name, svg in charts.items():
        (IMAGES / f"{name}.svg").write_text(svg, encoding="utf-8")


if __name__ == "__main__":
    main()
