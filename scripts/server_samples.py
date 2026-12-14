"""Generate portable SQL from the pinned ZoneTree.Sql benchmark dumps."""
from contextlib import closing
import re
import sqlite3

SAMPLES = {"sakila": 46_273, "northwind": 625_890, "employees": 3_919_015}
ENGINES = ("zonetree", "postgres", "mysql")
INSERT = re.compile(r'^INSERT INTO ("[^"]+"|\w+) VALUES\(')
BLOB = re.compile(r"\bX'([0-9A-F]+)'")
TYPES = {
    "INTEGER": "BIGINT", "INT": "BIGINT", "SMALLINT": "BIGINT",
    "NUMERIC": "DECIMAL(20,6)", "CHAR": "CHAR(1)", "REAL": "DOUBLE PRECISION",
    "BLOB SUB_TYPE TEXT": "TEXT", "DATETIME": "TIMESTAMP",
}


def inserts(source):
    # The only multi-line values are in Northwind. Do not split quoted semicolons.
    with source.open(encoding="utf-8") as lines:
        for line in lines:
            if line.startswith("INSERT INTO ") and line.endswith(";\n"):
                yield line
            elif line.startswith("INSERT INTO "):
                while not sqlite3.complete_statement(line):
                    line += next(lines)
                yield line


def identifier(name):
    if name == "Order Details":
        return '"Order Details"'
    if not name.replace("_", "").isalnum():
        raise ValueError(f"Unexpected identifier {name}")
    return name


def schema(source, engine):
    # Read column and key metadata from SQLite itself. No INSERT is executed here.
    tables, indexes = {}, []
    with closing(sqlite3.connect(":memory:")) as db:
        with source.open(encoding="utf-8") as lines:
            for line in lines:
                if line.startswith(("CREATE TABLE ", "CREATE INDEX ", "CREATE UNIQUE INDEX ")):
                    while not sqlite3.complete_statement(line):
                        line += next(lines)
                    db.execute(line)
        for name, in db.execute("SELECT name FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%'"):
            cols, primary = [], {}
            for _, col, kind, required, _, pk in db.execute("SELECT * FROM pragma_table_info(?)", (name,)):
                if pk:
                    primary[pk] = identifier(col)
                kind = TYPES.get(kind.upper(), kind.upper())
                if (pk or col == "dept_name") and kind == "TEXT":
                    kind = "VARCHAR(255)"
                if engine == "mysql" and kind == "TIMESTAMP":
                    kind = "DATETIME(6)"
                if kind == "BLOB":
                    kind = {"postgres": "BYTEA", "mysql": "LONGBLOB", "zonetree": "BLOB"}[engine]
                cols.append(f"{identifier(col)} {kind}" + (" NOT NULL" if required or pk else ""))
            keys = ", ".join(primary[i] for i in sorted(primary))
            tables[identifier(name)] = f"CREATE TABLE {identifier(name)} ({', '.join(cols)}, PRIMARY KEY ({keys}));"
            for _, idx, unique, origin, _ in db.execute("SELECT * FROM pragma_index_list(?) ORDER BY seq DESC", (name,)):
                if origin == "pk":
                    continue
                names = ", ".join(identifier(r[2]) for r in db.execute("SELECT * FROM pragma_index_info(?)", (idx,)))
                label = identifier(idx) if origin == "c" else f"uq_{name}_{len(indexes)}"
                indexes.append(f"CREATE {'UNIQUE ' if unique else ''}INDEX {label} ON {identifier(name)} ({names});")
    return tables, indexes


def convert(source, dest):
    """Keep row order and values. All clients execute one INSERT per row in one transaction."""
    tables, indexes = schema(source, dest.parent.name)
    counts = dict.fromkeys(tables, 0)
    engine = dest.parent.name
    dest.parent.mkdir(parents=True, exist_ok=True)
    with dest.open("w", encoding="utf-8") as out:
        if engine == "mysql":
            print("SET SESSION sql_mode = 'STRICT_ALL_TABLES,ANSI_QUOTES,NO_BACKSLASH_ESCAPES';", file=out)
        print(*tables.values(), "BEGIN;", sep="\n", file=out)
        for statement in inserts(source):
            match = INSERT.match(statement)
            if not match:
                raise ValueError(f"Unexpected INSERT: {statement[:75]}")
            table = identifier(match[1].strip('"'))
            counts[table] += 1
            if source.stem == "northwind":
                statement = f"INSERT INTO {table} VALUES(" + statement[match.end():]
                if engine == "postgres" and table in ("Categories", "Employees"):
                    statement = BLOB.sub(r"decode('\1','hex')", statement)
            out.write(statement)
        print("COMMIT;", *indexes, sep="\n", file=out)
    if sum(counts.values()) != SAMPLES[source.stem]:
        raise ValueError(f"Incorrect row count in {source}: {counts}")
    return counts
