using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>The server's meter and its slow-statement log.</summary>
public sealed class MetricsTests : ServerTestBase
{
  ZoneTreeSqlServerOptions options;

  protected override void Configure(ZoneTreeSqlServerOptions options) => this.options = options;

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
    var slow = new ConcurrentQueue<ZoneTreeSqlSlowStatement>();
    options.SlowStatementLog = slow.Enqueue;
    await Session.ExecuteAsync("CREATE TABLE slow_rows (x INTEGER)");
    Assert.That(slow, Is.Empty, "Logging is off by default.");

    // Change the threshold around the same request so the test is independent of query speed.
    const string query = "SELECT 1";
    options.SlowStatementThreshold = TimeSpan.MaxValue;
    await Session.ExecuteScalarAsync(query);
    Assert.That(slow, Is.Empty);

    options.SlowStatementThreshold = TimeSpan.FromTicks(1);
    await Session.ExecuteScalarAsync(query);
    Assert.That(slow, Has.Count.EqualTo(1));
    slow.TryDequeue(out var report);
    Assert.That(report.Sql, Is.EqualTo(query));
    Assert.That(report.Database, Is.EqualTo("main"));
    Assert.That(report.Client, Does.StartWith("127.0.0.1:"));
    Assert.That(report.Duration, Is.GreaterThanOrEqualTo(options.SlowStatementThreshold));
    Assert.That(report.Error, Is.Null);

    // ExecuteAsync discards rows but must still report the statement text.
    const string insert = "INSERT INTO slow_rows VALUES (1)";
    await Session.ExecuteAsync(insert);
    Assert.That(slow.Select(r => r.Sql), Is.EqualTo(new[] { insert }));
  }
}
