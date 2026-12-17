"""Generate the comparison report figures and tables from complete CSVs. No third-party modules."""
import csv
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

from server_samples import ENGINES, SAMPLES

# Reuse the embedded reports' SVG palette, typography and drawing primitives. Append the sibling's
# scripts so that modules with the same name, such as readme_charts, still resolve to this repository.
sys.path.append(str(Path(__file__).resolve().parents[2] / "ZoneTree.Sql/scripts"))
from bench_charts import Chart, GOLD, GRID, MINT, MUTED, WHITE, scale


NAMES = ("ZoneTree.Sql.Server", "PostgreSQL", "MySQL")
COLORS = (MINT, "#85b8ff", GOLD)
LABELS = {
    "S1": "Film title by ID", "S1w": "Film, all columns", "S2": "Missing film",
    "S3": "50 film IDs", "S3w": "50 films, all columns", "S4": "Customer by last name",
    "S5": "Rentals by customer", "S6": "Latest 20 rentals", "S7": "Rentals by film range",
    "S8": "Payments by customer", "N1": "Customer by text ID", "N2": "Line by composite key",
    "N3": "Lines for one order", "N4": "Four-table order details", "N5": "Orders in 2016",
    "N6": "Units by product", "N7": "Gross amount by order", "N8": "Top 10 customers",
    "E1": "Employee by ID", "E2": "Salary history", "E3": "Latest salary",
    "E4": "Average salary", "E5": "Current pay over 100_000", "E6": "Peak pay per employee",
    "E7": "Top 100 salaries", "E8": "Mean pay by department",
}
READERS = (1, 2, 4, 8, 16, 20)


def rows(path):
    with path.open() as file:
        return list(csv.DictReader(file))


def legend(chart, y):
    for x, name, color in zip([521, 757, 929], NAMES, COLORS):
        chart.rect(x, y - 10, 12, 12, color, 3)
        chart.text(x + 20, y + 2, name, 18, color, 600)


def load_times(data):
    chart = Chart(394, "SQL dump imports", "Elapsed seconds   ·   One INSERT per row   ·   Lower is better   ·   Independent scales",
                  "Each panel compares three command-line clients over TCP, including the final commit and index builds.")
    legend(chart, 48)
    for i, (name, count) in enumerate(SAMPLES.items()):
        x = 36 + i * 344
        if i:
            chart.line(x - 22, 126, x - 22, 364)
        chart.text(x, 152, name.title(), 25, WHITE, 700)
        chart.text(x, 181, f"{count:_} rows", 18)
        values = [float(data[name, e]["seconds"]) for e in ENGINES]
        for j, (time, color, engine) in enumerate(zip(values, COLORS, NAMES)):
            y = 220 + 59 * j
            chart.text(x, y, engine, 18, WHITE)
            chart.text(x + 300, y, f"{time:.3f} s", 20, color, 700, "end")
            chart.rect(x, y + 11, 300, 11, GRID, 4)
            chart.rect(x, y + 11, 300 * time / max(values), 11, color, 4)
    return chart.render()


def latency(data):
    chart = Chart(675, "Prepared queries", "Median latency   ·   Lower is better   ·   Bar lengths compare engines within each row",
                  "One lookup, one multi-table query and one report from each sample. Units are shown per row.")
    legend(chart, 48)
    for x, name, color in zip((745, 875, 1000), ("ZoneTree", "PostgreSQL", "MySQL"), COLORS):
        chart.text(x, 139, name, 17, color, 600, "end")
    for i, key in enumerate(("S1", "S7", "S8", "N1", "N4", "N6", "E1", "E8", "E6")):
        y = 175 + 56 * i
        values = [float(data[key, "prepared", e]["median_us"]) for e in ENGINES]
        unit, factor = ("ms", 1000) if max(values) >= 1000 else ("µs", 1)
        if i and i % 3 == 0:
            chart.line(36, y - 28, 1024, y - 28)
        chart.text(36, y + 6, key, 17, MUTED, 600)
        chart.text(82, y + 6, LABELS[key], 18, WHITE)
        chart.text(345, y + 6, unit, 16, MUTED, 600, "end")
        for j, (value, color) in enumerate(zip(values, COLORS)):
            chart.rect(372, y - 18 + j * 13, 253 * value / max(values), 9, color, 2)
            chart.text(745 + 130 * j, y + 6, f"{value/factor:_.2f}", 19, color, 600, "end")
    return chart.render()


def readers(data):
    chart = Chart(478, "Concurrent readers", "Prepared queries per second   ·   Higher is better   ·   Independent vertical scales",
                  "From one to twenty readers, each with a separate TCP connection. Labels below show rates with 20 readers.")
    legend(chart, 48)
    for i, key in enumerate(("S3", "N4", "E1")):
        left = 95 + 344 * i
        chart.text(left - 59, 148, key + "   " + LABELS[key], 20, WHITE, 600)
        limit = scale(max(data[key, n, e] for n in READERS for e in ENGINES))
        for tick in range(5):
            y = 326 - 38 * tick
            chart.line(left, y, left + 230, y)
            rate = limit * tick / 4
            label = f"{rate/1_000_000:g}M" if rate >= 1_000_000 else f"{rate/1000:g}k"
            chart.text(left - 9, y + 5, label if tick else "0", 15, anchor="end")
        for n in READERS:
            chart.text(left + (n-1)*230/19, 350, n, 14, anchor="middle")
        chart.text(left + 115, 377, "Readers", 16, anchor="middle")
        chart.text(left + 92, 415, "Queries/s at 20 readers", 16, WHITE, 600, "middle")
        for j, (e, color) in enumerate(zip(ENGINES, COLORS)):
            points = [(left + (n-1)*230/19, 326 - 152*data[key, n, e]/limit) for n in READERS]
            ET.SubElement(chart.svg, "polyline", points=" ".join(f"{x:.2f},{y:.2f}" for x, y in points),
                          stroke=color, fill="none", **{"stroke-width": "3.5", "stroke-linejoin": "round"})
            for x, y in points:
                ET.SubElement(chart.svg, "circle", cx=f"{x:.2f}", cy=f"{y:.2f}", r="4", fill=color)
            chart.text(left - 12 + j * 104, 448, f"{data[key, 20, e]:_.0f}", 18, color, 700, "middle")
    return chart.render()


def write_import_chart(results, output):
    output.mkdir(parents=True, exist_ok=True)
    imports = {(r["sample"], r["engine"]): r for r in rows(results / "imports.csv")}
    (output / "server-imports.svg").write_text(load_times(imports), encoding="utf-8")


def render(warm_rows, reader_rows, import_rows):
    imports = {(r["sample"], r["engine"]): r for r in import_rows}
    warm = {(r["query"], r["mode"], r["engine"]): r for r in warm_rows}
    rates = {(r["query"], int(r["readers"]), r["engine"]): float(r["queries_per_second"]) for r in reader_rows}
    return {"server-imports": load_times(imports), "server-queries": latency(warm), "server-readers": readers(rates)}


def write_charts(results, output):
    output.mkdir(parents=True, exist_ok=True)
    charts = render(*(rows(results / f"{name}.csv") for name in ("warm", "readers", "imports")))
    for name, svg in charts.items():
        (output / f"{name}.svg").write_text(svg, encoding="utf-8")


if __name__ == "__main__":
    write_charts(Path(sys.argv[1]), Path(sys.argv[2]))
