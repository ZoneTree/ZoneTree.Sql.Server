using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace ZoneTree.Sql.Server;

/// <summary>
/// The server's metrics, under the meter <see cref="ZoneTreeSqlServer.MeterName"/>, beside PureGate.Socket's own
/// (connections, bytes, request durations). Nothing is measured until a listener subscribes: the execute path pays
/// one check of <see cref="Enabled"/>.
/// </summary>
sealed class ServerMetrics : IDisposable
{
  readonly Meter meter;
  readonly Histogram<double> executeDuration;
  readonly Counter<long> statements;
  readonly Counter<long> errors;
  readonly Counter<long> rows;

  public ServerMetrics(ServerCore core)
  {
    meter = new Meter(ZoneTreeSqlServer.MeterName, core.ServerVersion);
    executeDuration = meter.CreateHistogram<double>("ztsql.server.execute.duration", "s",
        "The time of each execute request, from its start on the server to its response.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.00005, 0.0001, 0.00025, 0.0005, 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10] });
    statements = meter.CreateCounter<long>("ztsql.server.statements", "{statement}", "Statements run.");
    errors = meter.CreateCounter<long>("ztsql.server.errors", "{error}", "Statements and requests that failed, by error code; conflicts are Busy.");
    rows = meter.CreateCounter<long>("ztsql.server.rows.sent", "{row}", "Result rows sent to clients.");
    meter.CreateObservableUpDownCounter("ztsql.server.connections", () => (long)core.Connections.Count, "{connection}", "Open connections.");
    meter.CreateObservableUpDownCounter("ztsql.server.sessions", () => (long)core.Sessions.Count, "{session}", "Open sessions.");
    meter.CreateObservableUpDownCounter("ztsql.server.transactions", () => OpenTransactions(core), "{transaction}", "Sessions in an explicit transaction.");
    meter.CreateObservableGauge("ztsql.server.transactions.oldest.age", () => OldestTransaction(core), "s",
        "The age of the oldest open transaction: the versions it may read stay until it ends.");
  }

  /// <summary>True while a listener collects any of the instruments recorded per request.</summary>
  public bool Enabled => executeDuration.Enabled || statements.Enabled || errors.Enabled || rows.Enabled;

  /// <summary>Records an execute request: its time, its statements, its rows, and its error if any.</summary>
  public void Executed(long started, int statementCount, long rowCount, ZoneTreeSqlErrorCode? error)
  {
    executeDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
    if (statementCount > 0)
      statements.Add(statementCount);
    if (rowCount > 0)
      rows.Add(rowCount);
    if (error is { } code)
      errors.Add(1, new KeyValuePair<string, object>("error.code", code.ToString()));
  }

  /// <summary>Records rows a cursor stream sent.</summary>
  public void Streamed(long rowCount)
  {
    if (rowCount > 0)
      rows.Add(rowCount);
  }

  static long OpenTransactions(ServerCore core)
  {
    long count = 0;
    foreach (var session in core.Sessions.Values)
    {
      if (session.TransactionSince != 0)
        ++count;
    }
    return count;
  }

  static double OldestTransaction(ServerCore core)
  {
    long oldest = 0;
    foreach (var session in core.Sessions.Values)
    {
      var since = session.TransactionSince;
      if (since != 0 && (oldest == 0 || since < oldest))
        oldest = since;
    }
    return oldest == 0 ? 0 : Stopwatch.GetElapsedTime(oldest).TotalSeconds;
  }

  public void Dispose() => meter.Dispose();
}

/// <summary>A statement that ran longer than <see cref="ZoneTreeSqlServerOptions.SlowStatementThreshold"/>.</summary>
/// <param name="SessionId">The session's id, as the administrator's session list shows it.</param>
/// <param name="User">The connection's user; null without users.</param>
/// <param name="Client">The client's address, as <c>host:port</c> over TCP; null over a Unix socket.</param>
/// <param name="Database">The session's database.</param>
/// <param name="Sql">The text of the request's first statement.</param>
/// <param name="Duration">The request's time on the server.</param>
/// <param name="Statements">The statements the request ran.</param>
/// <param name="Rows">The result rows the request sent.</param>
/// <param name="Error">The error it ended with, if any.</param>
public sealed record ZoneTreeSqlSlowStatement(long SessionId, string User, string Client, string Database, string Sql, TimeSpan Duration,
    int Statements, long Rows, ZoneTreeSqlErrorCode? Error);
