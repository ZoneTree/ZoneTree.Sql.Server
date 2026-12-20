using System.Text;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Fuzz;

/// <summary>A statement text and the keys of its parameters: "?1" binds by index, ":a", "@a" or "$a" by name.</summary>
sealed record SqlText(string Sql, params string[] Keys);

/// <summary>
/// The SQL a fuzzing client sends: texts over the tables <see cref="FuzzServer"/> makes (t, big, dyn and s in main,
/// tiny in the fz databases), each worker's own table w{n}, scripts, transactions, errors, nesting, the
/// administration statements and zt_ functions, and texts assembled from tokens or changed byte by byte.
/// </summary>
/// <remarks>
/// The administration statements name the databases and users <see cref="Requests"/> does: never main or control as
/// a database to drop, never a user of the run's connections. SHUTDOWN goes only to a worker whose user is never an
/// administrator (<paramref name="shutdown"/>), which the server refuses: the run drains at its end. An
/// administrator's operations may make u0 to u3 administrators, so their workers never send it.
/// </remarks>
sealed class SqlCorpus(int worker, int maxNesting, bool shutdown)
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

  /// <summary>
  /// The administration statements, whole and garbled, and the zt_ functions: {db}, {copy}, {name}, {user} and
  /// {verifier} take a database, one to back up, a backup's name, a user and a verifier of the run's password.
  /// </summary>
  static readonly SqlText[] AdministrationTexts =
  [
    new("CREATE DATABASE IF NOT EXISTS {db}"),
    new("CREATE DATABASE {db} SINGLE FILE"),
    new("DROP DATABASE IF EXISTS {db}"),
    new("DROP DATABASE {db}"),
    new("ALTER DATABASE {db} SET OFFLINE"),
    new("ALTER DATABASE {db} SET ONLINE"),
    new("BACKUP DATABASE {copy}"),
    new("BACKUP DATABASE {copy} TO '{name}' AS SINGLE FILE"),
    new("BACKUP DATABASE {copy} AS DIRECTORY"),
    new("CREATE USER {user} PASSWORD '{verifier}'"),
    new("CREATE USER {user} PASSWORD '{verifier}' ADMIN"),
    new("CREATE USER {user} WITH CERTIFICATE"),
    new("CREATE USER {user} PASSWORD 'fuzz-password'"),
    new("ALTER USER {user} PASSWORD '{verifier}'"),
    new("ALTER USER {user} PASSWORD 'SCRAM-SHA-256$4096:AAAA$AAAA:AAAA'"),
    new("ALTER USER {user} WITH CERTIFICATE"),
    new("ALTER USER {user} ADMIN"),
    new("ALTER USER {user} NOADMIN"),
    new("DROP USER IF EXISTS {user}"),
    new("DROP USER {user}"),
    new("GRANT READ ON DATABASE {db} TO {user}"),
    new("GRANT WRITE ON DATABASE main TO {user}"),
    new("GRANT OWNER ON ALL DATABASES TO {user}"),
    new("REVOKE ON DATABASE {db} FROM {user}"),
    new("REVOKE ON ALL DATABASES FROM {user}"),
    new("KILL SESSION {n}"),
    new("KILL SESSION ?1", "?1"),
    new("KILL {n}"),
    new("KILL @id", "@id"),
    new("CREATE USER {user} PASSWORD ?1", "?1"),
    new("ALTER USER {user} PASSWORD :v", ":v"),
    new("BACKUP DATABASE {copy} TO @name AS SINGLE FILE", "@name"),
    new("KILL SESSION 0"),
    new("KILL SESSION 0xffffffffffffffff"),
    new("SELECT * FROM zt_databases()"),
    new("SELECT name, admin, login FROM zt_users() ORDER BY name"),
    new("SELECT * FROM zt_grants() WHERE user = ?1", "?1"),
    new("SELECT id, user, database, statement, statement_ms FROM zt_sessions() WHERE running OR in_transaction ORDER BY id DESC LIMIT 20"),
    new("SELECT d.name, count(s.id) FROM zt_databases() d LEFT JOIN zt_sessions() s ON s.database = d.name GROUP BY d.name"),
    new("SELECT * FROM t WHERE id IN (SELECT id FROM zt_sessions())"),
    new("BEGIN; CREATE DATABASE fz3; COMMIT"),
    new("CREATE DATABASE"),
    new("CREATE USER u0 PASSWORD"),
    new("ALTER USER u0"),
    new("GRANT ADMIN ON DATABASE main TO u0"),
    new("GRANT READ ON main TO u0"),
    new("REVOKE READ ON DATABASE main FROM u0"),
    new("KILL SESSION 'x'"),
    new("BACKUP DATABASE main TO nightly"),
    new("SELECT * FROM zt_sessions(1)"),
  ];

  /// <summary>SHUTDOWN, whole and garbled, for a worker whose user is never an administrator.</summary>
  static readonly SqlText[] ShutdownTexts =
  [
    new("SHUTDOWN"),
    new("SHUTDOWN WITH TIMEOUT 0"),
    new("SHUTDOWN WITH TIMEOUT 0.5"),
    new("SHUTDOWN WITH TIMEOUT ?1", "?1"),
    new("SHUTDOWN WITH TIMEOUT"),
    new("SHUTDOWN WITH TIMEOUT -1"),
    new("SHUTDOWN WITH TIMEOUT 1e999"),
    new("SHUTDOWN NOW"),
  ];

  /// <summary>A verifier of the run's password: a user it sets logs in as before.</summary>
  static readonly string Verifier = ZoneTreeSqlClientAdmin.CreatePasswordVerifier(FuzzServer.Password);

  static readonly string[] Tokens =
  [
    "SELECT", "FROM", "WHERE", "(", ")", ",", "*", "1", "'a'", "?", "?1", "?2", ":x", "@y", "$z", "t", "s", "big", "dyn", "id",
    "a", "b", "v", "NULL", "AND", "OR", "NOT", "CASE", "WHEN", "THEN", "ELSE", "END", "IN", "LIKE", "||", "+", "-", "/", "%", "=",
    "<>", "ORDER BY", "GROUP BY", "LIMIT", "OFFSET", "UNION", "JOIN", "ON", "AS", "CAST", "INTEGER", "TEXT", "x'00'", "1e999",
    "-9223372036854775808", "9223372036854775808", ";", "--", "/*", "*/", "\"q\"", "[b]", "`c`", "WITH", "RECURSIVE", "VALUES",
    "INSERT", "INTO", "DELETE", "UPDATE", "SET", "COLLATE", "NOCASE", "ESCAPE", "BETWEEN", "EXISTS", "ALL", "DISTINCT", "OVER",
    "PARTITION BY", "ROWS", "FILTER", "count(", "sum(", "abs(", "length(", "json_extract(", "BEGIN", "COMMIT", "ROLLBACK",
    "SAVEPOINT", "RELEASE", "PRAGMA", "EXPLAIN", "CREATE", "TABLE", "INDEX", "DROP", "IF", "TEMP", "PRIMARY KEY", "0.5", "''",
    "'é€'", "x'", "?999", "\u0000", "\t", "\n", "DATABASE", "DATABASES", "USER", "GRANT", "REVOKE", "KILL", "SESSION", "BACKUP",
    "PASSWORD", "CERTIFICATE", "ADMIN", "NOADMIN", "READ", "WRITE", "OWNER", "TIMEOUT", "zt_sessions()", "zt_users()",
    "zt_databases()", "zt_grants()",
  ];

  readonly int worker = worker;
  readonly int maxNesting = maxNesting;
  readonly string[] tokens = shutdown ? [.. Tokens, "SHUTDOWN"] : Tokens;

  /// <summary>
  /// One of the texts, with the worker's table, a column name, and an administration statement's database, user
  /// and backup filled in.
  /// </summary>
  public SqlText Pick(Rng rng)
  {
    // An eighth of the texts administer, and a sixty-fourth shut down where the worker sends that.
    var which = rng.Next(64);
    var text = rng.Pick(which == 0 && shutdown ? ShutdownTexts : which < 8 ? AdministrationTexts : Texts);
    if (!text.Sql.Contains('{'))
      return text;
    var sql = new StringBuilder(text.Sql).Replace("{w}", worker.ToString()).Replace("{n}", rng.Next(40).ToString())
        .Replace("{db}", Quoted(rng.Pick(Requests.Databases))).Replace("{copy}", Quoted(rng.Pick(Requests.Copies)))
        .Replace("{name}", rng.Pick(Requests.Databases).Replace("'", "''")).Replace("{user}", Quoted(rng.Pick(Requests.Users)))
        .Replace("{verifier}", Verifier);
    return text with { Sql = sql.ToString() };
  }

  /// <summary>A name as a quoted identifier, whatever it holds.</summary>
  static string Quoted(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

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
            sb.Append(rng.Pick(tokens)).Append(rng.OneIn(8) ? "" : " ");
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
          sb.Insert(at, rng.Pick(tokens));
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
