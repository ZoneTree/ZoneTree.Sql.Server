using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// The server stages a result's batches by copying the columns of the engine's chunks. Its batches must be, byte for
/// byte, the ones staging a row at a time through the getters gives, as the server staged them before: for every type,
/// NULLs, values stored out of row and values past LargeValueBytes, in batches of any budget and row limit.
/// </summary>
public sealed class ChunkStagingTests
{
  /// <summary>The server's LargeValueBytes: values past it travel as references.</summary>
  const int Limit = 10_000;

  const int Rows = 5000;

  static readonly long[] Budgets = [1, 37, 1000, 8192, 100_000, 1L << 40];

  static readonly int[] MaxRows = [1, 7, 2048, 64 * 1024];

  ZoneTreeSqlDatabase database;

  ZoneTreeSqlSession reference;

  ServerSession session;

  [SetUp]
  public void Open()
  {
    database = ZoneTreeSqlDatabase.OpenInMemory();
    reference = database.OpenSession();
    var options = new ZoneTreeSqlServerOptions { LargeValueBytes = Limit };
    options.Databases["main"] = database;
    session = new ServerSession(1, new ServerConnection(new ServerCore(options), null), database.OpenSession());
    reference.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, i INTEGER, r REAL, s TEXT, b BLOB, o BOOLEAN, d DECIMAL(12, 2), dt DATE, tm TIME, ts TIMESTAMP, u UUID, j JSON)");
    reference.Execute("BEGIN");
    using (var insert = reference.Prepare("INSERT INTO t VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12)"))
    {
      for (var id = 1; id <= Rows; ++id)
      {
        object[] values =
        [
          id,
          (long)id * 1_000_003 - 7,
          id * 0.25 - 100,
          "text " + id + new string('x', id % 17),
          Enumerable.Range(0, id % 9).Select(k => (byte)(id + k)).ToArray(),
          id % 3 == 0,
          Math.Round(id / 7m, 2),
          new DateOnly(2000, 1, 1).AddDays(id),
          new TimeOnly(id % 24, id % 60, id % 60),
          new DateTime(2020, 1, 1).AddSeconds(id * 37),
          new Guid(id, (short)id, (short)(id >> 3), 1, 2, 3, 4, 5, 6, 7, 8),
          $"{{\"n\":{id}}}",
        ];
        insert.Reset();
        for (var p = 0; p < values.Length; ++p)
        {
          // Column p is NULL every (p + 2)th row, the key never.
          if (p > 0 && id % (p + 2) == 0)
            insert.BindNull(p + 1);
          else
            insert.Bind(p + 1, values[p]);
        }
        insert.Execute();
      }
    }
    reference.Execute("COMMIT");
    // Values inline, out of row (past 4096 bytes) under the limit, and past it, in TEXT and BLOB, beside NULLs.
    reference.Execute("CREATE TABLE v (id INTEGER PRIMARY KEY, s TEXT, b BLOB, n INTEGER)");
    int[] lengths = [0, 10, 4095, 4097, 9_999, Limit, Limit + 1, 50_000];
    for (var id = 1; id <= 3000; ++id)
    {
      var length = id % 50 == 0 ? lengths[id / 50 % lengths.Length] : id % 40;
      var blobLength = id % 70 == 0 ? lengths[id / 70 % lengths.Length] : id % 30;
      reference.Execute("INSERT INTO v VALUES (?1, ?2, ?3, ?4)", id, id % 11 == 0 ? null : new string((char)('a' + id % 26), length),
          id % 13 == 0 ? null : Enumerable.Range(0, blobLength).Select(k => (byte)(k + id)).ToArray(), id);
    }
  }

  [TearDown]
  public async Task Close()
  {
    reference.Dispose();
    await session.CloseAsync();
    database.Dispose();
  }

  enum Fit
  {
    Staged,
    Unfit,
    Held,
  }

  /// <summary>
  /// A result's batches staged a row at a time through the getters, as the server staged them before it copied chunks;
  /// the cursor steps past a row it held with references before the next batch.
  /// </summary>
  static List<string> StageByRows(ZoneTreeSqlStatement statement, long budget, int maxRows, long limit = Limit)
  {
    var batches = new List<string>();
    var batch = new BatchWriter();
    var columns = statement.ColumnCount;
    var hasRow = statement.Step();
    while (hasRow)
    {
      batch.Begin(columns);
      bool more;
      while (true)
      {
        if (StageRow(batch, statement, columns, limit) != Fit.Staged)
        {
          more = true;
          break;
        }
        var full = batch.Rows >= maxRows || batch.Bytes >= budget;
        more = statement.Step();
        if (!more || full)
          break;
      }
      batches.Add(Describe(batch, more));
      if (!more)
        break;
      hasRow = !batch.HasReferences || statement.Step();
    }
    return batches;
  }

  static Fit StageRow(BatchWriter batch, ZoneTreeSqlStatement statement, int columns, long limit)
  {
    for (var c = 0; c < columns; ++c)
    {
      if (statement.GetColumnType(c) is SqlType.Text or SqlType.Blob && statement.GetLength(c) > limit)
        return StageRowWithReferences(batch, statement, columns, limit);
    }
    batch.BeginRow();
    for (var c = 0; c < columns; ++c)
    {
      if (!batch.Add(c, statement.GetValue(c)))
      {
        batch.RollbackRow();
        return Fit.Unfit;
      }
    }
    batch.CommitRow();
    return Fit.Staged;
  }

  static Fit StageRowWithReferences(BatchWriter batch, ZoneTreeSqlStatement statement, int columns, long limit)
  {
    batch.BeginRow();
    for (var c = 0; c < columns; ++c)
    {
      var type = statement.GetColumnType(c);
      long length;
      var fits = type is SqlType.Text or SqlType.Blob && (length = statement.GetLength(c)) > limit
          ? batch.AddReference(c, type, length)
          : batch.Add(c, statement.GetValue(c));
      if (!fits)
      {
        batch.RollbackRow();
        return Fit.Unfit;
      }
    }
    batch.CommitRow();
    return Fit.Held;
  }

  /// <summary>The batches of a result as the server stages them.</summary>
  async Task<List<string>> StageByChunks(ZoneTreeSqlStatement statement, long budget, int maxRows)
  {
    var batches = new List<string>();
    var columns = statement.ColumnCount;
    var hasRow = statement.Step();
    while (hasRow)
    {
      var more = await session.StageAsync(statement, columns, budget, maxRows, default);
      batches.Add(Describe(session.Batch, more));
      if (!more)
        break;
      hasRow = !session.Batch.HasReferences || statement.Step();
    }
    return batches;
  }

  static string Describe(BatchWriter batch, bool more)
  {
    var output = new WireBuffer();
    batch.WriteTo(output);
    return $"{batch.Rows} rows{(more ? ", more" : "")}{(batch.HasReferences ? ", references" : "")}: {Convert.ToHexString(output.WrittenSpan)}";
  }

  async Task AssertStagedAsByRows(string sql, long[] budgets = null, int[] maxRows = null)
  {
    foreach (var budget in budgets ?? Budgets)
    {
      foreach (var max in maxRows ?? MaxRows)
      {
        List<string> expected;
        using (var statement = reference.Prepare(sql))
          expected = StageByRows(statement, budget, max);
        using var copied = session.Sql.Prepare(sql);
        var actual = await StageByChunks(copied, budget, max);
        Assert.That(actual.Count, Is.EqualTo(expected.Count), $"{sql}: batches of {budget} bytes, {max} rows");
        for (var i = 0; i < expected.Count; ++i)
          Assert.That(actual[i], Is.EqualTo(expected[i]), $"{sql}: batch {i} of {budget} bytes, {max} rows");
      }
    }
  }

  [Test]
  public async Task BatchesOfEveryTypeAreTheGettersBatches()
  {
    await AssertStagedAsByRows("SELECT * FROM t");
    // A selection, a sort with a limit, and expressions' own vectors.
    await AssertStagedAsByRows("SELECT * FROM t WHERE id % 3 <> 1");
    await AssertStagedAsByRows("SELECT j, u, ts, tm, dt, d, o, b, s, r, i FROM t ORDER BY s DESC LIMIT 3000 OFFSET 7");
    await AssertStagedAsByRows("SELECT i + 1, r * 2, s || '!', length(b), NOT o, d * 2, ts, u FROM t");
  }

  [Test]
  public async Task NullsBeforeAColumnsFirstValueAreTheGettersBatches()
  {
    // A batch's column has no type while its rows are NULL; its first value gives it one, in the middle of a chunk
    // or of a batch, and in a later chunk.
    await AssertStagedAsByRows("SELECT CASE WHEN id > 100 THEN s END, CASE WHEN id % 1000 > 990 THEN r END, id FROM t");
    await AssertStagedAsByRows("SELECT NULL, s FROM t WHERE id <= 2500 UNION ALL SELECT i, NULL FROM t");
    await AssertStagedAsByRows("SELECT NULL FROM t");
    await AssertStagedAsByRows("SELECT NULL, NULL");
  }

  [Test]
  public async Task ConstantsAndBufferedResultsAreTheGettersBatches()
  {
    await AssertStagedAsByRows("SELECT 7, 2.5, 'x', x'0102', NULL, CAST('2026-01-02' AS DATE)");
    await AssertStagedAsByRows("PRAGMA table_info(t)");
    await AssertStagedAsByRows("VALUES (1, 'a'), (NULL, 'b'), (2.5, NULL)");
  }

  [Test]
  public async Task ReturningRowsAreTheGettersBatches()
  {
    reference.Execute("CREATE TABLE copy (id INTEGER PRIMARY KEY, s TEXT, d DECIMAL(12, 2))");
    foreach (var budget in new long[] { 1, 1000, 1L << 40 })
    {
      const string sql = "INSERT INTO copy SELECT id, s, d FROM t WHERE id <= 3000 RETURNING id, s, d";
      List<string> expected;
      using (var statement = reference.Prepare(sql))
        expected = StageByRows(statement, budget, 64 * 1024);
      reference.Execute("DELETE FROM copy");
      using (var statement = session.Sql.Prepare(sql))
        Assert.That(await StageByChunks(statement, budget, 64 * 1024), Is.EqualTo(expected), $"batches of {budget} bytes");
      reference.Execute("DELETE FROM copy");
    }
  }

  [Test]
  public async Task OutOfRowAndLargeValuesAreTheGettersBatches()
  {
    await AssertStagedAsByRows("SELECT id, s, b, n FROM v");
    await AssertStagedAsByRows("SELECT b, id FROM v WHERE id % 7 <> 3");
    await AssertStagedAsByRows("SELECT s FROM v WHERE length(s) > 4000");
  }

  [Test]
  public void MeasuredBytesAreTheBytesAdded()
  {
    // A batch ends at the row whose bytes reach the budget, which the server finds by measuring the rows before it
    // copies them: the measure must be what the copy adds, row by row.
    string[] queries =
    [
      "SELECT * FROM t",
      "SELECT CASE WHEN id > 100 THEN s END, CASE WHEN id % 1000 > 990 THEN r END, NULL, id FROM t",
      "SELECT id, s, b, n FROM v",
    ];
    var random = new Random(3);
    var rowBytes = new long[2048];
    foreach (var sql in queries)
    {
      using var statement = session.Sql.Prepare(sql);
      var columns = statement.ColumnCount;
      var batch = new BatchWriter();
      batch.Begin(columns);
      var measured = 0;
      while (statement.Step())
      {
        if (batch.Rows > 6000)
          batch.Begin(columns);
        var count = Math.Min(statement.ChunkRows, rowBytes.Length);
        rowBytes.AsSpan().Clear();
        long perRow = 0;
        var limit = count;
        for (var c = 0; c < columns; ++c)
        {
          Assert.That(batch.CanAddRows(c, statement.GetChunkColumn(c), count), Is.True, sql);
          limit = batch.MeasureRows(c, statement.GetChunkColumn(c), limit, long.MaxValue, rowBytes, ref perRow);
        }
        Assert.That(limit, Is.EqualTo(count), sql);
        // Any number of the rows measured, from one.
        var rows = random.Next(1, count + 1);
        var before = batch.Bytes;
        for (var c = 0; c < columns; ++c)
          batch.AddRows(c, statement.GetChunkColumn(c), rows);
        batch.CommitRows(rows);
        Assert.That(batch.Bytes - before, Is.EqualTo(rows * perRow + rowBytes.AsSpan(0, rows).ToArray().Sum()), $"{sql}: {rows} rows after {batch.Rows - rows}");
        statement.Advance(rows - 1);
        ++measured;
      }
      Assert.That(measured, Is.GreaterThan(3), sql);
    }
  }

  [Test]
  public void AtomicBatchesAreTheGettersBatches()
  {
    foreach (var sql in new[] { "SELECT * FROM t", "SELECT CASE WHEN id > 100 THEN s END, id FROM t", "SELECT id, s, b, n FROM v", "SELECT NULL, NULL" })
    {
      // An atomic execution sends every value with its row.
      List<string> expected;
      using (var statement = reference.Prepare(sql))
        expected = StageByRows(statement, long.MaxValue, int.MaxValue, long.MaxValue);
      using var copied = session.Sql.Prepare(sql);
      Assert.That(copied.Step(), Is.True);
      session.StageAll(copied, copied.ColumnCount);
      Assert.That(Describe(session.Batch, more: false), Is.EqualTo(expected.Single()), sql);
    }
  }
}
