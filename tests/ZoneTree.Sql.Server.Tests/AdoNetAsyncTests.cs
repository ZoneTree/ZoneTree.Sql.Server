using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Dapper;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// The async methods give the synchronous methods' results (ZoneTree.Sql's AdoNetAsyncTests, through the server),
/// waiting for the server without holding a thread; rows within a batch read without waiting.
/// </summary>
public sealed class AdoNetAsyncTests : AdoNetTestBase
{
  static long Count(DbConnection c) => c.ExecuteScalar<long>("SELECT count(*) FROM t");

  [Test]
  public async Task AsyncMethodsGiveTheSynchronousResults()
  {
    await using var c = new ZoneTreeSqlClientConnection(ConnectionString);
    await c.OpenAsync();
    await using var other = Open();
    await using var create = c.CreateCommand();
    create.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL UNIQUE)";
    Assert.That(await create.ExecuteNonQueryAsync(), Is.EqualTo(-1));

    // ExecuteNonQueryAsync: each commit is visible to another connection when the task completes.
    await using var insert = c.CreateCommand();
    insert.CommandText = "INSERT INTO t (v) VALUES (@v)";
    var v = insert.Parameters.AddWithValue("@v", "");
    for (var i = 1; i <= 20; ++i)
    {
      v.Value = "n" + i;
      Assert.That(await insert.ExecuteNonQueryAsync(), Is.EqualTo(1));
      Assert.That(Count(other), Is.EqualTo(i));
    }

    // ExecuteScalarAsync: a script that writes, then reads its write.
    await using var scalar = c.CreateCommand();
    scalar.CommandText = "INSERT INTO t (v) VALUES ('s'); SELECT count(*) FROM t";
    Assert.That(await scalar.ExecuteScalarAsync(), Is.EqualTo(21L));

    // ExecuteReaderAsync, ReadAsync and NextResultAsync: each statement sees the commits before it.
    await using var script = c.CreateCommand();
    script.CommandText = """
        INSERT INTO t (v) VALUES ('r1');
        SELECT count(*) FROM t;
        INSERT INTO t (v) VALUES ('r2') RETURNING v;
        SELECT count(*) FROM t;
        INSERT INTO t (v) VALUES ('r3')
        """;
    await using (var reader = await script.ExecuteReaderAsync())
    {
      Assert.That(await reader.ReadAsync(), Is.True);
      Assert.That(reader.GetInt64(0), Is.EqualTo(22));
      Assert.That(await reader.ReadAsync(), Is.False);
      Assert.That(await reader.NextResultAsync(), Is.True);
      Assert.That(await reader.ReadAsync(), Is.True);
      Assert.That(reader.GetString(0), Is.EqualTo("r2"));
      Assert.That(await reader.NextResultAsync(), Is.True);
      Assert.That(await reader.ReadAsync(), Is.True);
      Assert.That(reader.GetInt64(0), Is.EqualTo(23));
      Assert.That(await reader.NextResultAsync(), Is.False);
      Assert.That(reader.RecordsAffected, Is.EqualTo(3));
    }
    Assert.That(Count(other), Is.EqualTo(24));

    // Closing runs the statements the reader did not reach.
    script.CommandText = "SELECT v FROM t WHERE v = 'r1'; INSERT INTO t (v) VALUES ('c1'); INSERT INTO t (v) VALUES ('c2')";
    var closing = await script.ExecuteReaderAsync();
    Assert.That(await closing.ReadAsync(), Is.True);
    await closing.CloseAsync();
    Assert.That(closing.IsClosed, Is.True);
    Assert.That(Count(other), Is.EqualTo(26));

    // BeginTransactionAsync and CommitAsync.
    await using (var tx = await c.BeginTransactionAsync())
    {
      await c.ExecuteAsync("INSERT INTO t (v) VALUES ('tx')", transaction: tx);
      Assert.That(Count(other), Is.EqualTo(26));
      await tx.CommitAsync();
    }
    Assert.That(Count(other), Is.EqualTo(27));
    // RollbackAsync, and DisposeAsync of a transaction that has not completed.
    await using (var tx = await c.BeginTransactionAsync(IsolationLevel.Snapshot))
    {
      await c.ExecuteAsync("INSERT INTO t (v) VALUES ('rolled back')", transaction: tx);
      await tx.RollbackAsync();
    }
    await using (var tx = await c.BeginTransactionAsync())
      await c.ExecuteAsync("INSERT INTO t (v) VALUES ('disposed')", transaction: tx);
    Assert.That(Count(other), Is.EqualTo(27));

    // Dapper's async methods.
    Assert.That(await c.ExecuteAsync("INSERT INTO t (v) VALUES (@v)", new { v = "dapper" }), Is.EqualTo(1));
    Assert.That(await c.QuerySingleAsync<long>("SELECT count(*) FROM t"), Is.EqualTo(28));
    Assert.That((await c.QueryAsync<string>("SELECT v FROM t WHERE v LIKE 'r%' ORDER BY v")).ToList(), Is.EqualTo(new[] { "r1", "r2", "r3" }));

    // A batch.
    await using var batch = c.CreateBatch();
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "INSERT INTO t (v) VALUES ('b1')" });
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "INSERT INTO t (v) VALUES ('b2'), ('b3')" });
    Assert.That(await batch.ExecuteNonQueryAsync(), Is.EqualTo(3));
    Assert.That(batch.BatchCommands[1].RecordsAffected, Is.EqualTo(2));
    Assert.That(Count(other), Is.EqualTo(31));
    batch.BatchCommands.Clear();
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "SELECT count(*) FROM t" });
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "INSERT INTO t (v) VALUES ('b4')" });
    Assert.That(await batch.ExecuteScalarAsync(), Is.EqualTo(31L));
    batch.BatchCommands.Clear();
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "INSERT INTO t (v) VALUES ('b5')" });
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "SELECT count(*) FROM t" });
    await using (var reader = await batch.ExecuteReaderAsync())
    {
      Assert.That(await reader.ReadAsync(), Is.True);
      Assert.That(reader.GetInt64(0), Is.EqualTo(33));
    }

    // Errors are the synchronous methods' errors.
    v.Value = "n1";
    var sync = Assert.Throws<ZoneTreeSqlException>(() => insert.ExecuteNonQuery());
    var async = Assert.ThrowsAsync<ZoneTreeSqlException>(() => insert.ExecuteNonQueryAsync());
    Assert.That((async.Code, async.Constraint, async.Message), Is.EqualTo((sync.Code, sync.Constraint, sync.Message)));
    await c.CloseAsync();
    Assert.That(c.State, Is.EqualTo(ConnectionState.Closed));
  }

  [Test]
  public async Task RowsWithinABatchReadWithoutWaiting()
  {
    await using var c = Open();
    await using var command = c.CreateCommand();
    command.CommandText = "SELECT value FROM generate_series(1, 1000); SELECT 7";
    await using var reader = await command.ExecuteReaderAsync();
    var waited = 0;
    long sum = 0;
    while (true)
    {
      var read = reader.ReadAsync();
      if (!read.IsCompleted)
        ++waited;
      if (!await read)
        break;
      sum += reader.GetInt64(0);
    }
    Assert.That(sum, Is.EqualTo(500500));
    Assert.That(waited, Is.Zero, "the rows came in the response");
    var next = reader.NextResultAsync();
    Assert.That(next.IsCompletedSuccessfully && next.Result, Is.True, "so did the next result");
    Assert.That(await reader.ReadAsync() && reader.GetInt64(0) == 7, Is.True);
    Assert.That(reader.CloseAsync().IsCompletedSuccessfully, Is.True, "nothing left to run");
  }

  [Test]
  public async Task LargeResultsStreamAsTheReaderReads()
  {
    await using var c = Open("Fetch Size=4096");
    await using var command = c.CreateCommand();
    command.CommandText = "SELECT value, printf('row %d', value) FROM generate_series(1, @n)";
    command.Parameters.AddWithValue("@n", 100_000);
    await using var reader = await command.ExecuteReaderAsync();
    Assert.That(reader.HasRows, Is.True);
    long sum = 0;
    var rows = 0;
    while (await reader.ReadAsync())
    {
      ++rows;
      sum += reader.GetInt64(0);
      if (rows % 25_000 == 0)
        Assert.That(reader.GetString(1), Is.EqualTo($"row {rows}"));
    }
    Assert.That(rows, Is.EqualTo(100_000));
    Assert.That(sum, Is.EqualTo(100_000L * 100_001 / 2));
    // Synchronously too, through a cursor of the same text.
    using var sync = command.ExecuteReader();
    rows = 0;
    while (sync.Read())
      ++rows;
    Assert.That(rows, Is.EqualTo(100_000));
  }

  [Test]
  public void ATokenCancelledBeforeTheCallCancelsTheTask()
  {
    using var c = Open();
    c.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    using var command = c.CreateCommand();
    command.CommandText = "INSERT INTO t VALUES (1)";
    Assert.That(() => command.ExecuteNonQueryAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
    Assert.That(() => command.ExecuteScalarAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
    Assert.That(() => command.ExecuteReaderAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(0), "nothing ran");

    command.CommandText = "SELECT 1; SELECT 2";
    using (var reader = command.ExecuteReader())
    {
      Assert.That(() => reader.ReadAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
      Assert.That(() => reader.NextResultAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
    }

    using var tx = c.BeginTransaction();
    c.Execute("INSERT INTO t VALUES (2)", transaction: tx);
    Assert.That(() => tx.CommitAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
    Assert.That(tx.Connection, Is.SameAs(c), "the transaction stays open");
    tx.Commit();
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(1));
    Assert.That(() => new ZoneTreeSqlClientConnection(ConnectionString).OpenAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
  }
}

/// <summary>ZoneTree.Sql's read-only and cancellation tests (ReadOnlyAndCancelTests.cs), through the server.</summary>
public sealed class ReadOnlyAndCancelTests : AdoNetTestBase
{
  const string Endless = "SELECT count(*) FROM generate_series(1, 9223372036854775807)";

  [Test]
  public void ReadOnlyConnectionSharesTheDatabaseWithAWritingOne()
  {
    using var writer = Open();
    writer.Execute("CREATE TABLE t (x INTEGER)");
    using var reader = Open("Read Only=true");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => reader.Execute("INSERT INTO t VALUES (1)")).Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => reader.Execute("CREATE TABLE u (x INTEGER)")).Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    writer.Execute("INSERT INTO t VALUES (1)");
    Assert.That(reader.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(1));
  }

  [Test]
  public void AnUnknownDatabaseCannotOpen()
  {
    using var c = new ZoneTreeSqlClientConnection($"Server=127.0.0.1;Port={Port};Database=nope");
    var e = Assert.Throws<ZoneTreeSqlException>(c.Open);
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    Assert.That(c.State, Is.EqualTo(ConnectionState.Closed));
    using var nobody = new ZoneTreeSqlClientConnection("Server=127.0.0.1;Port=1;Connect Timeout=5");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(nobody.Open).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
  }

  [Test]
  public async Task CancellingABlockingReaderLeavesBothSessionsUsable()
  {
    using var first = Open();
    using var other = Open();
    using var command = first.CreateCommand();
    command.CommandTimeout = 10;
    var reading = Task.Factory.StartNew(() =>
    {
      // Start a burst of synchronous calls on the shared socket before the blocking read.
      command.CommandText = "SELECT 1";
      for (var i = 0; i < 32; ++i)
        command.ExecuteScalar();
      command.CommandText = Endless;
      using var reader = command.ExecuteReader();
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // Both connections share a socket. Check that the other session can run during the long read.
    var watch = Stopwatch.StartNew();
    try
    {
      while (other.ExecuteScalar<long>("SELECT count(*) FROM zt_sessions() WHERE running AND statement = @sql",
                 new { sql = Endless }) == 0)
      {
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
        await Task.Delay(10);
      }
    }
    finally
    {
      command.Cancel();
    }

    var error = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await reading.WaitAsync(TimeSpan.FromSeconds(5)));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    command.CommandText = "SELECT 7";
    using var next = command.ExecuteReader();
    Assert.That(next.Read(), Is.True);
    Assert.That(next.GetInt64(0), Is.EqualTo(7));
    Assert.That(other.ExecuteScalar<long>("SELECT 9"), Is.EqualTo(9));
  }

  [Test]
  public void CancelInterruptsTheRunningCommand()
  {
    using var c = Open();
    using var command = c.CreateCommand();
    command.CommandText = Endless;
    var task = Task.Run(command.ExecuteScalar);
    var watch = Stopwatch.StartNew();
    while (!task.IsCompleted)
    {
      Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)));
      command.Cancel();
      ((IAsyncResult)task).AsyncWaitHandle.WaitOne(20);
    }
    var e = Assert.Throws<AggregateException>(task.Wait).InnerException as ZoneTreeSqlException;
    Assert.That(e?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    command.CommandText = "SELECT 1";
    Assert.That(command.ExecuteScalar(), Is.EqualTo(1L));
    command.Cancel();
    Assert.That(command.ExecuteScalar(), Is.EqualTo(1L), "a cancel with nothing running cancels nothing");
  }

  [Test]
  public void CancellationTokensInterruptAsyncCommandsAndBatches()
  {
    using var c = Open();
    using var command = c.CreateCommand();
    command.CommandText = Endless;
    using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
    {
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(() => command.ExecuteScalarAsync(cancel.Token));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    }
    using var batch = new ZoneTreeSqlClientBatch(c);
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = Endless });
    using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
    {
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(() => batch.ExecuteScalarAsync(cancel.Token));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    }
    // A token cancelled beforehand runs nothing.
    using (var cancelled = new CancellationTokenSource())
    {
      cancelled.Cancel();
      Assert.That(() => batch.ExecuteNonQueryAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
    }
    Assert.That(c.ExecuteScalar<long>("SELECT 5"), Is.EqualTo(5), "the session goes on");
  }

  [Test]
  public async Task CancellationStopsAReaderWaitingForRows()
  {
    await using var c = Open("Fetch Size=1024");
    await using var command = c.CreateCommand();
    // The rows past the first 50,000 take an endless scan each: the reader waits for the batch after them.
    command.CommandText = "SELECT value, (SELECT count(*) FROM generate_series(1, CASE WHEN value > 50000 THEN 9223372036854775807 ELSE 1 END)) FROM generate_series(1, 100000)";
    await using var reader = await command.ExecuteReaderAsync();
    using var cancel = new CancellationTokenSource();
    var rows = 0;
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () =>
    {
      while (await reader.ReadAsync(cancel.Token))
      {
        // The server computes rows a chunk at a time: the wait starts some rows before the slow ones.
        if (++rows == 40000)
          cancel.CancelAfter(300);
      }
    });
    Assert.That(rows, Is.InRange(40000, 50000));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    await reader.CloseAsync();
    Assert.That(c.ExecuteScalar<long>("SELECT 6"), Is.EqualTo(6), "the session goes on");
  }

  [Test]
  public void CommandTimeoutStopsWorkThatRunsLonger()
  {
    using var c = Open();
    using var command = c.CreateCommand();
    Assert.That(command.CommandTimeout, Is.EqualTo(30));
    Assert.Throws<ArgumentOutOfRangeException>(() => command.CommandTimeout = -1);
    command.CommandText = Endless;
    command.CommandTimeout = 1;
    var watch = Stopwatch.StartNew();
    var e = Assert.Throws<ZoneTreeSqlException>(() => command.ExecuteScalar());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(e.Message, Does.StartWith("timed out"));
    Assert.That(watch.Elapsed, Is.InRange(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20)));

    using var batch = new ZoneTreeSqlClientBatch(c) { Timeout = 1 };
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = Endless });
    e = Assert.Throws<ZoneTreeSqlException>(() => batch.ExecuteScalar());
    Assert.That(e.Message, Does.StartWith("timed out"));
  }
}
