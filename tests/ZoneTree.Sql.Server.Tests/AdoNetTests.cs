using System.Data;
using System.Data.Common;
using Dapper;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>A server, and ADO.NET connections to it; the pools are cleared after each test.</summary>
public abstract class AdoNetTestBase : ServerTestBase
{
  protected string ConnectionString => $"Server=127.0.0.1;Port={Port};Database=main";

  protected ZoneTreeSqlClientConnection Open(string keys = null)
  {
    var c = new ZoneTreeSqlClientConnection(keys == null ? ConnectionString : ConnectionString + ";" + keys);
    c.Open();
    return c;
  }

  [TearDown]
  public void ClearPools() => ZoneTreeSqlClientConnection.ClearAllPools();
}

/// <summary>ZoneTree.Sql's ADO.NET tests (tests/ZoneTree.Sql.UnitTests/Data/AdoNetTests.cs), through the server.</summary>
public sealed class AdoNetTests : AdoNetTestBase
{
  sealed class User
  {
    public long Id { get; set; }
    public string Name { get; set; }
    public double Score { get; set; }
    public bool Active { get; set; }
  }

  [Test]
  public void ASyntaxErrorIsADbExceptionWithItsPosition()
  {
    using var c = Open();
    using var command = c.CreateCommand();
    command.CommandText = "SELECT 1;\nSELEC 2";
    var e = Assert.Throws<SqlSyntaxException>(() => command.ExecuteNonQuery());
    Assert.That(e, Is.InstanceOf<DbException>());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Error));
    Assert.That(e.IsTransient, Is.False);
    Assert.That((e.Line, e.Column), Is.EqualTo((2, 1)));
    Assert.That(() => c.Query<long>("SELECT FROM"), Throws.InstanceOf<ZoneTreeSqlException>());
    Assert.That(c.ExecuteScalar<long>("SELECT 3"), Is.EqualTo(3), "the session goes on");
  }

  [Test]
  public void ACommitThatADeferredKeyFailsLeavesTheTransactionToFixOrRollBack()
  {
    using var c = Open();
    c.Execute("CREATE TABLE parent (id INTEGER PRIMARY KEY)");
    c.Execute("CREATE TABLE child (id INTEGER PRIMARY KEY, p INTEGER REFERENCES parent (id) DEFERRABLE INITIALLY DEFERRED)");

    // Fixed and committed again.
    var tx = c.BeginTransaction();
    c.Execute("INSERT INTO child VALUES (1, 7)", transaction: tx);
    var e = Assert.Throws<ZoneTreeSqlException>(tx.Commit);
    Assert.That(e.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(tx.Connection, Is.SameAs(c));
    c.Execute("INSERT INTO parent VALUES (7)", transaction: tx);
    tx.Commit();
    Assert.That(tx.Connection, Is.Null);
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM child"), Is.EqualTo(1));

    // Disposed after the failed commit: rolled back, and the connection takes a new transaction.
    using (var failed = c.BeginTransaction())
    {
      c.Execute("INSERT INTO child VALUES (2, 8)", transaction: failed);
      Assert.Throws<ZoneTreeSqlException>(failed.Commit);
    }
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM child"), Is.EqualTo(1));
    using var next = c.BeginTransaction();
    next.Commit();
  }

  [Test]
  public void CommandsAndParameters()
  {
    using var c = Open();
    using var create = c.CreateCommand();
    create.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, v REAL)";
    Assert.That(create.ExecuteNonQuery(), Is.EqualTo(-1));

    using var insert = c.CreateCommand();
    insert.CommandText = "INSERT INTO t (name, v) VALUES (@name, $v)";
    insert.Parameters.AddWithValue("@name", "ada");
    insert.Parameters.AddWithValue("v", 1.5);
    Assert.That(insert.ExecuteNonQuery(), Is.EqualTo(1));
    insert.Parameters["@name"].Value = "grace";
    insert.Parameters["v"].Value = 2.5;
    Assert.That(insert.ExecuteNonQuery(), Is.EqualTo(1));

    using var positional = c.CreateCommand();
    positional.CommandText = "SELECT name FROM t WHERE id = ?";
    positional.Parameters.Add(new ZoneTreeSqlClientParameter { Value = 2L });
    Assert.That(positional.ExecuteScalar(), Is.EqualTo("grace"));

    using var count = new ZoneTreeSqlClientCommand("SELECT count(*) FROM t", c);
    Assert.That(count.ExecuteScalar(), Is.EqualTo(2L));
    Assert.That(new ZoneTreeSqlClientCommand("SELECT v FROM t WHERE id = 3", c).ExecuteScalar(), Is.Null, "no row");
    Assert.That(new ZoneTreeSqlClientCommand("SELECT NULL", c).ExecuteScalar(), Is.EqualTo(DBNull.Value));
  }

  [Test]
  public void ParametersBindAsTheEmbeddedCommandBindsThem()
  {
    using var embedded = new ZoneTreeSqlConnection("Data Source=:memory:");
    embedded.Open();
    using var c = Open();
    var stamp = new DateTime(2026, 12, 11, 13, 14, 15);
    var cases = new (string Sql, (string Name, object Value, DbType? Type)[] Parameters)[]
    {
      // Positional parameters bind each statement of the text from 1; named ones by name, in every statement.
      ("SELECT ?1, ?2, :a; SELECT ?, @a", [(null, 1L, null), ("a", "named", null), (null, 2L, null)]),
      // A later parameter of the same name wins; one the text does not have is ignored; unbound ones are NULL.
      ("SELECT @a, ?3, $b", [("@a", 1, null), ("a", 2, null), ("@nope", 3, null), ("B", "case", null)]),
      // DbType changes three bindings.
      ("SELECT typeof(?1), typeof(?2), typeof(?3), ?1, ?2, ?3, ?4",
          [(null, stamp, DbType.Date), (null, stamp, DbType.Time), (null, "0f8fad5b-d9cb-469f-a165-70867728950e", DbType.Guid), (null, stamp, DbType.DateTime)]),
      // Every .NET type the embedded provider takes.
      ("SELECT ?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19, ?20, ?21, ?22, ?23",
          [(null, 1L, null), (null, 2, null), (null, (short)3, null), (null, (byte)4, null), (null, (sbyte)-5, null), (null, (ushort)6, null),
           (null, 7u, null), (null, ulong.MaxValue, null), (null, true, null), (null, 1.25, null), (null, 2.5f, null), (null, 3.75m, null),
           (null, "text ✓", null), (null, 'c', null), (null, new byte[] { 1, 2 }, null), (null, new ReadOnlyMemory<byte>([3, 4, 5], 1, 2), null),
           (null, Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), null), (null, new DateOnly(2026, 12, 11), null), (null, new TimeOnly(1, 2, 3), null),
           (null, TimeSpan.FromMinutes(90), null), (null, new DateTimeOffset(stamp, TimeSpan.FromHours(3)), null), (null, DayOfWeek.Friday, null), (null, DBNull.Value, null)]),
    };
    foreach (var (sql, parameters) in cases)
    {
      using var expectedCommand = new ZoneTreeSqlCommand(sql, embedded);
      using var actualCommand = new ZoneTreeSqlClientCommand(sql, c);
      foreach (var (name, value, type) in parameters)
      {
        var e = new ZoneTreeSqlParameter(name, value);
        var a = new ZoneTreeSqlClientParameter(name, value);
        if (type is { } t)
        {
          e.DbType = t;
          a.DbType = t;
        }
        Assert.That(a.DbType, Is.EqualTo(e.DbType));
        expectedCommand.Parameters.Add(e);
        actualCommand.Parameters.Add(a);
      }
      Assert.That(Results(actualCommand.ExecuteReader()), Is.EqualTo(Results(expectedCommand.ExecuteReader())), sql);
    }
  }

  /// <summary>Every result set's rows, each value with its type; the reader is closed.</summary>
  static List<string> Results(DbDataReader reader)
  {
    using (reader)
    {
      var rows = new List<string>();
      do
      {
        while (reader.Read())
        {
          var values = new object[reader.FieldCount];
          reader.GetValues(values);
          rows.Add(string.Join(" | ", values.Select(v => v is byte[] b ? Convert.ToHexString(b) : $"{v} ({v.GetType().Name})")));
        }
        rows.Add("--");
      }
      while (reader.NextResult());
      return rows;
    }
  }

  [Test]
  public void ReaderWithTypesAndResultSets()
  {
    using var c = Open();
    using var cmd = c.CreateCommand();
    cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, v REAL, d DATE, g UUID, b BLOB, f BOOLEAN);" +
        "INSERT INTO t VALUES (1, 'a', 0.5, '2026-11-30', '0f8fad5b-d9cb-469f-a165-70867728950e', X'0102', TRUE);" +
        "SELECT id, name, v, d, g, b, f FROM t; SELECT 42 AS answer";
    using var r = cmd.ExecuteReader();
    Assert.That(r.HasRows, Is.True);
    Assert.That(r.FieldCount, Is.EqualTo(7));
    Assert.That(r.RecordsAffected, Is.EqualTo(1));
    Assert.That(r.Read(), Is.True);
    Assert.That(r.GetInt64(0), Is.EqualTo(1));
    Assert.That(r.GetString(1), Is.EqualTo("a"));
    Assert.That(r.GetDouble(2), Is.EqualTo(0.5));
    Assert.That(r.GetFieldValue<DateOnly>(3), Is.EqualTo(new DateOnly(2026, 11, 30)));
    Assert.That(r.GetGuid(4), Is.EqualTo(Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e")));
    Assert.That(r.GetFieldValue<byte[]>(5), Is.EqualTo(new byte[] { 1, 2 }));
    Assert.That(r.GetBoolean(6), Is.True);
    Assert.That(r.GetFieldType(0), Is.EqualTo(typeof(long)));
    Assert.That(r.GetName(1), Is.EqualTo("name"));
    Assert.That(r.GetOrdinal("NAME"), Is.EqualTo(1));
    Assert.That(r.Read(), Is.False);
    Assert.That(r.NextResult(), Is.True);
    Assert.That(r.Read(), Is.True);
    Assert.That(r["answer"], Is.EqualTo(42L));
    Assert.That(r.NextResult(), Is.False);
    Assert.That(r.FieldCount, Is.Zero);
  }

  [Test]
  public void ReaderValuesAreTheEmbeddedReadersValues()
  {
    const string Schema = """
        CREATE TABLE t (i INTEGER, r REAL, s TEXT, b BLOB, f BOOLEAN, d DECIMAL(20, 4), day DATE, tod TIME, ts TIMESTAMP, u UUID, j JSON);
        INSERT INTO t VALUES (42, 2.5, '2026-12-11 10:20:30', X'00FF10', TRUE, 12.3456, '2026-12-11', '23:59:58', '2026-12-11 13:14:15.1234567',
          '0f8fad5b-d9cb-469f-a165-70867728950e', '{"a":1}');
        INSERT INTO t VALUES (NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL);
        INSERT INTO t VALUES (-7, -0.25, '0f8fad5b-d9cb-469f-a165-70867728950e', X'0f8fad5bd9cb469fa16570867728950e', FALSE, -1, '1999-01-02', '00:00:01', '1970-01-01', NULL, '[1]')
        """;
    const string Query = "SELECT i, r, s, b, f, d, day, tod, ts, u, j, 'x' || i AS e FROM t ORDER BY rowid";
    using var embedded = new ZoneTreeSqlConnection("Data Source=:memory:");
    embedded.Open();
    embedded.Execute(Schema);
    using var c = Open();
    c.Execute(Schema);

    using var expectedCommand = new ZoneTreeSqlCommand(Query, embedded);
    using var expected = expectedCommand.ExecuteReader();
    using var actualCommand = new ZoneTreeSqlClientCommand(Query, c);
    using var actual = actualCommand.ExecuteReader();
    Assert.That(actual.FieldCount, Is.EqualTo(expected.FieldCount));
    for (var i = 0; i < expected.FieldCount; ++i)
    {
      Assert.That(actual.GetName(i), Is.EqualTo(expected.GetName(i)));
      Assert.That(actual.GetFieldType(i), Is.EqualTo(expected.GetFieldType(i)), expected.GetName(i));
      Assert.That(actual.GetDataTypeName(i), Is.EqualTo(expected.GetDataTypeName(i)), expected.GetName(i));
    }
    var rows = 0;
    while (expected.Read())
    {
      Assert.That(actual.Read(), Is.True);
      ++rows;
      for (var i = 0; i < expected.FieldCount; ++i)
      {
        var what = $"row {rows}, {expected.GetName(i)}";
        Assert.That(actual.IsDBNull(i), Is.EqualTo(expected.IsDBNull(i)), what);
        Assert.That(actual.GetValue(i), Is.EqualTo(expected.GetValue(i)), what);
        Assert.That(Try(() => actual.GetInt64(i)), Is.EqualTo(Try(() => expected.GetInt64(i))), what);
        Assert.That(Try(() => actual.GetInt32(i)), Is.EqualTo(Try(() => expected.GetInt32(i))), what);
        Assert.That(Try(() => actual.GetDouble(i)), Is.EqualTo(Try(() => expected.GetDouble(i))), what);
        Assert.That(Try(() => actual.GetDecimal(i)), Is.EqualTo(Try(() => expected.GetDecimal(i))), what);
        Assert.That(Try(() => actual.GetBoolean(i)), Is.EqualTo(Try(() => expected.GetBoolean(i))), what);
        Assert.That(Try(() => actual.GetString(i)), Is.EqualTo(Try(() => expected.GetString(i))), what);
        Assert.That(Try(() => actual.GetGuid(i)), Is.EqualTo(Try(() => expected.GetGuid(i))), what);
        Assert.That(Try(() => actual.GetDateTime(i)), Is.EqualTo(Try(() => expected.GetDateTime(i))), what);
        Assert.That(Try(() => actual.GetChar(i)), Is.EqualTo(Try(() => expected.GetChar(i))), what);
        Assert.That(Try(() => actual.GetFieldValue<byte[]>(i)), Is.EqualTo(Try(() => expected.GetFieldValue<byte[]>(i))), what);
        Assert.That(Try(() => actual.GetFieldValue<ReadOnlyMemory<byte>>(i).ToArray()), Is.EqualTo(Try(() => expected.GetFieldValue<ReadOnlyMemory<byte>>(i).ToArray())), what);
        Assert.That(Try(() => actual.GetFieldValue<DateOnly>(i)), Is.EqualTo(Try(() => expected.GetFieldValue<DateOnly>(i))), what);
        Assert.That(Try(() => actual.GetFieldValue<TimeOnly>(i)), Is.EqualTo(Try(() => expected.GetFieldValue<TimeOnly>(i))), what);
        Assert.That(Try(() => actual.GetFieldValue<TimeSpan>(i)), Is.EqualTo(Try(() => expected.GetFieldValue<TimeSpan>(i))), what);
        Assert.That(Try(() => actual.GetFieldValue<DateTimeOffset>(i)), Is.EqualTo(Try(() => expected.GetFieldValue<DateTimeOffset>(i))), what);
        Assert.That(Try(() => actual.GetFieldValue<long?>(i)), Is.EqualTo(Try(() => expected.GetFieldValue<long?>(i))), what);
        Assert.That(Try(() => actual.GetFieldValue<string>(i)), Is.EqualTo(Try(() => expected.GetFieldValue<string>(i))), what);
        Assert.That(Try(() => actual.GetBytes(i, 0, null, 0, 0)), Is.EqualTo(Try(() => expected.GetBytes(i, 0, null, 0, 0))), what);
        Assert.That(Try(() => actual.GetChars(i, 0, null, 0, 0)), Is.EqualTo(Try(() => expected.GetChars(i, 0, null, 0, 0))), what);
        Assert.That(Try(() => ReadAll(actual.GetStream(i))), Is.EqualTo(Try(() => ReadAll(expected.GetStream(i)))), what);
        Assert.That(Try(() => actual.GetTextReader(i).ReadToEnd()), Is.EqualTo(Try(() => expected.GetTextReader(i).ReadToEnd())), what);
      }
    }
    Assert.That(actual.Read(), Is.False);
    Assert.That(rows, Is.EqualTo(3));
  }

  /// <summary>A value, or the type of the exception that reading it threw.</summary>
  static object Try<T>(Func<T> read)
  {
    try
    {
      return read();
    }
    catch (Exception e)
    {
      // ZoneTree.Sql's reader reads a NULL TEXT as a DateTime with a NullReferenceException; this one throws
      // ArgumentNullException.
      return e is NullReferenceException ? typeof(ArgumentNullException) : e.GetType();
    }
  }

  static byte[] ReadAll(Stream stream)
  {
    using var copy = new MemoryStream();
    stream.CopyTo(copy);
    return copy.ToArray();
  }

  [Test]
  public void PartsOfValues()
  {
    using var c = Open();
    using var command = new ZoneTreeSqlClientCommand("SELECT 'héllo wörld', X'000102030405'", c);
    using var r = command.ExecuteReader();
    Assert.That(r.Read(), Is.True);
    var chars = new char[5];
    Assert.That(r.GetChars(0, 6, chars, 0, 5), Is.EqualTo(5));
    Assert.That(new string(chars), Is.EqualTo("wörld"));
    var bytes = new byte[4];
    Assert.That(r.GetBytes(1, 2, bytes, 0, 4), Is.EqualTo(4));
    Assert.That(bytes, Is.EqualTo(new byte[] { 2, 3, 4, 5 }));
    Assert.That(r.GetBytes(1, 0, null, 0, 0), Is.EqualTo(6));
    Assert.That(r.GetFieldValue<ReadOnlyMemory<byte>>(0).ToArray(), Is.EqualTo("héllo wörld"u8.ToArray()));
  }

  [Test]
  public void GetSchemaTableDescribesTheColumns()
  {
    using var c = Open();
    c.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, name VARCHAR(20) NOT NULL)");
    using var command = new ZoneTreeSqlClientCommand("SELECT id, name, 1.5 AS x FROM t", c);
    using var r = command.ExecuteReader();
    var schema = r.GetSchemaTable();
    Assert.That(schema.Rows.Cast<DataRow>().Select(x => $"{x["ColumnName"]}|{x["ColumnOrdinal"]}|{x["DataType"]}|{x["DataTypeName"]}"),
        Is.EqualTo(new[] { "id|0|System.Int64|INTEGER", "name|1|System.String|VARCHAR(20)", "x|2|System.Double|REAL" }));
  }

  [Test]
  public void Transactions()
  {
    using var c = Open();
    c.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    using (var tx = c.BeginTransaction())
    {
      c.Execute("INSERT INTO t VALUES (1, 'a')", transaction: tx);
      tx.Rollback();
    }
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(0));
    using (var tx = c.BeginTransaction())
    {
      c.Execute("INSERT INTO t VALUES (1, 'a')", transaction: tx);
      c.Execute("INSERT INTO t VALUES (2, 'b')", transaction: tx);
      tx.Commit();
    }
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(2));
    using (var tx = c.BeginTransaction())
    {
      c.Execute("INSERT INTO t VALUES (3, 'c')", transaction: tx);
    }
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(2), "disposing rolls back");
    Assert.That(() => c.BeginTransaction().Equals(c.BeginTransaction()), Throws.InvalidOperationException, "one transaction at a time");
  }

  [Test]
  public void SavepointsAndIsolationLevels()
  {
    using var c = Open();
    c.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    using (var tx = c.BeginTransaction())
    {
      Assert.That(tx.IsolationLevel, Is.EqualTo(IsolationLevel.Serializable));
      c.Execute("INSERT INTO t VALUES (1)", transaction: tx);
      tx.Save("first \"one\"");
      c.Execute("INSERT INTO t VALUES (2)", transaction: tx);
      tx.Rollback("first \"one\"");
      tx.Release("first \"one\"");
      tx.Commit();
    }
    Assert.That(c.Query<long>("SELECT id FROM t"), Is.EqualTo(new[] { 1L }));

    // A snapshot transaction reads its snapshot; another connection's commit does not show in it.
    using var other = Open();
    using (var tx = c.BeginTransaction(IsolationLevel.Snapshot))
    {
      Assert.That(tx.IsolationLevel, Is.EqualTo(IsolationLevel.Snapshot));
      Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t", transaction: tx), Is.EqualTo(1));
      other.Execute("INSERT INTO t VALUES (3)");
      Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t", transaction: tx), Is.EqualTo(1));
      tx.Commit();
    }
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(2));
  }

  [Test]
  public void Dapper()
  {
    using var c = Open();
    c.Execute("CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL NOT NULL, active BOOLEAN NOT NULL)");
    c.Execute("INSERT INTO users (name, score, active) VALUES (@Name, @Score, @Active)",
        new[] { new User { Name = "ada", Score = 9.5, Active = true }, new User { Name = "linus", Score = 7, Active = false } });
    var users = c.Query<User>("SELECT id, name, score, active FROM users ORDER BY id").ToList();
    Assert.That(users, Has.Count.EqualTo(2));
    Assert.That(users[0].Name, Is.EqualTo("ada"));
    Assert.That(users[1].Score, Is.EqualTo(7));
    Assert.That(users[1].Active, Is.False);
    var one = c.QuerySingle<User>("SELECT * FROM users WHERE id = @id", new { id = 2L });
    Assert.That(one.Name, Is.EqualTo("linus"));
    var names = c.Query<string>("SELECT name FROM users WHERE score > @min", new { min = 8 }).ToList();
    Assert.That(names, Is.EqualTo(new[] { "ada" }));
    Assert.That(c.Execute("UPDATE users SET score = score + 1"), Is.EqualTo(2));
  }

  [Test]
  public async Task CloseConnectionClosesTheConnectionWithTheReader()
  {
    var c = Open();
    var command = new ZoneTreeSqlClientCommand("SELECT 1; SELECT 2", c);
    await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.CloseConnection))
      Assert.That(await reader.ReadAsync(), Is.True);
    Assert.That(c.State, Is.EqualTo(ConnectionState.Closed));
    // A failing start closes it too.
    await c.OpenAsync();
    command.CommandText = "SELECT nope";
    Assert.ThrowsAsync<ZoneTreeSqlException>(() => command.ExecuteReaderAsync(CommandBehavior.CloseConnection));
    Assert.That(c.State, Is.EqualTo(ConnectionState.Closed));
  }

  [Test]
  public void EmptyTextHasNoResults()
  {
    using var embedded = new ZoneTreeSqlConnection("Data Source=:memory:");
    embedded.Open();
    using var c = Open();
    foreach (var sql in new[] { "", "  ", ";", "-- nothing" })
    {
      using var expected = embedded.CreateCommand();
      expected.CommandText = sql;
      using var actual = c.CreateCommand();
      actual.CommandText = sql;
      Assert.That(Try(actual.ExecuteNonQuery), Is.EqualTo(Try(expected.ExecuteNonQuery)), $"'{sql}'");
      Assert.That(Try(actual.ExecuteScalar), Is.EqualTo(Try(expected.ExecuteScalar)), $"'{sql}'");
    }
  }
}

/// <summary>ZoneTree.Sql's batch and data source test, through the server.</summary>
public sealed class AdoNetBatchTests : AdoNetTestBase
{
  [Test]
  public void BatchAndDataSource()
  {
    var source = ZoneTreeSqlClientFactory.Instance.CreateDataSource(ConnectionString);
    using var c = (ZoneTreeSqlClientConnection)source.OpenConnection();
    using var batch = c.CreateBatch();
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)" });
    var insert = new ZoneTreeSqlClientBatchCommand { CommandText = "INSERT INTO t (v) VALUES (?), (?)" };
    insert.Parameters.Add(new ZoneTreeSqlClientParameter { Value = "a" });
    insert.Parameters.Add(new ZoneTreeSqlClientParameter { Value = "b" });
    batch.BatchCommands.Add(insert);
    var named = new ZoneTreeSqlClientBatchCommand { CommandText = "INSERT INTO t (v) VALUES (@v)" };
    named.Parameters.AddWithValue("@v", "c");
    batch.BatchCommands.Add(named);
    Assert.That(batch.ExecuteNonQuery(), Is.EqualTo(3));
    Assert.That(insert.RecordsAffected, Is.EqualTo(2));
    Assert.That(batch.BatchCommands[0].RecordsAffected, Is.EqualTo(-1));

    using var reads = c.CreateBatch();
    var one = new ZoneTreeSqlClientBatchCommand { CommandText = "SELECT v FROM t WHERE id = ?" };
    one.Parameters.Add(new ZoneTreeSqlClientParameter { Value = 1L });
    var two = new ZoneTreeSqlClientBatchCommand { CommandText = "SELECT v FROM t WHERE id = ?" };
    two.Parameters.Add(new ZoneTreeSqlClientParameter { Value = 3L });
    reads.BatchCommands.Add(one);
    reads.BatchCommands.Add(two);
    using (var reader = reads.ExecuteReader())
    {
      Assert.That(reader.Read(), Is.True);
      Assert.That(reader.GetString(0), Is.EqualTo("a"));
      Assert.That(reader.NextResult(), Is.True);
      Assert.That(reader.Read(), Is.True);
      Assert.That(reader.GetString(0), Is.EqualTo("c"));
      Assert.That(reader.NextResult(), Is.False);
    }
    Assert.That(reads.ExecuteScalar(), Is.EqualTo("a"));
  }

  [Test]
  public async Task AnAtomicBatchIsOneTransaction()
  {
    await using var c = Open();
    c.Execute("CREATE TABLE accounts (id INTEGER PRIMARY KEY, balance INTEGER NOT NULL CHECK (balance >= 0))");
    c.Execute("INSERT INTO accounts VALUES (1, 100), (2, 0)");
    var batch = c.CreateBatch();
    var credit = new ZoneTreeSqlClientBatchCommand { CommandText = "UPDATE accounts SET balance = balance + @amount WHERE id = 2" };
    var amount = credit.Parameters.AddWithValue("@amount", 150);
    var debit = new ZoneTreeSqlClientBatchCommand { CommandText = "UPDATE accounts SET balance = balance - @amount WHERE id = 1" };
    var debitAmount = debit.Parameters.AddWithValue("@amount", 150);
    batch.BatchCommands.Add(credit);
    batch.BatchCommands.Add(debit);

    // Not atomic: the credit commits on its own before the debit fails.
    Assert.That(() => batch.ExecuteNonQuery(), Throws.InstanceOf<ZoneTreeSqlException>().With.Property("Constraint").EqualTo(ZoneTreeSqlConstraint.Check));
    Assert.That(c.Query<long>("SELECT balance FROM accounts ORDER BY id"), Is.EqualTo(new[] { 100L, 150L }));
    c.Execute("UPDATE accounts SET balance = 0 WHERE id = 2");

    // Atomic: nothing stays.
    batch.Atomic = true;
    Assert.That(batch.MaxAttempts, Is.EqualTo(10));
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(() => batch.ExecuteNonQueryAsync());
    Assert.That(e.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.Check));
    Assert.That(c.Query<long>("SELECT balance FROM accounts ORDER BY id"), Is.EqualTo(new[] { 100L, 0L }));
    amount.Value = 60;
    debitAmount.Value = 60;
    Assert.That(await batch.ExecuteNonQueryAsync(), Is.EqualTo(2));
    Assert.That(c.Query<long>("SELECT balance FROM accounts ORDER BY id"), Is.EqualTo(new[] { 40L, 60L }));
  }

  [Test]
  public async Task AtomicBatchesRetryConflictsOnTheServer()
  {
    using (var c = Open())
    {
      c.Execute("CREATE TABLE counter (id INTEGER PRIMARY KEY, n INTEGER NOT NULL)");
      c.Execute("INSERT INTO counter VALUES (1, 0)");
    }
    const int Workers = 8;
    const int Increments = 25;
    await Task.WhenAll(Enumerable.Range(0, Workers).Select(async _ =>
    {
      await using var c = new ZoneTreeSqlClientConnection(ConnectionString);
      await c.OpenAsync();
      await using var batch = c.CreateBatch();
      batch.Atomic = true;
      batch.MaxAttempts = 1000;
      batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "SELECT n FROM counter WHERE id = 1" });
      batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "UPDATE counter SET n = (SELECT n FROM counter WHERE id = 1) + 1 WHERE id = 1" });
      for (var i = 0; i < Increments; ++i)
        await batch.ExecuteNonQueryAsync();
    }));
    using var check = Open();
    Assert.That(check.ExecuteScalar<long>("SELECT n FROM counter"), Is.EqualTo(Workers * Increments));
  }

  [Test]
  public async Task BatchReadersStreamLargeResultsAndRunTheRest()
  {
    // A small first batch: results past it stream, and the commands after them go once the stream is done.
    await using var c = Open("Fetch Size=1024");
    c.Execute("CREATE TABLE t (n INTEGER)");
    await using var batch = c.CreateBatch();
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "SELECT value FROM generate_series(1, 5000)" });
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "INSERT INTO t VALUES (1), (2)" });
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "SELECT count(*) FROM t" });
    await using (var reader = await batch.ExecuteReaderAsync())
    {
      long sum = 0;
      while (await reader.ReadAsync())
        sum += reader.GetInt64(0);
      Assert.That(sum, Is.EqualTo(5000L * 5001 / 2));
      Assert.That(await reader.NextResultAsync(), Is.True);
      Assert.That(await reader.ReadAsync(), Is.True);
      Assert.That(reader.GetInt64(0), Is.EqualTo(2));
      Assert.That(reader.RecordsAffected, Is.EqualTo(2));
    }
    Assert.That(await batch.ExecuteNonQueryAsync(), Is.EqualTo(2));
    Assert.That(batch.BatchCommands[1].RecordsAffected, Is.EqualTo(2));
    Assert.That(batch.BatchCommands[0].RecordsAffected, Is.EqualTo(-1));
    // Rows a reader leaves are not fetched; the commands after them still run when it closes.
    await using (var reader = await batch.ExecuteReaderAsync())
      Assert.That(await reader.ReadAsync(), Is.True);
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(6));
  }

  [Test]
  public async Task FactoryAndDataSource()
  {
    DbProviderFactories.RegisterFactory("ZoneTree.Sql.Client", ZoneTreeSqlClientFactory.Instance);
    var factory = DbProviderFactories.GetFactory("ZoneTree.Sql.Client");
    Assert.That(factory, Is.SameAs(ZoneTreeSqlClientFactory.Instance));
    Assert.That(factory.CanCreateBatch, Is.True);
    var builder = factory.CreateConnectionStringBuilder();
    builder.ConnectionString = ConnectionString;
    await using var c = factory.CreateConnection();
    c.ConnectionString = builder.ConnectionString;
    await c.OpenAsync();
    await using var command = factory.CreateCommand();
    command.Connection = c;
    command.CommandText = "SELECT @a + 1";
    var p = factory.CreateParameter();
    p.ParameterName = "a";
    p.Value = 41;
    command.Parameters.Add(p);
    Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(42L));
    var batch = factory.CreateBatch();
    batch.Connection = c;
    var batchCommand = factory.CreateBatchCommand();
    batchCommand.CommandText = "SELECT 7";
    batch.BatchCommands.Add(batchCommand);
    Assert.That(await batch.ExecuteScalarAsync(), Is.EqualTo(7L));

    await using var source = factory.CreateDataSource(ConnectionString);
    await using (var opened = await source.OpenConnectionAsync())
      Assert.That(opened.State, Is.EqualTo(ConnectionState.Open));
    // The data source's own commands open a connection for each execution.
    await using var sourceCommand = source.CreateCommand("SELECT 'from the data source'");
    Assert.That(await sourceCommand.ExecuteScalarAsync(), Is.EqualTo("from the data source"));
    await using var typed = new ZoneTreeSqlClientDataSource(ConnectionString);
    await using var typedConnection = await typed.OpenConnectionAsync();
    Assert.That(typedConnection.ExecuteScalar<long>("SELECT 1"), Is.EqualTo(1));
  }
}
