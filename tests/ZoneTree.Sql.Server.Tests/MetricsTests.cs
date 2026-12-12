using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>The server's meter and its slow-statement log.</summary>
public sealed class MetricsTests : ServerTestBase
{
  readonly ConcurrentQueue<ZoneTreeSqlSlowStatement> slow = new();

  protected override void Configure(ZoneTreeSqlServerOptions options)
  {
    options.SlowStatementThreshold = TimeSpan.FromMilliseconds(50);
    options.SlowStatementLog = slow.Enqueue;
  }

  [Test]
  public async Task TheMeterCountsStatementsRowsAndErrors()
  {
    var measured = new ConcurrentDictionary<string, long>();
    var errors = new ConcurrentDictionary<string, long>();
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, l) =>
    {
      if (instrument.Meter.Name == ZoneTreeSqlServer.MeterName)
        l.EnableMeasurementEvents(instrument);
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
    {
      measured.AddOrUpdate(instrument.Name, value, (_, v) => v + value);
      foreach (var tag in tags)
      {
        if (tag.Key == "error.code")
          errors.AddOrUpdate((string)tag.Value, value, (_, v) => v + value);
      }
    });
    listener.SetMeasurementEventCallback<double>((instrument, value, _, _) => measured.AddOrUpdate(instrument.Name, 1, (_, v) => v + 1));
    listener.Start();

    await Session.ExecuteAsync("CREATE TABLE t (n INTEGER PRIMARY KEY)");
    await Session.ExecuteAsync("INSERT INTO t SELECT value FROM generate_series(1, 10)");
    Assert.That(await Rows(Session.Prepare("SELECT n FROM t")), Has.Count.EqualTo(10));
    Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync("INSERT INTO t VALUES (1)"));
    listener.RecordObservableInstruments();

    Assert.That(measured["ztsql.server.statements"], Is.GreaterThanOrEqualTo(3));
    Assert.That(measured["ztsql.server.rows.sent"], Is.EqualTo(10));
    Assert.That(measured["ztsql.server.execute.duration"], Is.GreaterThanOrEqualTo(4));
    Assert.That(errors["Constraint"], Is.EqualTo(1));
    Assert.That(measured["ztsql.server.sessions"], Is.EqualTo(1));
    Assert.That(measured["ztsql.server.connections"], Is.EqualTo(1));
  }

  [Test]
  public async Task OpenTransactionsAreObserved()
  {
    using var listener = new MeterListener();
    long transactions = -1;
    double oldest = -1;
    listener.InstrumentPublished = (instrument, l) =>
    {
      if (instrument.Meter.Name == ZoneTreeSqlServer.MeterName)
        l.EnableMeasurementEvents(instrument);
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
    {
      if (instrument.Name == "ztsql.server.transactions")
        transactions = value;
    });
    listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
    {
      if (instrument.Name == "ztsql.server.transactions.oldest.age")
        oldest = value;
    });
    listener.Start();
    await Session.ExecuteAsync("BEGIN");
    await Session.ExecuteAsync("SELECT 1");
    await Task.Delay(30);
    listener.RecordObservableInstruments();
    Assert.That(transactions, Is.EqualTo(1));
    Assert.That(oldest, Is.GreaterThan(0.02));
    await Session.ExecuteAsync("COMMIT");
    listener.RecordObservableInstruments();
    Assert.That(transactions, Is.Zero);
  }

  [Test]
  public async Task SlowStatementsAreReported()
  {
    await Session.ExecuteAsync("SELECT 1");
    Assert.That(slow, Is.Empty);
    // A recursive query steps its rows one at a time, with no parallel or vector shortcut: 200,000 of them take
    // about five times the threshold here (a count of a plain series can finish within it).
    await Session.ExecuteScalarAsync(
        "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 200000) SELECT count(*) FROM c");
    Assert.That(slow, Has.Count.EqualTo(1));
    slow.TryPeek(out var report);
    Assert.That(report.Sql, Does.Contain("WITH RECURSIVE"));
    Assert.That(report.Database, Is.EqualTo("main"));
    Assert.That(report.Client, Does.StartWith("127.0.0.1:"));
    Assert.That(report.Duration, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(50)));
    Assert.That(report.Error, Is.Null);

    // A statement run without its rows (ExecuteAsync, ADO.NET's ExecuteNonQuery) is reported with its text too.
    await Session.ExecuteAsync("CREATE TABLE IF NOT EXISTS slow_rows (x INTEGER)");
    await Session.ExecuteAsync(
        "INSERT INTO slow_rows WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 200000) SELECT x FROM c");
    Assert.That(slow.Select(r => r.Sql), Has.Some.Contains("INSERT INTO slow_rows"));
  }
}
