namespace ZoneTree.Sql.Server.Tests;

public sealed class InsertStreamTests : ServerTestBase
{
  [Test]
  public async Task ReusesTheInputBufferOnlyAfterEncodingThePreviousLine()
  {
    await Session.ExecuteAsync("CREATE TABLE t(id INTEGER PRIMARY KEY, s TEXT); BEGIN");
    var buffer = new char[50000];
    var text = new string('界', 49000) + "🎈";
    var id = 0;
    ReadOnlyMemory<char>? Next()
    {
      Array.Clear(buffer);
      if (++id > 40)
        return null;
      var line = $"INSERT INTO t VALUES({id},'{(id == 2 ? text : "short")}');";
      line.CopyTo(buffer);
      return buffer.AsMemory(0, line.Length);
    }

    var result = await Session.ImportInsertLinesAsync(Next);
    Assert.That(result.Error, Is.Null);
    Assert.That(result.Completed, Is.EqualTo(40));
    Assert.That(await Session.ExecuteScalarAsync("SELECT s FROM t WHERE id=2"), Is.EqualTo(text));
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t WHERE s='short'"), Is.EqualTo(39));
    await Session.RollbackAsync();
  }

  [Test]
  public async Task StreamsAcrossFramesInTheExistingTransaction()
  {
    await Session.ExecuteAsync("CREATE TABLE t(id INTEGER PRIMARY KEY, s TEXT, d DATE); BEGIN");
    var text = new string('界', 700) + "🎈";
    var i = 0;
    var result = await Session.ImportInsertsAsync(() => ++i <= 2050 ?
        $"INSERT INTO t VALUES({i},'{text}','2024-02-29');" : null);
    Assert.That(result.Error, Is.Null);
    Assert.That(result.Completed, Is.EqualTo(2050));
    Assert.That(Session.InTransaction, Is.True);
    Assert.That(Session.LastInsertRowid, Is.EqualTo(2050));
    Assert.That(Session.Changes, Is.EqualTo(1));
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t WHERE s=? AND d='2024-02-29'", text), Is.EqualTo(2050));
    await Session.RollbackAsync();
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(0));
  }

  [Test]
  public async Task LongLinesPreserveUnicodeAndFollowingStatements()
  {
    await Session.ExecuteAsync("CREATE TABLE t(id INTEGER PRIMARY KEY, s TEXT); BEGIN");
    const string prefix = "INSERT INTO t VALUES(2,'";
    // Split a surrogate pair at the encoder boundary, then cross many reads.
    var text = new string('a', 4095 - prefix.Length) + "🎈" + new string('界', 400000) + "🎈";
    var i = 0;
    var result = await Session.ImportInsertsAsync(() => ++i switch
    {
      1 => "INSERT INTO t VALUES(1,'first');",
      2 => prefix + text + "');",
      3 => "INSERT INTO t VALUES(3,'last');",
      _ => null
    });
    Assert.That(result.Error, Is.Null);
    Assert.That(result.Completed, Is.EqualTo(3));
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t WHERE id=2 AND s=?", text), Is.EqualTo(1));
    Assert.That(await Session.ExecuteScalarAsync("SELECT s FROM t WHERE id=3"), Is.EqualTo("last"));
    await Session.RollbackAsync();
  }

  [TestCase("INSERT INTO t VALUES (1,'2024-02-29');")]
  [TestCase("INSERT INTO t VALUES (513,'2024-02-31');")]
  [TestCase("INSERT INTO t VALUES (513,);")]
  [TestCase("COMMIT;")]
  [TestCase("INSERT INTO t VALUES (513,NULL) RETURNING id;")]
  [TestCase("INSERT INTO t VALUES (513,NULL); COMMIT;")]
  public async Task FailureStopsBeforeTheSuffixAndLeavesTheTransactionToTheCaller(string bad)
  {
    await Session.ExecuteAsync("CREATE TABLE t(id INTEGER PRIMARY KEY, d DATE); BEGIN");
    var i = 0;
    var result = await Session.ImportInsertsAsync(() => ++i > 10000 ? null :
        i == 513 ? bad : $"INSERT INTO t VALUES ({i},'2024-02-29');");
    Assert.That(result.Error, Is.Not.Null);
    Assert.That(result.Completed, Is.EqualTo(512));
    Assert.That(Session.InTransaction, Is.True);
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(512));
    await Session.RollbackAsync();
  }

  [Test]
  public async Task ChangesTargetsWithinAndBetweenBatches()
  {
    await Session.ExecuteAsync("CREATE TABLE a(i INTEGER PRIMARY KEY, s TEXT); CREATE TABLE b(i INTEGER PRIMARY KEY); BEGIN");
    var i = 0;
    var result = await Session.ImportInsertsAsync(() => ++i switch
    {
      <= 380 => $"INSERT INTO a VALUES({i},'first');",
      <= 800 => $"INSERT INTO b VALUES({i});",
      <= 1024 => $"INSERT INTO a(s,i) VALUES('last',{i});",
      1025 => "INSERT INTO b SELECT i FROM a WHERE i=1024;",
      _ => null
    });
    Assert.That(result.Error, Is.Null);
    Assert.That(result.Completed, Is.EqualTo(1025));
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM a WHERE s='last'"), Is.EqualTo(224));
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM b"), Is.EqualTo(421));
    await Session.RollbackAsync();
  }

  [Test]
  public async Task BrokenProducerCannotReportSuccess()
  {
    await Session.ExecuteAsync("CREATE TABLE t(i INTEGER PRIMARY KEY); BEGIN");
    var i = 0;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    Assert.That(async () => await Session.ImportInsertsAsync(() => ++i < 5000
        ? $"INSERT INTO t VALUES({i});" : throw new IOException("source read failed"), timeout.Token),
        Throws.TypeOf<ZoneTreeSqlException>());
    Assert.That(timeout.IsCancellationRequested, Is.False);
    await Session.RollbackAsync();
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(0));
  }

  [Test]
  public async Task RequiresATransactionAndEnforcesReadOnly()
  {
    Assert.That(async () => await Session.ImportInsertsAsync(() => null),
        Throws.TypeOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.Misuse));
    await Session.ExecuteAsync("CREATE TABLE t(id INTEGER PRIMARY KEY)");
    await using var read = await Client.OpenSessionAsync("main", readOnly: true);
    await read.BeginTransactionAsync();
    var offered = 0;
    var result = await read.ImportInsertsAsync(() => offered++ == 0 ? "INSERT INTO t VALUES (1);" : null);
    Assert.That(result.Error?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    Assert.That(result.Completed, Is.Zero);
    await read.RollbackAsync();
  }

  [Test]
  public async Task InterruptStopsTheUploadAndAllowsRollback()
  {
    await Session.ExecuteAsync("CREATE TABLE t(id INTEGER PRIMARY KEY); BEGIN");
    using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var i = 0;
    string Next()
    {
      if (++i == 5000)
        cancel.Cancel();
      return $"INSERT INTO t VALUES ({i});";
    }
    try
    {
      var result = await Session.ImportInsertsAsync(Next, cancel.Token);
      Assert.That(result.Error?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested)
    {
    }
    Assert.That(i, Is.GreaterThanOrEqualTo(5000));
    await Session.RollbackAsync();
    Assert.That(await Session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(0));
  }
}
