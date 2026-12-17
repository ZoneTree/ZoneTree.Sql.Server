"""Validate the native API benchmark's output and update perf.md and the README from it."""
from decimal import Decimal, ROUND_HALF_UP
import json
import math

from server_results import require

TRANSPORTS = ("tcp", "unix")
TITLES = {"tcp": "Loopback TCP", "unix": "Unix socket"}
WORKLOADS = ("point", "range", "insert", "update", "transfer", "bulk", "scan")
THREADS = (1, 16)
TABLE_ROWS = 100_000
ROWS_PER_OPERATION = {"echo": 1, "point": 1, "insert": 1, "update": 1, "transfer": 2, "bulk": 1000, "scan": TABLE_ROWS}
COLUMNS = ["transport", "kind", "workload", "threads", "operations", "rows", "seconds", "p50_us", "p99_us", "p999_us",
           "client_allocated_bytes", "server_allocated_bytes"]
# The settings the published report describes. refresh-perf.py passes them to the harness.
SETTINGS = ["--threads", ",".join(map(str, THREADS)), "--seconds", "5", "--warmup", "2", "--rows", str(TABLE_ROWS)]


def cases():
    """The harness's order: for each thread count, the echo, then embedded and server for each workload."""
    for threads in THREADS:
        yield "floor", "echo", threads
        for workload in WORKLOADS:
            n = min(threads, 4) if workload in ("bulk", "scan") else threads
            yield "embedded", workload, n
            yield "server", workload, n


def load(folder):
    """Both transports' harness output as published rows. Raise if any case is missing or implausible."""
    rows = []
    for transport in TRANSPORTS:
        header = (folder / f"{transport}.md").read_text().splitlines()[2]
        require(" 20 cores, " in header and "Native AOT: True" in header and
                f"Transport {transport}, 100,000 rows, 5 s measured after 2 s." in header,
                f"Unexpected native API settings: {header}")
        # Keep the harness's numbers as written, so the reference CSV records them exactly.
        results = [json.loads(line, parse_float=str, parse_int=str)
                   for line in (folder / f"{transport}.json").read_text().splitlines()]
        require([(r["kind"], r["workload"], int(r["threads"])) for r in results] == list(cases()),
                f"Incomplete or changed native API cases over {transport}")
        for r in results:
            name = f"{r['kind']} {r['workload']} with {r['threads']} threads over {transport}"
            operations, count = int(r["operations"]), int(r["rows"])
            expected = ROWS_PER_OPERATION.get(r["workload"])
            require(operations > 0 and int(r["checksum"]) == count, f"No operations or a wrong checksum for {name}")
            # A range returns up to 50 rows. Ranges that start near the last key return fewer.
            require(count == expected * operations if expected else 49 * operations <= count <= 50 * operations,
                    f"Unexpected rows per operation for {name}")
            require(4.9 < float(r["seconds"]) < 5.5, f"Unexpected measured time for {name}")
            require(0 < float(r["p50"]) <= float(r["p99"]) <= float(r["p999"]), f"Invalid latency for {name}")
            require(int(r["allocatedBytes"]) >= 0 and (int(r["serverAllocatedBytes"]) < 0) == (r["kind"] == "embedded"),
                    f"Missing allocations for {name}")
            rows.append(dict(transport=transport, kind=r["kind"], workload=r["workload"], threads=r["threads"],
                             operations=r["operations"], rows=r["rows"], seconds=r["seconds"], p50_us=r["p50"],
                             p99_us=r["p99"], p999_us=r["p999"], client_allocated_bytes=r["allocatedBytes"],
                             server_allocated_bytes=r["serverAllocatedBytes"]))
    return rows


def fixed(value, digits=0):
    """The harness's own report format: .NET rounds the exact value half away from zero. Group with _."""
    text = str(Decimal(value).quantize(Decimal(1).scaleb(-digits), rounding=ROUND_HALF_UP))
    whole, dot, fraction = text.partition(".")
    return f"{int(whole):_}" + dot + fraction


def rate(r, field="operations"):
    return int(r[field]) / float(r["seconds"])


def index(rows):
    return {(r["transport"], r["kind"], r["workload"], int(r["threads"])): r for r in rows}


def native_report(rows, doc, readme):
    data = index(rows)
    for transport in TRANSPORTS:
        lines, embedded = [], None
        for kind, workload, threads in cases():
            r = data[transport, kind, workload, threads]
            embedded = r if kind == "embedded" else embedded
            operations, server = int(r["operations"]), int(r["server_allocated_bytes"])
            lines.append([
                fixed(rate(r)), fixed(rate(r, "rows")), fixed(float(r["p50_us"]), 1), fixed(float(r["p99_us"]), 1),
                fixed(float(r["p999_us"]), 1), fixed(int(r["client_allocated_bytes"]) / operations),
                fixed(server / operations) if server >= 0 else "",
                fixed(rate(r) / rate(embedded), 2) if kind == "server" else ""])
        doc.table(f"### {TITLES[transport]}", lines, [[workload, str(threads), kind] for kind, workload, threads in cases()])

    def server(workload, threads, transport="tcp"):
        return data[transport, "server", workload, threads]

    transfers, inserts = fixed(rate(server("transfer", 16))), fixed(rate(server("insert", 16)))
    bulk = server("bulk", 4)
    doc.update("ZoneTree.Sql.Server completed {}\natomic transfers and {} individually committed inserts per second.",
               transfers, inserts)
    doc.update("a point query took {} µs at the median.", fixed(float(server("point", 1)["p50_us"]), 1))
    doc.update("Bulk inserts with four\nworkers reached {} rows per second, {} times the embedded engine's rate.",
               fixed(rate(bulk, "rows")), fixed(rate(bulk) / rate(data["tcp", "embedded", "bulk", 4]), 2))
    readme.update("16 client threads completed **{} transfers per second**", transfers)
    readme.update("The same setup handled **{} individually committed inserts per second**.", inserts)


def comparison(head, rows):
    """Markdown comparing the server's native API results with HEAD's."""
    if head is None:
        return "HEAD has no native API results to compare with.\n"
    old, new = index(head), index(rows)
    keys = [(t, "server", w, n) for t in TRANSPORTS for kind, w, n in cases() if kind == "server"]
    if any(k not in old for k in keys):
        return "HEAD's native API results cover different cases. No comparison.\n"

    def ratio(data, k):
        return rate(data[k]) / rate(data[k[0], "embedded", k[2], k[3]])

    out = ["Native API server operations per second and median latency, HEAD → run.\n",
           "| Transport | Workload | Threads | HEAD ops/s | run ops/s | change | p50 µs | remote/embedded |",
           "| --- | --- | --- | --- | --- | --- | --- | --- |"]
    for k in keys:
        a, b = old[k], new[k]
        out.append(f"| {k[0]} | {k[2]} | {k[3]} | {fixed(rate(a))} | {fixed(rate(b))} | {100 * (rate(b) / rate(a) - 1):+.1f}% "
                   f"| {fixed(float(a['p50_us']), 1)} → {fixed(float(b['p50_us']), 1)} "
                   f"| {ratio(old, k):.2f} → {ratio(new, k):.2f} |")
    out.append("")
    for transport in TRANSPORTS:
        pairs = [(rate(new[k]), rate(old[k])) for k in keys if k[0] == transport]
        mean = math.exp(sum(math.log(n / o) for n, o in pairs) / len(pairs))
        higher = sum(n > o for n, o in pairs)
        out.append(f"Native API over {transport} against HEAD, geometric mean of server ops/s: "
                   f"{100 * (mean - 1):+.1f}% ({higher} of {len(pairs)} higher).")
    return "\n".join(out) + "\n"
