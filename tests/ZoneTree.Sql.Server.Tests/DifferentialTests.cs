namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// The same statements run embedded, on a database of their own, and through the server: the rows, their types,
/// the changes and the errors must be the same.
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
      long expectedChanges = 0;
      try
      {
        using var statement = embedded.Prepare(sql);
        expected = Rows(statement);
        expectedChanges = embedded.Changes;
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
      if (expected != null)
      {
        Assert.That(actual, Is.EqualTo(expected), sql);
        Assert.That(Session.Changes, Is.EqualTo(expectedChanges), sql);
      }
    }
  }
}
