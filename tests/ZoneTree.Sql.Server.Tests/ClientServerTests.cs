using System.Diagnostics;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server.Tests;

public sealed class ClientServerTests : ServerTestBase
{
  [Test]
  public async Task ScriptReaderDoesNotReplayEarlierWritesAfterAnError()
  {
    await Session.ExecuteAsync("CREATE TABLE t(x INTEGER)");
    await using var q = Session.Prepare("INSERT INTO t VALUES (1); SELECT * FROM missing_table");
    Assert.That(await q.NextResultAsync(), Is.True);
    Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await q.NextResultAsync());
    Assert.That(await q.NextResultAsync(), Is.False);
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(1L));
  }

  [Test]
  public async Task ScriptReaderPreservesEmptyResultsAndClosesSkippedCursors()
  {
    Session.FetchBytes = 128;
    await using var q = Session.Prepare("SELECT ?1 WHERE FALSE; SELECT value FROM generate_series(1, 512); SELECT ?1");
    q.Bind(1, 42);
    Assert.ThrowsAsync<InvalidOperationException>(async () => await q.ReadResultAsync());
    Assert.That(await q.NextResultAsync(), Is.True);
    Assert.That(await q.ReadResultAsync(), Is.False);
    Assert.That(await q.ReadResultAsync(), Is.False);
    Assert.That(await q.NextResultAsync(), Is.True);
    Assert.That(await q.ReadResultAsync(), Is.True);
    Assert.That(q.GetInt64(0), Is.EqualTo(1));
    Assert.That(await q.NextResultAsync(), Is.True);
    Assert.That(await q.ReadResultAsync(), Is.True);
    Assert.That(q.GetInt64(0), Is.EqualTo(42));
    Assert.That(await q.ReadResultAsync(), Is.False);
    Assert.That(await q.NextResultAsync(), Is.False);
    Assert.That(await q.NextResultAsync(), Is.False);
    await q.ResetAsync();
    Assert.That(await q.NextResultAsync(), Is.True);
    Assert.That(await q.ReadResultAsync(), Is.False);
  }

  [Test]
  public async Task LeaseEndsCursorAndReturnsOnceWithCleanBindings()
  {
    const string sql = "SELECT ?1 UNION ALL SELECT ?1";
    var lease = Session.LeaseStatement(sql);
    var oldCopy = lease;
    var first = lease.Statement;
    first.Timeout = TimeSpan.FromSeconds(5);
    first.Bind(1, 42);
    Assert.That(await first.StepAsync(), Is.True);
    await lease.DisposeAsync();
    await using var next = Session.LeaseStatement(sql);
    Assert.That(next.Statement, Is.SameAs(first));
    Assert.Throws<ObjectDisposedException>(() => _ = oldCopy.Statement);
    await oldCopy.DisposeAsync();
    await using var concurrent = Session.LeaseStatement(sql);
    Assert.That(concurrent.Statement, Is.Not.SameAs(first));
    Assert.That(next.Statement.Timeout, Is.EqualTo(TimeSpan.Zero));
    Assert.That(await next.Statement.StepAsync(), Is.True);
    Assert.That(next.Statement.IsNull(0), Is.True);
  }

  [Test]
  public async Task HelloReportsVersions()
  {
    Assert.That(Client.ProtocolVersion, Is.EqualTo(1));
    Assert.That(Client.ServerVersion, Is.Not.Empty);
    Assert.That(Client.EngineVersion, Is.Not.Empty);
    await Task.CompletedTask;
  }

  [Test]
  public async Task CreateInsertSelect()
  {
    await Session.ExecuteAsync("CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE, price DECIMAL(10, 2) NOT NULL)");
    Assert.That(await Session.ExecuteAsync("INSERT INTO products (name, price) VALUES (?1, ?2)", "Keyboard", 49.90m), Is.EqualTo(1));
    Assert.That(Session.LastInsertRowid, Is.EqualTo(1));
    await Session.ExecuteAsync("INSERT INTO products (name, price) VALUES (?1, ?2)", "Mouse", 19.50m);
    Assert.That(Session.LastInsertRowid, Is.EqualTo(2));
    Assert.That(Session.Changes, Is.EqualTo(1));

    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM products"), Is.EqualTo(2L));
    var query = Session.Prepare("SELECT name, price FROM products WHERE price < ?1 ORDER BY name");
    query.Bind(1, 30m);
    Assert.That(await query.StepAsync(), Is.True);
    Assert.That(query.ColumnCount, Is.EqualTo(2));
    Assert.That(query.GetName(0), Is.EqualTo("name"));
    Assert.That(query.GetColumnType(1), Is.EqualTo(SqlType.Decimal));
    Assert.That(query.GetString(0), Is.EqualTo("Mouse"));
    Assert.That(query.GetDecimal(1), Is.EqualTo(19.50m));
    Assert.That(await query.StepAsync(), Is.False);
    Assert.That(await query.StepAsync(), Is.False, "A finished statement stays finished until it is reset.");
    await query.ResetAsync();
    query.Bind(1, 100m);
    Assert.That(await Rows(query), Has.Count.EqualTo(2));
  }

  [Test]
  public async Task SynchronousStepSharesPositionAndResetsWithStepAsync()
  {
    await using var query = Session.Prepare("SELECT ?1 UNION ALL SELECT 42");
    query.Bind(1, 7);
    Assert.That(query.Step(), Is.True);
    Assert.That(query.GetInt64(0), Is.EqualTo(7));
    Assert.That(await query.StepAsync(), Is.True);
    Assert.That(query.GetInt64(0), Is.EqualTo(42));
    Assert.That(query.Step(), Is.False);
    Assert.That(query.Step(), Is.False);
    await query.ResetAsync();
    query.Bind(1, 8);
    Assert.That(await query.StepAsync(), Is.True);
    Assert.That(query.GetInt64(0), Is.EqualTo(8));
    Assert.That(query.Step(), Is.True);
    Assert.That(query.GetInt64(0), Is.EqualTo(42));
    Assert.That(await query.StepAsync(), Is.False);
  }

  [Test]
  public async Task SynchronousStepPropagatesErrorsAndCancellation()
  {
    await using var bad = Session.Prepare("SELECT * FROM missing_table");
    Assert.Throws<ZoneTreeSqlException>(() => bad.Step());
    await using var query = Session.Prepare("SELECT 42");
    Assert.Catch<OperationCanceledException>(() => query.Step(new CancellationToken(canceled: true)));
    await query.ResetAsync();
    Assert.That(query.Step(), Is.True);
    Assert.That(query.GetInt64(0), Is.EqualTo(42));
  }

  [Test]
  public async Task BufferedStepsPreserveValuesAcrossResultsAndSessionReuse()
  {
    await Session.ExecuteAsync("CREATE TABLE vals (id INTEGER PRIMARY KEY, s TEXT, b BLOB, stamp TIMESTAMP)");
    var stamp = new DateTime(2026, 12, 11, 13, 14, 15).AddTicks(1234567);
    await Session.ExecuteAsync("INSERT INTO vals VALUES (1, 'kept', ?1, ?2), (2, NULL, NULL, NULL)", new byte[] { 1, 2, 3 }, stamp);
    await using var query = Session.Prepare("SELECT * FROM vals ORDER BY id; SELECT 99");
    Assert.That(await query.StepAsync(), Is.True);
    var text = query.GetValue(1);
    var blob = query.GetValue(2);
    Assert.That(query.GetValue(3).Int64, Is.EqualTo(stamp.Ticks));
    Assert.That(query.Step(), Is.True);
    Assert.That(query.GetValue(0).Int64, Is.EqualTo(2));
    Assert.That(query.GetValue(1).IsNull, Is.True);
    Assert.That(query.GetValue(2).IsNull, Is.True);
    Assert.That(query.GetValue(3).IsNull, Is.True);
    Assert.That(query.Step(), Is.True);
    Assert.That(query.GetValue(0).Int64, Is.EqualTo(99));
    Assert.That(query.Step(), Is.False);
    await query.ResetAsync();
    Assert.That(await Session.ExecuteScalarAsync("SELECT 123"), Is.EqualTo(123L));
    Assert.That(text.Span.ToArray(), Is.EqualTo("kept"u8.ToArray()));
    Assert.That(blob.Span.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
  }

  [Test]
  public async Task EveryTypeRoundTrips()
  {
    await Session.ExecuteAsync("""
        CREATE TABLE t (
          i INTEGER, r REAL, s TEXT, b BLOB, f BOOLEAN, d DECIMAL(20, 4),
          day DATE, tod TIME, ts TIMESTAMP, u UUID, j JSON)
        """);
    var guid = Guid.NewGuid();
    var stamp = new DateTime(2026, 12, 11, 13, 14, 15).AddTicks(1234567);
    var insert = Session.Prepare("INSERT INTO t VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)");
    insert.Bind(1, long.MinValue);
    insert.Bind(2, -1.5e300);
    insert.Bind(3, "héllo wörld ✓");
    insert.Bind(4, new byte[] { 0, 1, 2, 255 });
    insert.Bind(5, true);
    insert.Bind(6, -12345678.9012m);
    insert.Bind(7, new DateOnly(2026, 12, 11));
    insert.Bind(8, new TimeOnly(23, 59, 58, 999));
    insert.Bind(9, stamp);
    insert.Bind(10, guid);
    insert.Bind(11, "{\"a\":[1,2]}");
    Assert.That(await insert.ExecuteAsync(), Is.EqualTo(1));
    await Session.ExecuteAsync("INSERT INTO t VALUES (NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL)");

    var rows = await Query("SELECT * FROM t ORDER BY i NULLS LAST");
    Assert.That(rows, Has.Count.EqualTo(2));
    Assert.That(rows[0], Is.EqualTo(new object[]
    {
      long.MinValue, -1.5e300, "héllo wörld ✓", new byte[] { 0, 1, 2, 255 }, true, -12345678.9012m,
      new DateOnly(2026, 12, 11), new TimeOnly(23, 59, 58, 999), stamp, guid, "{\"a\":[1,2]}",
    }));
    Assert.That(rows[1], Is.All.EqualTo(DBNull.Value));

    // The same rows as an embedded session of the same database sees them.
    using var embedded = Database.OpenSession();
    using var statement = embedded.Prepare("SELECT * FROM t ORDER BY i NULLS LAST");
    Assert.That(rows, Is.EqualTo(Rows(statement)));
  }

  [Test]
  public async Task NamedParametersBindByName()
  {
    await Session.ExecuteAsync("CREATE TABLE t (a INTEGER, b TEXT)");
    var insert = Session.Prepare("INSERT INTO t VALUES (@a, :b)");
    for (var i = 0; i < 10; ++i)
    {
      insert.Bind("@a", i);
      insert.Bind("b", $"v{i}");
      await insert.ExecuteAsync();
    }
    Assert.That(await Session.ExecuteScalarAsync("SELECT group_concat(b, ',') FROM t WHERE a >= 8"), Is.EqualTo("v8,v9"));
  }

  [Test]
  public async Task UnboundParametersAreNull()
  {
    var query = Session.Prepare("SELECT ?1 IS NULL, ?2");
    query.Bind(2, 7);
    Assert.That(await Rows(query), Is.EqualTo(new[] { new object[] { true, 7L } }));
    query.ClearBindings();
    query.Bind(1, 5);
    Assert.That(await Rows(query), Is.EqualTo(new[] { new object[] { false, DBNull.Value } }));
  }

  [Test]
  public async Task SyntaxErrorsAreTheEngines()
  {
    using var embedded = Database.OpenSession();
    var expected = Assert.Throws<SqlSyntaxException>(() => embedded.Execute("SELECT FROM WHERE"));
    var actual = Assert.ThrowsAsync<SqlSyntaxException>(async () => await Session.ExecuteAsync("SELECT FROM WHERE"));
    Assert.That(actual.Message, Is.EqualTo(expected.Message));
    Assert.That(actual.Line, Is.EqualTo(expected.Line));
    Assert.That(actual.Column, Is.EqualTo(expected.Column));
    Assert.That(actual.Position, Is.EqualTo(expected.Position));
    // The session goes on.
    Assert.That(await Session.ExecuteScalarAsync("SELECT 1"), Is.EqualTo(1L));
  }

  [Test]
  public async Task ConstraintErrorsKeepTheirKind()
  {
    await Session.ExecuteAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, email TEXT UNIQUE NOT NULL)");
    await Session.ExecuteAsync("INSERT INTO t (email) VALUES ('a@b')");
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync("INSERT INTO t (email) VALUES ('a@b')"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Constraint));
    Assert.That(e.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.Unique));
    Assert.That(e.Message, Is.EqualTo("UNIQUE constraint failed: t.email"));
    var n = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync("INSERT INTO t (email) VALUES (NULL)"));
    Assert.That(n.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.NotNull));
  }

  [Test]
  public async Task TransactionsCommitAndRollBack()
  {
    await Session.ExecuteAsync("CREATE TABLE t (n INTEGER)");
    await Session.BeginTransactionAsync();
    Assert.That(Session.InTransaction, Is.True);
    await Session.ExecuteAsync("INSERT INTO t VALUES (1)");
    await Session.RollbackAsync();
    Assert.That(Session.InTransaction, Is.False);
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(0L));

    await Session.ExecuteAsync("BEGIN");
    Assert.That(Session.InTransaction, Is.True, "SQL text changes the session's state too.");
    await Session.ExecuteAsync("INSERT INTO t VALUES (2)");
    // Another session does not see the uncommitted row.
    await using (var other = await Client.OpenSessionAsync())
      Assert.That(await other.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(0L));
    await Session.CommitAsync();
    await using (var other = await Client.OpenSessionAsync())
      Assert.That(await other.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(1L));
  }

  [Test]
  public async Task LargeResultsStreamThroughTheCursor()
  {
    const int count = 200_000;
    var query = Session.Prepare(
        "SELECT value, printf('row %d with some text to make it wider', value), value * 0.5 FROM generate_series(1, ?1)");
    query.Bind(1, count);
    long sum = 0;
    var rows = 0;
    while (await query.StepAsync())
    {
      ++rows;
      sum += query.GetInt64(0);
      if (rows == 1 || rows == count)
      {
        Assert.That(query.GetString(1), Is.EqualTo($"row {rows} with some text to make it wider"));
        Assert.That(query.GetDouble(2), Is.EqualTo(rows * 0.5));
      }
    }
    Assert.That(rows, Is.EqualTo(count));
    Assert.That(sum, Is.EqualTo((long)count * (count + 1) / 2));
  }

  [Test]
  public async Task AnAbandonedCursorClosesAndTheStatementRunsAgain()
  {
    var query = Session.Prepare("SELECT value FROM generate_series(1, 500000)");
    Assert.That(await query.StepAsync(), Is.True);
    Assert.That(query.GetInt64(0), Is.EqualTo(1));
    await query.ResetAsync();
    Assert.That(await query.StepAsync(), Is.True);
    Assert.That(query.GetInt64(0), Is.EqualTo(1));
    await query.ResetAsync();
    Assert.That(await Session.ExecuteScalarAsync("SELECT 42"), Is.EqualTo(42L));
  }

  [Test]
  public async Task StatementsOfTheSameSqlKeepTheirOwnCursors()
  {
    // Each statement's result outgrows its first batch and what its stream sends ahead: both cursors stay open on
    // the server at once, as two embedded statements of one SQL iterate at once.
    Session.FetchBytes = 1024;
    const string Sql = "SELECT value FROM generate_series(?1, ?2)";
    var a = Session.Prepare(Sql);
    a.Bind(1, 1);
    a.Bind(2, 400_000);
    var b = Session.Prepare(Sql);
    b.Bind(1, 1_000_001);
    b.Bind(2, 1_400_000);
    long sumA = 0, sumB = 0, rowsA = 0, rowsB = 0;
    while (true)
    {
      var moreA = await a.StepAsync();
      if (moreA)
      {
        ++rowsA;
        sumA += a.GetInt64(0);
      }
      var moreB = await b.StepAsync();
      if (moreB)
      {
        ++rowsB;
        sumB += b.GetInt64(0);
      }
      if (!moreA && !moreB)
        break;
    }
    Assert.That((rowsA, rowsB), Is.EqualTo((400_000L, 400_000L)));
    Assert.That(sumA, Is.EqualTo(400_000L * 400_001 / 2));
    Assert.That(sumB, Is.EqualTo(Enumerable.Range(1_000_001, 400_000).Sum(x => (long)x)));
    // A third execution of the SQL while one cursor is open, from the session's convenience method.
    await a.ResetAsync();
    Assert.That(await a.StepAsync(), Is.True);
    Assert.That(await Session.ExecuteScalarAsync("SELECT value FROM generate_series(?1, ?2)", 7, 8), Is.EqualTo(7L));
    var rest = 1L;
    while (await a.StepAsync())
      ++rest;
    Assert.That(rest, Is.EqualTo(400_000));
  }

  [Test]
  public async Task AScriptContinuesAfterACursor()
  {
    await Session.ExecuteAsync("CREATE TABLE t (n INTEGER)");
    // The first statement's rows outgrow the first batch; the INSERT after it runs once they are read.
    var script = Session.Prepare("SELECT value FROM generate_series(1, 300000); INSERT INTO t VALUES (7); SELECT n FROM t");
    var rows = 0;
    var last = new List<long>();
    while (await script.StepAsync())
    {
      ++rows;
      last.Add(script.GetInt64(0));
    }
    Assert.That(rows, Is.EqualTo(300_001));
    Assert.That(last[^1], Is.EqualTo(7));
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(1L));
  }

  [Test]
  public async Task BatchesRunInOneRoundTrip()
  {
    await Session.ExecuteAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    var batch = Session.CreateBatch();
    for (var i = 0; i < 1000; ++i)
      batch.Add("INSERT INTO t (v) VALUES (?1)", $"value {i}");
    Assert.That(await batch.ExecuteAsync(), Is.EqualTo(1000));
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(1000L));
    Assert.That(await Session.ExecuteScalarAsync("SELECT v FROM t WHERE id = 1000"), Is.EqualTo("value 999"));
  }

  [Test]
  public async Task AnAtomicBatchRollsBackWhole()
  {
    await Session.ExecuteAsync("CREATE TABLE accounts (id INTEGER PRIMARY KEY, balance INTEGER NOT NULL CHECK (balance >= 0))");
    await Session.ExecuteAsync("INSERT INTO accounts VALUES (1, 100), (2, 0)");
    var transfer = Session.CreateBatch();
    transfer.Atomic = true;
    transfer.Add("UPDATE accounts SET balance = balance + ?1 WHERE id = 2", 150);
    transfer.Add("UPDATE accounts SET balance = balance - ?1 WHERE id = 1", 150);
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await transfer.ExecuteAsync());
    Assert.That(e.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.Check));
    Assert.That(await Query("SELECT balance FROM accounts ORDER BY id"), Is.EqualTo(new[] { new object[] { 100L }, new object[] { 0L } }));

    transfer.Statements[0].Bind(1, 60);
    transfer.Statements[1].Bind(1, 60);
    Assert.That(await transfer.ExecuteAsync(), Is.EqualTo(2));
    Assert.That(await Query("SELECT balance FROM accounts ORDER BY id"), Is.EqualTo(new[] { new object[] { 40L }, new object[] { 60L } }));
  }

  [Test]
  public async Task AtomicBatchesRetryConflictsOnTheServer()
  {
    await Session.ExecuteAsync("CREATE TABLE counter (id INTEGER PRIMARY KEY, n INTEGER NOT NULL)");
    await Session.ExecuteAsync("INSERT INTO counter VALUES (1, 0)");
    const int workers = 8;
    const int increments = 50;
    var tasks = Enumerable.Range(0, workers).Select(async _ =>
    {
      await using var session = await Client.OpenSessionAsync();
      var batch = session.CreateBatch();
      batch.Atomic = true;
      batch.MaxAttempts = 1000;
      batch.Add("SELECT n FROM counter WHERE id = 1");
      batch.Add("UPDATE counter SET n = (SELECT n FROM counter WHERE id = 1) + 1 WHERE id = 1");
      for (var i = 0; i < increments; ++i)
        await batch.ExecuteAsync();
    });
    await Task.WhenAll(tasks);
    Assert.That(await Session.ExecuteScalarAsync("SELECT n FROM counter WHERE id = 1"), Is.EqualTo((long)workers * increments));
  }

  [Test]
  public async Task ManySessionsShareOneConnection()
  {
    await Session.ExecuteAsync("CREATE TABLE t (session INTEGER, n INTEGER)");
    var tasks = Enumerable.Range(0, 32).Select(async s =>
    {
      await using var session = await Client.OpenSessionAsync();
      var insert = session.Prepare("INSERT INTO t VALUES (?1, ?2)");
      for (var i = 0; i < 100; ++i)
      {
        insert.Bind(1, s);
        insert.Bind(2, i);
        await insert.ExecuteAsync();
      }
    });
    await Task.WhenAll(tasks);
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(3200L));
    Assert.That(Server.ConnectionCount, Is.EqualTo(1));
  }

  [Test]
  public async Task ASessionRunsOneRequestAtATime()
  {
    var slow = Session.Prepare("SELECT count(*) FROM generate_series(1, 3000000)");
    var running = slow.StepAsync().AsTask();
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync("SELECT 1"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Misuse));
    Assert.That(await running, Is.True);
  }

  [Test]
  public async Task CancellationInterruptsTheStatement()
  {
    var slow = Session.Prepare("SELECT count(*) FROM generate_series(1, 10000000000)");
    using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
    Assert.CatchAsync(async () => await slow.StepAsync(cancel.Token));
    await slow.ResetAsync();
    // The session goes on once the server let go of the statement.
    Assert.That(await Session.ExecuteScalarAsync("SELECT 5"), Is.EqualTo(5L));

    // The session's own calls take a token too.
    const string Slow = "SELECT count(*) FROM generate_series(1, 10000000000) WHERE value > ?1";
    using (var cancelExecute = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
      Assert.CatchAsync(async () => await Session.ExecuteAsync(Slow, cancelExecute.Token, 0));
    using (var cancelScalar = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
      Assert.CatchAsync(async () => await Session.ExecuteScalarAsync(Slow, cancelScalar.Token, 0));
    Assert.That(await Session.ExecuteScalarAsync("SELECT ?1", CancellationToken.None, 6), Is.EqualTo(6L));
  }

  [Test]
  public async Task StatementTimeoutsRunOnTheServer()
  {
    var slow = Session.Prepare("SELECT count(*) FROM generate_series(1, 10000000000)");
    slow.Timeout = TimeSpan.FromMilliseconds(100);
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await slow.StepAsync());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(e.Message, Does.StartWith("timed out"));
  }

  [Test]
  public async Task UnknownDatabasesCannotOpen()
  {
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Client.OpenSessionAsync("nope"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    await using var session = await Client.OpenSessionAsync("MAIN");
    Assert.That(await session.ExecuteScalarAsync("SELECT 1"), Is.EqualTo(1L));
  }

  [Test]
  public async Task ReadOnlySessionsRefuseWrites()
  {
    await Session.ExecuteAsync("CREATE TABLE t (n INTEGER)");
    await using var reader = await Client.OpenSessionAsync("main", readOnly: true);
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await reader.ExecuteAsync("INSERT INTO t VALUES (1)"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    Assert.That(await reader.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(0L));
  }

  [Test]
  public async Task AClosedConnectionRollsBackItsSessions()
  {
    await Session.ExecuteAsync("CREATE TABLE t (n INTEGER)");
    var client = await Connect();
    var session = await client.OpenSessionAsync();
    await session.ExecuteAsync("BEGIN");
    await session.ExecuteAsync("INSERT INTO t VALUES (1)");
    await client.DisposeAsync();
    for (var i = 0; i < 100 && Server.SessionCount > 1; ++i)
      await Task.Delay(20);
    Assert.That(Server.SessionCount, Is.EqualTo(1));
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(0L));
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("SELECT 1"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    Assert.That(e.IsTransient, Is.True);
  }

  [Test]
  public async Task ASessionKeepsABoundedNumberOfStatements()
  {
    // An application that builds its SQL with literal values: each text is new.
    for (var i = 0; i < 600; ++i)
      Assert.That(await Session.ExecuteScalarAsync($"SELECT {i} + 1"), Is.EqualTo(i + 1L));
    var held = Server.Core.Sessions.Values.Single().StatementCount;
    Assert.That(held, Is.LessThanOrEqualTo(256), "The client reuses the numbers of its least recently used texts.");
    // An evicted text runs again, prepared again.
    Assert.That(await Session.ExecuteScalarAsync("SELECT 0 + 1"), Is.EqualTo(1L));
    // A statement object whose text was evicted takes it again.
    var kept = Session.Prepare("SELECT 'kept'");
    Assert.That(await Rows(kept), Is.EqualTo(new[] { new object[] { "kept" } }));
    for (var i = 0; i < 300; ++i)
      await Session.ExecuteScalarAsync($"SELECT {i} * 2");
    Assert.That(await Rows(kept), Is.EqualTo(new[] { new object[] { "kept" } }));
  }

  [Test]
  public async Task ExecuteKeepsABoundedNumberOfStatements()
  {
    // Literal SQL through the session's own methods, each text new: the statement the session keeps for a text goes
    // when another text takes its number, as the server's does. The client cannot show its internals to these tests
    // (the protocol's types are compiled into both assemblies), so the test reads the session's cache.
    for (var i = 0; i < 600; ++i)
      Assert.That(await Session.ExecuteAsync($"SELECT {i}"), Is.Zero);
    var cache = (System.Collections.IDictionary)typeof(ZoneTreeSqlClientSession)
        .GetField("cache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
        .GetValue(Session);
    Assert.That(cache.Count, Is.LessThanOrEqualTo(256));
    Assert.That(await Session.ExecuteScalarAsync("SELECT 0"), Is.EqualTo(0L));
  }

  [Test]
  public async Task EvictionLeavesAnOpenCursorAlone()
  {
    var big = Session.Prepare("SELECT value FROM generate_series(1, 400000)");
    Assert.That(await big.StepAsync(), Is.True);
    // Hundreds of other texts while the cursor stays open on the server.
    for (var i = 0; i < 400; ++i)
      await Session.ExecuteScalarAsync($"SELECT {i} - 1");
    long count = 1;
    while (await big.StepAsync())
      ++count;
    Assert.That(count, Is.EqualTo(400_000));
  }

  [Test]
  public async Task ExecuteRunsEveryStatementToItsEnd()
  {
    await Session.ExecuteAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
    // Rows far past the first batch: they are not sent, but the statement still runs to its end.
    Assert.That(await Session.ExecuteAsync("INSERT INTO t (v) SELECT value FROM generate_series(1, 100000) RETURNING id"), Is.EqualTo(100_000));
    Assert.That(Session.Changes, Is.EqualTo(100_000));
    Assert.That(Session.LastInsertRowid, Is.EqualTo(100_000));
    var batch = Session.CreateBatch();
    batch.Add("UPDATE t SET v = v + 1 WHERE id <= 70000 RETURNING v");
    batch.Add("DELETE FROM t WHERE id > 90000 RETURNING id");
    Assert.That(await batch.ExecuteAsync(), Is.EqualTo(80_000));

    await using var connection = new ZoneTreeSqlClientConnection($"Server=127.0.0.1;Port={Port};Database=main");
    await connection.OpenAsync();
    using var command = connection.CreateCommand();
    command.CommandText = "UPDATE t SET v = 0 RETURNING id";
    Assert.That(await command.ExecuteNonQueryAsync(), Is.EqualTo(90_000));
  }

  [Test]
  public async Task ExecuteRaisesAnErrorPastTheFirstBatch()
  {
    // The error comes at row 150,000, long after a first batch would have filled.
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync(
        "SELECT value * (CASE WHEN value = 150000 THEN 9223372036854775807 ELSE 1 END) FROM generate_series(1, 200000)"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Range).Or.EqualTo(ZoneTreeSqlErrorCode.Error));
    Assert.That(await Session.ExecuteScalarAsync("SELECT 1"), Is.EqualTo(1L));
  }

  [Test]
  public async Task ColumnsChangeWithTheSchema()
  {
    await Session.ExecuteAsync("CREATE TABLE t (a INTEGER)");
    await Session.ExecuteAsync("INSERT INTO t VALUES (1)");
    var query = Session.Prepare("SELECT * FROM t");
    Assert.That(await Rows(query), Is.EqualTo(new[] { new object[] { 1L } }));
    await Session.ExecuteAsync("ALTER TABLE t ADD COLUMN b TEXT DEFAULT 'x'");
    Assert.That(await Rows(query), Is.EqualTo(new[] { new object[] { 1L, "x" } }));
    Assert.That(query.ColumnCount, Is.EqualTo(2));
  }

  [Test]
  public async Task DeclaredTypesChangeWithTheSchema()
  {
    // The table made again with another declared type of the same type: the names and types stay, and the server
    // sent the columns again only when one of those changed.
    await Session.ExecuteAsync("CREATE TABLE t (a VARCHAR(10))");
    var query = Session.Prepare("SELECT a FROM t");
    Assert.That(await Rows(query), Is.Empty);
    Assert.That(query.GetDeclaredType(0), Is.EqualTo("VARCHAR(10)"));
    await Session.ExecuteAsync("DROP TABLE t; CREATE TABLE t (a TEXT)");
    Assert.That(await Rows(query), Is.Empty);
    Assert.That((query.GetColumnType(0), query.GetDeclaredType(0)), Is.EqualTo((SqlType.Text, "TEXT")));
  }
}

/// <summary>A server that sends a row per batch: every result of more than one row streams, and every read waits.</summary>
public sealed class OneRowBatchTests : ServerTestBase
{
  protected override void Configure(ZoneTreeSqlServerOptions options)
  {
    options.FirstBatchBytes = 1;
    options.StreamBatchBytes = 1;
  }

  [Test]
  public async Task SynchronousStepReadsStreamedRowsAndContinuesTheScript()
  {
    await using var query = Session.Prepare("SELECT value FROM generate_series(1, 32); SELECT 33");
    var values = await Task.Factory.StartNew(() =>
    {
      var rows = new List<long>();
      while (query.Step())
        rows.Add(query.GetInt64(0));
      return rows;
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    Assert.That(values, Is.EqualTo(Enumerable.Range(1, 33).Select(i => (long)i)));
    Assert.That(query.Step(), Is.False);
  }

  [Test]
  public async Task AReadThatFinishesMeanwhileGivesItsResultOnce()
  {
    // A read of the stream that waits for its batch can finish on another thread before StepAsync looks at it.
    // StepAsync took its result to test it and returned it to be taken again, which a pooled ValueTask refuses
    // with an InvalidOperationException: here about one row in 300,000 (the remote sqllogictest runner found it).
    var query = Session.Prepare("SELECT value FROM generate_series(1, 2000000)");
    long rows = 0, sum = 0;
    while (await query.StepAsync())
    {
      ++rows;
      sum += query.GetInt64(0);
    }
    Assert.That((rows, sum), Is.EqualTo((2_000_000L, 2_000_000L * 2_000_001 / 2)));
  }

  [Test]
  public async Task CancellingAReadThatWaitsForItsStreamEndsTheResultAndKeepsTheSession()
  {
    // A batch steps one row past its last, to tell whether more follow: the response has row 1 and the cursor
    // stands on row 2; the stream's first batch has row 2 and steps to row 3, which takes minutes. So the next read
    // after row 1 waits for the stream while the server computes. Cancelling it was reported as a lost connection,
    // and the session as broken.
    await Session.BeginTransactionAsync();
    await Session.ExecuteAsync("CREATE TABLE t (n INTEGER); INSERT INTO t VALUES (1)");
    var query = Session.Prepare("SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT count(*) FROM generate_series(1, 100000000000)");
    var watch = Stopwatch.StartNew();
    Assert.That(await query.StepAsync(), Is.True);
    for (var i = 0; i < 3; ++i)
    {
      // Cancelled before the stream's request goes, and while the server computes.
      using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(i * 100));
      var e = Assert.CatchAsync(async () => await query.StepAsync(cancel.Token));
      Assert.That(e, Is.InstanceOf<OperationCanceledException>(), e.ToString());
      // The result ended: the statement starts again, as after an error, once the server let go of it.
      await query.ResetAsync();
      Assert.That(await query.StepAsync(), Is.True);
      Assert.That(query.GetInt64(0), Is.EqualTo(1L));
    }
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "Each cancellation interrupted the statement on the server.");
    // The session goes on, in its transaction.
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(1L));
    await Session.CommitAsync();
    await query.DisposeAsync();
  }
}
