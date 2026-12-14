using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MySqlConnector;
using Npgsql;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Query;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
var phase = args[0];
var engine = args[1];
var sample = args[2];
int port = int.Parse(args[3]);
var password = Environment.GetEnvironmentVariable("BENCH_PASSWORD") ?? throw new ArgumentException("Missing BENCH_PASSWORD");
var queries = Query.All.Where(q => q.Database == sample).ToArray();
if (queries.Length == 0 || phase is not ("check" or "warm" or "readers"))
  throw new ArgumentException("Expected check, warm or readers and a sample database name.");

DbConnection Connect(int worker)
{
  // Unique application names give each ZoneTree session a distinct TCP connection.
  string common = $"Port={port};Password={password};Pooling=false;Application Name=bench{worker}";
  DbConnection connection = engine switch
  {
    "zonetree" => new ZoneTreeSqlClientConnection($"Server=127.0.0.1;Database=main;User=bench;{common}"),
    "postgres" => new NpgsqlConnection($"Host=127.0.0.1;Database=postgres;Username=bench;SSL Mode=Disable;{common}"),
    "mysql" => new MySqlConnection($"Server=127.0.0.1;Database=bench;User ID=root;SSL Mode=Disabled;AllowPublicKeyRetrieval=True;{common}"),
    _ => throw new ArgumentException(engine),
  };
  connection.Open();
  if (engine == "mysql")
  {
    // AVG(integer) otherwise rounds to four places before the driver sees the result.
    using var command = connection.CreateCommand();
    command.CommandText = "SET SESSION div_precision_increment=10";
    command.ExecuteNonQuery();
  }
  return connection;
}

if (phase == "readers")
{
  Console.WriteLine("query,engine,readers,executions,median_us,p95_us,queries_per_second");
  foreach (var query in queries.Where(q => q.Representative))
    foreach (var count in new[] { 1, 2, 4, 8, 16, 20 })
      Readers(query, count);
  return;
}

Console.WriteLine(phase == "check"
  ? "query,mode,input,rows,sha256"
  : "query,mode,engine,executions,median_us,p95_us,queries_per_second");
using var db = Connect(0);
foreach (var query in queries)
{
  foreach (var prepared in new[] { true, false })
  {
    var mode = prepared ? "prepared" : "adhoc";
    using var run = new Execution(db, query, engine, prepared);
    for (int i = 0; i < query.Inputs.Length; ++i)
    {
      if (phase == "check")
      {
        var rows = new List<string>();
        run.Read(i, rows);
        if ((rows.Count == 0) != (query.Id == "S2"))
          throw new InvalidOperationException($"Unexpected row count for {query.Id} input {i}");
        if (!query.Ordered)
          rows.Sort(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var row in rows)
          hash.AppendData(Encoding.UTF8.GetBytes(row + "\n"));
        Console.WriteLine($"{query.Id},{mode},{i},{rows.Count},{Convert.ToHexString(hash.GetHashAndReset())}");
      }
      else
        run.Read(i);
    }
    if (phase == "check")
      continue;
    var times = new long[Math.Min(4096, query.Trials)];
    for (int i = 0; i < times.Length; ++i)
    {
      int input = i % query.Inputs.Length;
      long start = Stopwatch.GetTimestamp();
      run.Read(input);
      times[i] = Stopwatch.GetTimestamp() - start;
    }
    Report($"{query.Id},{mode},{engine}", times, times.Sum());
  }
}

static void Report(string key, long[] times, long ticks)
{
  Array.Sort(times);
  double Percentile(double p) =>
    times[(int)Math.Ceiling(p * times.Length) - 1] * 1_000_000.0 / Stopwatch.Frequency;
  double rate = times.Length * (double)Stopwatch.Frequency / ticks;
  Console.WriteLine($"{key},{times.Length},{Percentile(0.5):F3},{Percentile(0.95):F3},{rate:F1}");
}

void Readers(Query query, int count)
{
  using var gate = new Barrier(count);
  var started = new long[count];
  var finished = new long[count];
  var connections = new DbConnection[count];
  var runs = new Execution[count];
  var errors = new Exception[count];
  const int trials = 5000;
  var times = new long[trials * count];
  try
  {
    for (int i = 0; i < count; ++i)
    {
      connections[i] = Connect(i);
      runs[i] = new Execution(connections[i], query, engine, true);
      for (int k = 0; k < query.Inputs.Length; ++k)
        runs[i].Read(k);
    }
    var threads = Enumerable.Range(0, count).Select(i => new Thread(() =>
    {
      gate.SignalAndWait();
      try
      {
        started[i] = Stopwatch.GetTimestamp();
        for (int k = 0; k < trials; ++k)
        {
          int input = (k + i) % query.Inputs.Length;
          long start = Stopwatch.GetTimestamp();
          runs[i].Read(input);
          times[i * trials + k] = Stopwatch.GetTimestamp() - start;
        }
        finished[i] = Stopwatch.GetTimestamp();
      }
      catch (Exception e)
      {
        errors[i] = e;
      }
    })).ToArray();
    foreach (var thread in threads)
      thread.Start();
    foreach (var thread in threads)
      thread.Join();
    if (errors.Any(e => e != null))
      throw new AggregateException(errors.Where(e => e != null));
    Report($"{query.Id},{engine},{count}", times, finished.Max() - started.Min());
  }
  finally
  {
    foreach (var run in runs)
      run?.Dispose();
    foreach (var connection in connections)
      connection?.Dispose();
  }
}

sealed class Execution : IDisposable
{
  readonly DbConnection db;
  readonly Query query;
  readonly string[] literals;
  readonly DbCommand prepared;

  public Execution(DbConnection db, Query query, string engine, bool prepare)
  {
    this.db = db;
    this.query = query;
    string Adapt(string sql) => engine switch
    {
      "postgres" => sql.Replace(" AS REAL)", " AS DOUBLE PRECISION)").Replace("?1", "$1").Replace("?2", "$2"),
      "mysql" => sql.Replace(" AS REAL)", " AS DOUBLE)").Replace('"', (char)96)
        .Replace("?1", "@p1").Replace("?2", "@p2"),
      _ => sql,
    };
    if (!prepare)
    {
      literals = query.Literals.Select(Adapt).ToArray();
      return;
    }
    prepared = db.CreateCommand();
    prepared.CommandText = Adapt(query.Sql);
    for (int i = 0; i < query.Inputs[0].Length; ++i)
    {
      var parameter = prepared.CreateParameter();
      if (engine == "mysql")
        parameter.ParameterName = $"@p{i + 1}";
      parameter.Value = query.Inputs[0][i];
      prepared.Parameters.Add(parameter);
    }
    prepared.Prepare();
  }

  public void Read(int input, List<string> rows = null)
  {
    using var literal = prepared == null ? db.CreateCommand() : null;
    if (literal != null)
      literal.CommandText = literals[input];
    else
      for (int i = 0; i < query.Inputs[input].Length; ++i)
        prepared.Parameters[i].Value = query.Inputs[input][i];
    using var reader = (prepared ?? literal).ExecuteReader();
    var row = rows != null ? new StringBuilder() : null;
    int fields = reader.FieldCount;
    while (reader.Read())
    {
      for (int i = 0; i < fields; ++i)
      {
        var value = reader.GetValue(i);
        if (row != null)
          row.Append(Canonical(value)).Append('|');
      }
      if (row != null)
      {
        rows.Add(row.ToString());
        row.Clear();
      }
    }
  }

  // Distinguish SQL NULL, strings and numbers. Drivers return different CLR types
  // for DATE, SUM and AVG. Preserve field boundaries even in multi-line text.
  static string Canonical(object value) => value switch
  {
    DBNull => "null",
    string s => "s" + Convert.ToBase64String(Encoding.UTF8.GetBytes(s)),
    byte[] b => "b" + Convert.ToBase64String(b),
    DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff"),
    DateOnly d => d.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd HH:mm:ss.ffffff"),
    _ => Convert.ToDecimal(value).ToString("0.######"),
  };

  public void Dispose() => prepared?.Dispose();
}
