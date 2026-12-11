using System.Text;

namespace ZoneTree.Sql.Server.Fuzz;

/// <summary>A statement text and the keys of its parameters: "?1" binds by index, ":a", "@a" or "$a" by name.</summary>
sealed record SqlText(string Sql, params string[] Keys);

/// <summary>
/// The SQL a fuzzing client sends: texts over the tables <see cref="FuzzServer"/> makes (t, big, dyn and s in main,
/// tiny in the fz databases), each worker's own table w{n}, scripts, transactions, errors, nesting, and texts
/// assembled from tokens or changed byte by byte.
/// </summary>
sealed class SqlCorpus(int worker, int maxNesting)
{
  static readonly SqlText[] Texts =
  [
    new("SELECT * FROM t WHERE id = ?1", "?1"),
    new("SELECT id, a, b, c FROM t WHERE id > ?1 ORDER BY id LIMIT ?2", "?1", "?2"),
    new("SELECT * FROM t"),
    new("SELECT * FROM t ORDER BY a DESC, id"),
    new("SELECT id, v, w FROM big"),
    new("SELECT * FROM big WHERE id >= ?1 ORDER BY id", "?1"),
    new("SELECT v FROM big WHERE id = :id", ":id"),
    new("SELECT w, id FROM big WHERE id = @id", "@id"),
    new("SELECT * FROM dyn ORDER BY id"),
    new("SELECT d.t, d.b, q.x FROM dyn AS d, (SELECT 1 AS x UNION ALL SELECT 'two' UNION ALL SELECT 3.5 UNION ALL SELECT NULL) AS q"),
    new("SELECT b, t FROM dyn WHERE id > ?1 ORDER BY id DESC", "?1"),
    new("SELECT ?1, ?2, ?3", "?1", "?2", "?3"),
    new("SELECT :a || :b, @c + 1, $d", ":a", ":b", "@c", "$d"),
    new("SELECT count(*), sum(a), avg(c), min(b), max(b), total(a) FROM t"),
    new("SELECT a % 7 AS k, count(*), group_concat(b) FROM t GROUP BY k ORDER BY k"),
    new("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 3000) SELECT x, x * 2.5, 'r' || x, hex(x) FROM c"),
    new("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 30000) SELECT count(*), sum(x) FROM c"),
    new("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < min(abs(?1), 5000)) SELECT x FROM c ORDER BY x DESC", "?1"),
    new("SELECT t.id, s.v FROM t LEFT JOIN s ON s.id = t.id WHERE t.id < ?1", "?1"),
    new("SELECT * FROM s WHERE id BETWEEN ?1 AND ?2", "?1", "?2"),
    new("SELECT CAST(?1 AS INTEGER), CAST(?1 AS TEXT), CAST(?1 AS REAL), typeof(?1)", "?1"),
    new("SELECT 1 / 0, 9223372036854775807 + ?1", "?1"),
    new("SELECT length(?1), upper(?1), substr(?1, 2, 3), hex(?1)", "?1"),
    new("SELECT json_extract(?1, '$.a'), json_array(1, ?2)", "?1", "?2"),
    new("VALUES (1, 'a'), (2, NULL), (3, x'00ff')"),
    new("SELECT * FROM (SELECT id, a FROM t WHERE a > ?1) AS q ORDER BY a LIMIT 50", "?1"),
    new("SELECT ?1 IS NULL, coalesce(?1, ?2), nullif(?1, ?2)", "?1", "?2"),
    new("SELECT e, f, g, h, i, j FROM t WHERE id <= ?1", "?1"),
    new("SELECT * FROM t WHERE b LIKE ?1", "?1"),
    new("SELECT * FROM missing_table"),
    new("SELECT nope FROM t"),
    new("PRAGMA table_info(t)"),
    new("PRAGMA user_version"),
    new("PRAGMA user_version = 7"),
    new("PRAGMA busy_timeout = 20"),
    new("PRAGMA busy_timeout"),
    new("EXPLAIN SELECT * FROM t WHERE id = 1"),
    new("SELECT * FROM tiny"),
    new("INSERT INTO tiny(v) VALUES (?1)", "?1"),
    new("INSERT OR REPLACE INTO s(id, v) VALUES (abs(?1) % 1000, ?2)", "?1", "?2"),
    new("UPDATE s SET v = ?2 WHERE id = abs(?1) % 1000", "?1", "?2"),
    new("DELETE FROM s WHERE id = abs(?1) % 1000", "?1"),
    new("INSERT INTO s(id, v) VALUES (abs(?1) % 1000, ?2)", "?1", "?2"),
    new("DELETE FROM s WHERE id >= 500"),
    new("INSERT INTO s(id, v) SELECT id + 2000, b FROM t WHERE id < 0"),
    new("UPDATE t SET a = a WHERE id = ?1", "?1"),
    new("BEGIN"),
    new("BEGIN IMMEDIATE"),
    new("COMMIT"),
    new("ROLLBACK"),
    new("SAVEPOINT sp"),
    new("RELEASE sp"),
    new("ROLLBACK TO sp"),
    new("CREATE TEMP TABLE IF NOT EXISTS tmp_x(a INTEGER, b TEXT)"),
    new("INSERT INTO tmp_x VALUES (?1, ?2)", "?1", "?2"),
    new("SELECT * FROM tmp_x"),
    new("DROP TABLE IF EXISTS tmp_x"),
    new("CREATE TABLE IF NOT EXISTS w{w}(id INTEGER PRIMARY KEY, v TEXT)"),
    new("DROP TABLE IF EXISTS w{w}"),
    new("INSERT OR REPLACE INTO w{w}(id, v) VALUES (abs(?1) % 100, ?2)", "?1", "?2"),
    new("ALTER TABLE w{w} ADD COLUMN c{n} TEXT"),
    new("CREATE INDEX IF NOT EXISTS w{w}_v ON w{w}(v)"),
    new("SELECT * FROM w{w}"),
    new("CREATE VIEW IF NOT EXISTS w{w}_view AS SELECT id FROM w{w}"),
    new("DROP VIEW IF EXISTS w{w}_view"),
    new("BEGIN; INSERT OR REPLACE INTO s(id, v) VALUES (abs(?1) % 1000, 'script'); SELECT * FROM s WHERE id < 20; COMMIT", "?1"),
    new("SELECT 1; SELECT 2, 3; SELECT * FROM big"),
    new("SELECT * FROM t; SELECT * FROM dyn; SELECT * FROM big"),
    new("SELECT * FROM big; SELECT ?1", "?1"),
    new(""),
    new("-- only a comment"),
    new(";;"),
    new("SELECT 1; SELEC 2"),
    new("SELEC 1"),
    new("SELECT * FROM"),
    new("SELECT (1"),
    new("SELECT 'unterminated"),
    new("SELECT ?0"),
    new("SELECT ?99999999999"),
    new("INSERT INTO s VALUES ("),
  ];

  static readonly string[] Tokens =
  [
    "SELECT", "FROM", "WHERE", "(", ")", ",", "*", "1", "'a'", "?", "?1", "?2", ":x", "@y", "$z", "t", "s", "big", "dyn", "id",
    "a", "b", "v", "NULL", "AND", "OR", "NOT", "CASE", "WHEN", "THEN", "ELSE", "END", "IN", "LIKE", "||", "+", "-", "/", "%", "=",
    "<>", "ORDER BY", "GROUP BY", "LIMIT", "OFFSET", "UNION", "JOIN", "ON", "AS", "CAST", "INTEGER", "TEXT", "x'00'", "1e999",
    "-9223372036854775808", "9223372036854775808", ";", "--", "/*", "*/", "\"q\"", "[b]", "`c`", "WITH", "RECURSIVE", "VALUES",
    "INSERT", "INTO", "DELETE", "UPDATE", "SET", "COLLATE", "NOCASE", "ESCAPE", "BETWEEN", "EXISTS", "ALL", "DISTINCT", "OVER",
    "PARTITION BY", "ROWS", "FILTER", "count(", "sum(", "abs(", "length(", "json_extract(", "BEGIN", "COMMIT", "ROLLBACK",
    "SAVEPOINT", "RELEASE", "PRAGMA", "EXPLAIN", "CREATE", "TABLE", "INDEX", "DROP", "IF", "TEMP", "PRIMARY KEY", "0.5", "''",
    "'é€'", "x'", "?999", "\u0000", "\t", "\n",
  ];

  readonly int worker = worker;
  readonly int maxNesting = maxNesting;

  /// <summary>One of the texts, with the worker's table and a column name filled in.</summary>
  public SqlText Pick(Rng rng)
  {
    var text = rng.Pick(Texts);
    if (!text.Sql.Contains('{'))
      return text;
    return text with { Sql = text.Sql.Replace("{w}", worker.ToString()).Replace("{n}", rng.Next(40).ToString()) };
  }

  /// <summary>A text that probes the parser: nesting, tokens in any order, or a known text changed.</summary>
  public SqlText Odd(Rng rng)
  {
    switch (rng.Next(5))
    {
      case 4:
        {
          // Wide: a script of many statements, bound by many keys.
          var statements = 1 + rng.Size(2000);
          var sb = new StringBuilder();
          for (var i = 0; i < statements; ++i)
            sb.Append("SELECT ?1, :a;");
          var keys = new string[rng.Size(2000)];
          for (var i = 0; i < keys.Length; ++i)
            keys[i] = rng.Chance(50) ? "?" + (1 + rng.Next(4)) : ":a";
          return new SqlText(sb.ToString(), keys);
        }
      case 0:
        return new SqlText(Nested(rng, 1 + rng.Size(maxNesting)));
      case 1:
        {
          var sb = new StringBuilder();
          var count = 1 + rng.Size(40);
          for (var i = 0; i < count; ++i)
            sb.Append(rng.Pick(Tokens)).Append(rng.OneIn(8) ? "" : " ");
          return new SqlText(sb.ToString(), rng.Chance(50) ? ["?1"] : []);
        }
      default:
        {
          var text = Pick(rng);
          return text with { Sql = Mutate(rng, text.Sql) };
        }
    }
  }

  /// <summary>An expression nested <paramref name="depth"/> deep, in one of the shapes the parser recurses on.</summary>
  public static string Nested(Rng rng, int depth)
  {
    var sb = new StringBuilder();
    switch (rng.Next(5))
    {
      case 0:
        sb.Append("SELECT ").Append('(', depth).Append('1').Append(')', depth);
        break;
      case 1:
        sb.Append("SELECT ");
        for (var i = 0; i < depth; ++i)
          sb.Append("abs(");
        sb.Append("-1").Append(')', depth);
        break;
      case 2:
        sb.Append("SELECT ");
        for (var i = 0; i < depth; ++i)
          sb.Append("CASE WHEN ?1 THEN ");
        sb.Append('1');
        for (var i = 0; i < depth; ++i)
          sb.Append(" END");
        break;
      case 3:
        for (var i = 0; i < depth; ++i)
          sb.Append("SELECT * FROM (");
        sb.Append("SELECT 1 AS x").Append(')', depth);
        break;
      default:
        sb.Append("SELECT 1");
        for (var i = 0; i < depth; ++i)
          sb.Append(" + 1");
        break;
    }
    return sb.ToString();
  }

  /// <summary>Changes a text a few characters at a time, or joins it to another.</summary>
  public string Mutate(Rng rng, string sql)
  {
    var sb = new StringBuilder(sql);
    var count = 1 + rng.Size(4);
    for (var m = 0; m < count; ++m)
    {
      var at = sb.Length == 0 ? 0 : rng.Next(sb.Length);
      switch (rng.Next(6))
      {
        case 0:
          if (sb.Length > 0)
            sb.Remove(at, Math.Min(sb.Length - at, 1 + rng.Size(8)));
          break;
        case 1:
          sb.Insert(at, rng.Pick(Tokens));
          break;
        case 2:
          if (sb.Length > 0)
            sb[at] = (char)rng.Range(1, 128);
          break;
        case 3:
          sb.Length = at;
          break;
        case 4:
          sb.Append(rng.OneIn(2) ? "; " : " ").Append(Pick(rng).Sql);
          break;
        default:
          sb.Insert(at, (char)rng.Range(0x80, 0xFFFF));
          break;
      }
    }
    return sb.ToString();
  }
}
