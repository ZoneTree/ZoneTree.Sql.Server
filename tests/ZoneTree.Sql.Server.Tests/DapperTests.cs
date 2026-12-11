using System.Data;
using Dapper;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>Dapper over the ADO.NET provider: queries, parameters of every type, multi-mapping, QueryMultiple, transactions.</summary>
public sealed class DapperTests : AdoNetTestBase
{
  public enum Color
  {
    Red = 1,
    Green = 2,
  }

  public sealed class Everything
  {
    public long Id { get; set; }
    public int I32 { get; set; }
    public short I16 { get; set; }
    public byte U8 { get; set; }
    public bool Flag { get; set; }
    public double Real { get; set; }
    public float Single { get; set; }
    public decimal Money { get; set; }
    public string Text { get; set; }
    public char Letter { get; set; }
    public byte[] Bytes { get; set; }
    public Guid Uuid { get; set; }
    public DateTime Stamp { get; set; }
    public DateOnly Day { get; set; }
    public TimeOnly Time { get; set; }
    public Color Color { get; set; }
    public long? Missing { get; set; }
    public string Json { get; set; }
  }

  public sealed class Customer
  {
    public long Id { get; set; }
    public string Name { get; set; }
  }

  public sealed class Order
  {
    public long Id { get; set; }
    public decimal Total { get; set; }
    public Customer Customer { get; set; }
  }

  [Test]
  public async Task ParametersOfEveryTypeRoundTrip()
  {
    await using var c = Open();
    await c.ExecuteAsync("""
        CREATE TABLE everything (
          id INTEGER PRIMARY KEY, i32 INTEGER, i16 INTEGER, u8 INTEGER, flag BOOLEAN, real REAL, single REAL, money DECIMAL(18, 4),
          text TEXT, letter TEXT, bytes BLOB, uuid UUID, stamp TIMESTAMP, day DATE, time TIME, color INTEGER, missing INTEGER, json JSON)
        """);
    var row = new Everything
    {
      I32 = -123456,
      I16 = 12345,
      U8 = 200,
      Flag = true,
      Real = Math.PI,
      Single = 1.5f,
      Money = 1234.5678m,
      Text = "héllo, wörld ✓",
      Letter = 'z',
      Bytes = [0, 1, 2, 254, 255],
      Uuid = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"),
      Stamp = new DateTime(2026, 12, 11, 13, 14, 15).AddTicks(1234567),
      Day = new DateOnly(2026, 12, 11),
      Time = new TimeOnly(23, 59, 58, 999),
      Color = Color.Green,
      Missing = null,
      Json = """{"a":[1,2,3]}""",
    };
    const string Insert = """
        INSERT INTO everything (i32, i16, u8, flag, real, single, money, text, letter, bytes, uuid, stamp, day, time, color, missing, json)
        VALUES (@I32, @I16, @U8, @Flag, @Real, @Single, @Money, @Text, @Letter, @Bytes, @Uuid, @Stamp, @Day, @Time, @Color, @Missing, @Json)
        """;
    Assert.That(await c.ExecuteAsync(Insert, row), Is.EqualTo(1));
    Assert.That(c.Execute(Insert, row), Is.EqualTo(1));
    var read = (await c.QueryAsync<Everything>("SELECT * FROM everything ORDER BY id")).ToList();
    Assert.That(read, Has.Count.EqualTo(2));
    foreach (var r in read)
    {
      Assert.That((r.I32, r.I16, r.U8, r.Flag, r.Real, r.Single, r.Money), Is.EqualTo((row.I32, row.I16, row.U8, row.Flag, row.Real, row.Single, row.Money)));
      Assert.That((r.Text, r.Letter, r.Uuid, r.Stamp, r.Day, r.Time, r.Color, r.Missing, r.Json),
          Is.EqualTo((row.Text, row.Letter, row.Uuid, row.Stamp, row.Day, row.Time, row.Color, row.Missing, row.Json)));
      Assert.That(r.Bytes, Is.EqualTo(row.Bytes));
    }

    // Parameters in WHERE clauses, and the types Dapper reads them as.
    Assert.That(c.QuerySingle<long>("SELECT count(*) FROM everything WHERE uuid = @Uuid AND day = @Day AND time = @Time AND stamp = @Stamp", row), Is.EqualTo(2));
    Assert.That(c.QuerySingle<Guid>("SELECT uuid FROM everything WHERE id = 1"), Is.EqualTo(row.Uuid));
    Assert.That(c.QuerySingle<DateTime>("SELECT stamp FROM everything WHERE id = 1"), Is.EqualTo(row.Stamp));
    Assert.That(c.QuerySingle<DateOnly>("SELECT day FROM everything WHERE id = 1"), Is.EqualTo(row.Day));
    Assert.That(c.QuerySingle<TimeOnly>("SELECT time FROM everything WHERE id = 1"), Is.EqualTo(row.Time));
    Assert.That(c.QuerySingle<decimal>("SELECT money FROM everything WHERE id = 1"), Is.EqualTo(row.Money));
    Assert.That(c.QuerySingle<int?>("SELECT missing FROM everything WHERE id = 1"), Is.Null);
    Assert.That(c.QuerySingle<Color>("SELECT color FROM everything WHERE id = 1"), Is.EqualTo(Color.Green));
    Assert.That(c.Query<long>("SELECT id FROM everything WHERE id IN @ids ORDER BY id", new { ids = new[] { 1L, 2L, 3L } }), Is.EqualTo(new[] { 1L, 2L }));
    var p = new DynamicParameters();
    p.Add("x", 41, DbType.Int32);
    p.Add("when", new DateTime(2026, 1, 2, 3, 4, 5), DbType.Date);
    Assert.That(c.QuerySingle<(long, DateOnly)>("SELECT @x + 1, @when", p), Is.EqualTo((42L, new DateOnly(2026, 1, 2))));
  }

  [Test]
  public void MultiMappingAndQueryMultiple()
  {
    using var c = Open();
    c.Execute("""
        CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
        CREATE TABLE orders (id INTEGER PRIMARY KEY, customer INTEGER NOT NULL REFERENCES customers (id), total DECIMAL(10, 2) NOT NULL);
        INSERT INTO customers VALUES (1, 'ada'), (2, 'grace');
        INSERT INTO orders VALUES (10, 1, 9.5), (11, 2, 20), (12, 1, 1.25)
        """);
    var orders = c.Query<Order, Customer, Order>(
        "SELECT o.id, o.total, c.id, c.name FROM orders o JOIN customers c ON c.id = o.customer ORDER BY o.id",
        (order, customer) =>
        {
          order.Customer = customer;
          return order;
        },
        splitOn: "id").ToList();
    Assert.That(orders.Select(o => $"{o.Id}:{o.Total}:{o.Customer.Name}"), Is.EqualTo(new[] { "10:9.50:ada", "11:20.00:grace", "12:1.25:ada" }));

    using (var grid = c.QueryMultiple("SELECT * FROM customers ORDER BY id; SELECT count(*) FROM orders WHERE customer = @c; SELECT total FROM orders ORDER BY id", new { c = 1 }))
    {
      Assert.That(grid.Read<Customer>().Select(x => x.Name), Is.EqualTo(new[] { "ada", "grace" }));
      Assert.That(grid.ReadSingle<long>(), Is.EqualTo(2));
      Assert.That(grid.Read<decimal>(), Is.EqualTo(new[] { 9.5m, 20m, 1.25m }));
    }
  }

  [Test]
  public async Task QueryMultipleAsyncAndUnbufferedQueries()
  {
    await using var c = Open("Fetch Size=2048");
    await using (var grid = await c.QueryMultipleAsync("SELECT value FROM generate_series(1, 3000); SELECT 'two'"))
    {
      Assert.That((await grid.ReadAsync<long>()).Sum(), Is.EqualTo(3000L * 3001 / 2));
      Assert.That(await grid.ReadSingleAsync<string>(), Is.EqualTo("two"));
    }
    // An unbuffered query streams; another query of the same SQL runs while its cursor is open, as embedded. (The
    // outer result outgrows what the stream sends ahead, so its cursor is open on the server.)
    const string Sql = "SELECT value FROM generate_series(1, @n)";
    long outer = 0;
    var inner = 0;
    foreach (var v in c.Query<long>(Sql, new { n = 300_000 }, buffered: false))
    {
      outer += v;
      if (v % 100_000 == 0)
        inner += c.Query<long>(Sql, new { n = 1500 }).Count();
    }
    Assert.That(outer, Is.EqualTo(300_000L * 300_001 / 2));
    Assert.That(inner, Is.EqualTo(3 * 1500));
    var asyncSum = 0L;
    await foreach (var v in c.QueryUnbufferedAsync<long>(Sql, new { n = 2500 }))
      asyncSum += v;
    Assert.That(asyncSum, Is.EqualTo(2500L * 2501 / 2));
  }

  [Test]
  public async Task Transactions()
  {
    await using var c = Open();
    c.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
    using (var tx = c.BeginTransaction())
    {
      c.Execute("INSERT INTO t (v) VALUES (@v)", new[] { new { v = "a" }, new { v = "b" } }, tx);
      Assert.That(c.QuerySingle<long>("SELECT count(*) FROM t", transaction: tx), Is.EqualTo(2));
      tx.Rollback();
    }
    Assert.That(c.QuerySingle<long>("SELECT count(*) FROM t"), Is.EqualTo(0));
    await using (var tx = await c.BeginTransactionAsync())
    {
      await c.ExecuteAsync("INSERT INTO t (v) VALUES (@v)", new[] { new { v = "c" }, new { v = "d" }, new { v = "e" } }, tx);
      await tx.CommitAsync();
    }
    Assert.That(await c.QuerySingleAsync<long>("SELECT count(*) FROM t"), Is.EqualTo(3));
    // A failure inside a transaction leaves it open, to roll back.
    using (var tx = c.BeginTransaction())
    {
      c.Execute("INSERT INTO t (v) VALUES ('f')", transaction: tx);
      Assert.Throws<ZoneTreeSqlException>(() => c.Execute("INSERT INTO t (v) VALUES (NULL)", transaction: tx));
      Assert.That(c.NativeSession.InTransaction, Is.True);
    }
    Assert.That(await c.QuerySingleAsync<long>("SELECT count(*) FROM t"), Is.EqualTo(3));
  }
}
