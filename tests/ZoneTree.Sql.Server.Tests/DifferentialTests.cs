namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// The same statements run embedded, on a database of their own, and through the server: the rows, their types,
/// the errors and what each statement leaves in the session (changes, last rowid, transaction) must be the same,
/// after a failed statement as after one that succeeded.
/// </summary>
public sealed class DifferentialTests : ServerTestBase
{
  const string Schema = """
      CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL, country TEXT, joined DATE NOT NULL);
      CREATE TABLE orders (id INTEGER PRIMARY KEY, customer INTEGER NOT NULL REFERENCES customers (id),
        total DECIMAL(12, 2) NOT NULL, placed TIMESTAMP NOT NULL, paid BOOLEAN NOT NULL, note TEXT, tags JSON);
      CREATE INDEX orders_customer ON orders (customer, placed DESC);
      """;

  static readonly string[] Statements =
  [
    "INSERT INTO customers (name, country, joined) SELECT 'customer ' || value, CASE value % 3 WHEN 0 THEN 'TR' WHEN 1 THEN 'DE' ELSE NULL END, date('2026-01-01', '+' || value || ' days') FROM generate_series(1, 300)",
    "INSERT INTO orders (customer, total, placed, paid, note, tags) SELECT value % 300 + 1, (value * 7 % 1000) / 4.0, datetime('2026-02-01', '+' || value || ' minutes'), value % 2 = 0, CASE WHEN value % 5 = 0 THEN NULL ELSE 'note ' || value END, json_array(value % 4, 'x') FROM generate_series(1, 5000)",
    "UPDATE orders SET paid = TRUE WHERE total > 200 AND NOT paid",
    "DELETE FROM orders WHERE id % 97 = 0",
    "SELECT count(*), sum(total), avg(total), min(placed), max(placed) FROM orders",
    "SELECT country, count(*) AS n, sum(o.total) FROM customers c JOIN orders o ON o.customer = c.id GROUP BY country ORDER BY country NULLS FIRST",
    "SELECT c.name, o.total, row_number() OVER (PARTITION BY c.id ORDER BY o.total DESC, o.id) AS rank FROM customers c JOIN orders o ON o.customer = c.id WHERE c.id <= 20 ORDER BY c.id, rank",
    "SELECT id, typeof(total), typeof(placed), typeof(paid), typeof(tags), note IS NULL FROM orders WHERE id BETWEEN 10 AND 30 ORDER BY id",
    "SELECT tags ->> '$[0]', json_extract(tags, '$[1]') FROM orders WHERE id < 8 ORDER BY id",
    "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 50) SELECT sum(n), group_concat(n, '-') FROM r",
    "SELECT strftime('%Y-%m', placed) AS month, count(*) FROM orders GROUP BY month ORDER BY month",
    "SELECT name FROM customers WHERE name LIKE 'customer 1%' ORDER BY id LIMIT 7 OFFSET 3",
    "SELECT CAST(total AS INTEGER), CAST(id AS TEXT), CAST('2026-03-04' AS DATE) FROM orders ORDER BY id LIMIT 5",
    "SELECT * FROM orders ORDER BY id",
    "SELECT 1 / 0, 7 % 0, NULL + 1, 'a' || NULL, abs(-3), round(2.5), upper('ç'), length('héllo')",
    "SELECT nonexistent FROM orders",
    "INSERT INTO orders (customer, total, placed, paid) VALUES (100000, 1, '2026-01-01 00:00:00', FALSE)",
    "SELECT 9223372036854775807 + 1",
    "SELECT count(*) FROM orders WHERE note IS NULL",
    // FAIL keeps the rows before the conflict: changes() and the last rowid report them.
    "INSERT OR FAIL INTO customers (id, name, joined) VALUES (1001, 'kept', '2026-01-01'), (1002, 'kept', '2026-01-02'), (1, 'duplicate', '2026-01-03'), (1003, 'lost', '2026-01-04')",
    "SELECT count(*) FROM customers WHERE id > 1000",
    // A runtime error in a write.
    "UPDATE orders SET customer = customer + 9223372036854775807 WHERE id < 5",
    // A write that returns many rows and fails on a late one.
    "CREATE TABLE seq (id INTEGER PRIMARY KEY)",
    "INSERT INTO seq VALUES (190000)",
    "INSERT INTO seq SELECT value FROM generate_series(1, 200000) RETURNING id",
    "BEGIN",
    "DELETE FROM orders WHERE id < 20",
    "INSERT INTO orders (customer, total, placed, paid) VALUES (100000, 1, '2026-01-01 00:00:00', FALSE)",
    // A read that fails far into its rows, after the first batch: the error comes through the cursor stream.
    "SELECT CASE WHEN value = 190000 THEN 9223372036854775807 + value ELSE value END FROM generate_series(1, 200000)",
    "SELECT count(*) FROM orders",
    "COMMIT",
  ];

  [Test]
  public async Task RemoteResultsAreEmbeddedResults()
  {
    using var embeddedDatabase = ZoneTreeSqlDatabase.OpenInMemory();
    using var embedded = embeddedDatabase.OpenSession();
    embedded.Execute(Schema);
    await Session.ExecuteAsync(Schema);

    foreach (var sql in Statements)
    {
      List<object[]> expected = null;
      string expectedError = null;
      try
      {
        using var statement = embedded.Prepare(sql);
        expected = Rows(statement);
      }
      catch (ZoneTreeSqlException e)
      {
        expectedError = $"{e.Code} {e.Constraint}: {e.Message}";
      }

      List<object[]> actual = null;
      string actualError = null;
      try
      {
        actual = await Rows(Session.Prepare(sql));
      }
      catch (ZoneTreeSqlException e)
      {
        actualError = $"{e.Code} {e.Constraint}: {e.Message}";
      }

      Assert.That(actualError, Is.EqualTo(expectedError), sql);
      Assert.That(actual, Is.EqualTo(expected), sql);
      AssertSameState(embedded, sql);
    }
  }

  /// <summary>A failed statement run to its end, and a failed atomic batch, leave the session as embedded.</summary>
  [Test]
  public async Task FailedExecutionsLeaveTheSessionAsEmbedded()
  {
    using var embeddedDatabase = ZoneTreeSqlDatabase.OpenInMemory();
    using var embedded = embeddedDatabase.OpenSession();
    const string schema = "CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER NOT NULL); INSERT INTO t (v) SELECT value FROM generate_series(1, 10)";
    embedded.Execute(schema);
    await Session.ExecuteAsync(schema);

    // Without rows to read: the statement runs to its end (ADO.NET's ExecuteNonQuery, the native ExecuteAsync).
    const string update = "UPDATE t SET v = v + 1 WHERE id < 6";
    const string conflict = "INSERT INTO t VALUES (1, 0)";
    embedded.Execute(update);
    await Session.ExecuteAsync(update);
    AssertSameState(embedded, update);
    var expected = Assert.Throws<ZoneTreeSqlException>(() => embedded.Execute(conflict));
    var actual = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync(conflict));
    Assert.That(actual.Code, Is.EqualTo(expected.Code));
    AssertSameState(embedded, conflict);

    // An atomic batch whose last statement fails: nothing stays.
    embedded.Execute(update);
    await Session.ExecuteAsync(update);
    expected = Assert.Throws<ZoneTreeSqlException>(() => embedded.Execute(tx =>
    {
      tx.Execute("UPDATE t SET v = v + 1 WHERE id < 4");
      tx.Execute("INSERT INTO t VALUES (2, 0)");
    }));
    var batch = Session.CreateBatch();
    batch.Atomic = true;
    batch.Add("UPDATE t SET v = v + 1 WHERE id < 4");
    batch.Add("INSERT INTO t VALUES (2, 0)");
    actual = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await batch.ExecuteAsync());
    Assert.That(actual.Code, Is.EqualTo(expected.Code));
    AssertSameState(embedded, "the atomic batch");
    Assert.That(await Query("SELECT sum(v) FROM t"), Is.EqualTo(Rows(embedded.Prepare("SELECT sum(v) FROM t"))));
  }

  void AssertSameState(ZoneTreeSqlSession embedded, string sql) =>
      Assert.That((Session.Changes, Session.LastInsertRowid, Session.InTransaction),
          Is.EqualTo((embedded.Changes, embedded.LastInsertRowid, embedded.InTransaction)), sql);
}
