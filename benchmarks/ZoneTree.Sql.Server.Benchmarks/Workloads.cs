using ZoneTree.Sql.Client;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server.Benchmarks;

/// <summary>
/// The workloads, each run through the server (the native client) and embedded (ZoneTree.Sql's native API), on
/// the same data. An operation returns the rows it read or wrote, which the checksum and the row rates count.
/// </summary>
static class Workloads
{
  public static readonly string[] All = ["point", "range", "insert", "update", "transfer", "bulk", "scan"];

  public const int Accounts = 1000;
  public const int BulkRows = 1000;

  /// <summary>The data every run starts from: <paramref name="rows"/> rows of bench, and the accounts.</summary>
  public static void Load(ZoneTreeSqlDatabase database, int rows)
  {
    using var session = database.OpenSession();
    session.Execute("""
        CREATE TABLE bench (id INTEGER PRIMARY KEY, k INTEGER NOT NULL, name TEXT NOT NULL, score REAL NOT NULL, created TIMESTAMP NOT NULL);
        CREATE INDEX bench_k ON bench (k);
        CREATE TABLE bench_ins (id INTEGER PRIMARY KEY, k INTEGER NOT NULL, name TEXT NOT NULL, score REAL NOT NULL, created TIMESTAMP NOT NULL);
        CREATE TABLE accounts (id INTEGER PRIMARY KEY, balance INTEGER NOT NULL);
        """);
    session.BeginTransaction();
    using (var insert = session.Prepare("INSERT INTO bench (id, k, name, score, created) VALUES (?1, ?2, ?3, ?4, ?5)"))
    {
      var start = new DateTime(2026, 1, 1);
      for (var i = 1; i <= rows; ++i)
      {
        insert.Reset();
        insert.Bind(1, (long)i);
        insert.Bind(2, (long)(i * 7919L % rows));
        insert.Bind(3, $"name {i:D8} of the benchmark table");
        insert.Bind(4, i * 0.25);
        insert.Bind(5, start.AddSeconds(i));
        insert.Execute();
      }
    }
    using (var insert = session.Prepare("INSERT INTO accounts (id, balance) VALUES (?1, 1000000)"))
    {
      for (var i = 1; i <= Accounts; ++i)
      {
        insert.Reset();
        insert.Bind(1, (long)i);
        insert.Execute();
      }
    }
    session.Commit();
    database.Checkpoint();
  }

  /// <summary>A worker's statements on the server, prepared once.</summary>
  public sealed class Remote
  {
    readonly string workload;
    readonly int rows;
    readonly ZoneTreeSqlClientSession session;
    readonly ZoneTreeSqlClientStatement statement;
    readonly ZoneTreeSqlClientStatementBatch batch;
    long next;

    public Remote(string workload, int rows, ZoneTreeSqlClientSession session, int worker)
    {
      this.workload = workload;
      this.rows = rows;
      this.session = session;
      next = worker * 1_000_000_000L;
      switch (workload)
      {
        case "point":
          statement = session.Prepare("SELECT name, score, created FROM bench WHERE id = ?1");
          break;
        case "range":
          statement = session.Prepare("SELECT id, name FROM bench WHERE k >= ?1 ORDER BY k LIMIT 50");
          break;
        case "insert":
          statement = session.Prepare("INSERT INTO bench_ins (k, name, score, created) VALUES (?1, ?2, ?3, ?4)");
          break;
        case "update":
          statement = session.Prepare("UPDATE bench SET score = ?2 WHERE id = ?1");
          break;
        case "transfer":
          batch = session.CreateBatch();
          batch.Atomic = true;
          batch.MaxAttempts = 1000;
          batch.Add("UPDATE accounts SET balance = balance - ?2 WHERE id = ?1");
          batch.Add("UPDATE accounts SET balance = balance + ?2 WHERE id = ?1");
          break;
        case "bulk":
          batch = session.CreateBatch();
          batch.Add("BEGIN");
          for (var i = 0; i < BulkRows; ++i)
            batch.Add("INSERT INTO bench_ins (k, name, score, created) VALUES (?1, ?2, ?3, ?4)");
          batch.Add("COMMIT");
          break;
        case "scan":
          statement = session.Prepare("SELECT id, k, name, score, created FROM bench");
          break;
        default:
          throw new ArgumentException($"Unknown workload {workload}.");
      }
    }

    public async ValueTask<long> RunAsync(Random random)
    {
      switch (workload)
      {
        case "point":
          {
            statement.Bind(1, (long)random.Next(1, rows + 1));
            long read = 0;
            while (await statement.StepAsync().ConfigureAwait(false))
              read += statement.GetUtf8(0).Length > 0 ? 1 : 0;
            await statement.ResetAsync().ConfigureAwait(false);
            return read;
          }
        case "range":
          {
            statement.Bind(1, (long)random.Next(0, rows));
            long read = 0;
            while (await statement.StepAsync().ConfigureAwait(false))
              ++read;
            await statement.ResetAsync().ConfigureAwait(false);
            return read;
          }
        case "insert":
          BindRow(statement, ++next);
          return await statement.ExecuteAsync().ConfigureAwait(false);
        case "update":
          statement.Bind(1, (long)random.Next(1, rows + 1));
          statement.Bind(2, random.NextDouble());
          return await statement.ExecuteAsync().ConfigureAwait(false);
        case "transfer":
          {
            var from = random.Next(1, Accounts + 1);
            var to = random.Next(1, Accounts + 1);
            var amount = random.Next(1, 100);
            batch.Statements[0].Bind(1, (long)from);
            batch.Statements[0].Bind(2, (long)amount);
            batch.Statements[1].Bind(1, (long)to);
            batch.Statements[1].Bind(2, (long)amount);
            return await batch.ExecuteAsync().ConfigureAwait(false);
          }
        case "bulk":
          for (var i = 1; i <= BulkRows; ++i)
            BindRow(batch.Statements[i], ++next);
          return await batch.ExecuteAsync().ConfigureAwait(false);
        default:
          {
            long read = 0;
            while (await statement.StepAsync().ConfigureAwait(false))
              read += statement.GetInt64(0) > 0 ? 1 : 0;
            await statement.ResetAsync().ConfigureAwait(false);
            return read;
          }
      }
    }

    static void BindRow(ZoneTreeSqlClientStatement statement, long n)
    {
      statement.Bind(1, n);
      statement.Bind(2, "inserted row of the benchmark");
      statement.Bind(3, n * 0.5);
      statement.Bind(4, new DateTime(2026, 6, 1).AddTicks(n));
    }
  }

  /// <summary>The same work on an embedded session.</summary>
  public sealed class Embedded : IDisposable
  {
    readonly string workload;
    readonly int rows;
    readonly ZoneTreeSqlSession session;
    readonly ZoneTreeSqlStatement statement;
    readonly ZoneTreeSqlStatement second;
    readonly Func<ZoneTreeSqlSession, long> transfer;
    long next;
    long from, to, amount;
    static readonly byte[] InsertedName = "inserted row of the benchmark"u8.ToArray();

    public Embedded(string workload, int rows, ZoneTreeSqlDatabase database, int worker)
    {
      this.workload = workload;
      this.rows = rows;
      session = database.OpenSession();
      next = worker * 1_000_000_000L;
      switch (workload)
      {
        case "point":
          statement = session.Prepare("SELECT name, score, created FROM bench WHERE id = ?1");
          break;
        case "range":
          statement = session.Prepare("SELECT id, name FROM bench WHERE k >= ?1 ORDER BY k LIMIT 50");
          break;
        case "insert":
        case "bulk":
          statement = session.Prepare("INSERT INTO bench_ins (k, name, score, created) VALUES (?1, ?2, ?3, ?4)");
          break;
        case "update":
          statement = session.Prepare("UPDATE bench SET score = ?2 WHERE id = ?1");
          break;
        case "transfer":
          statement = session.Prepare("UPDATE accounts SET balance = balance - ?2 WHERE id = ?1");
          second = session.Prepare("UPDATE accounts SET balance = balance + ?2 WHERE id = ?1");
          transfer = Transfer;
          break;
        case "scan":
          statement = session.Prepare("SELECT id, k, name, score, created FROM bench");
          break;
        default:
          throw new ArgumentException($"Unknown workload {workload}.");
      }
    }

    long Transfer(ZoneTreeSqlSession s)
    {
      statement.Reset();
      statement.Bind(1, from);
      statement.Bind(2, amount);
      var changed = statement.Execute();
      second.Reset();
      second.Bind(1, to);
      second.Bind(2, amount);
      return changed + second.Execute();
    }

    public long Run(Random random)
    {
      switch (workload)
      {
        case "point":
          {
            statement.Reset();
            statement.Bind(1, (long)random.Next(1, rows + 1));
            long read = 0;
            while (statement.Step())
              read += statement.GetUtf8(0).Length > 0 ? 1 : 0;
            return read;
          }
        case "range":
          {
            statement.Reset();
            statement.Bind(1, (long)random.Next(0, rows));
            long read = 0;
            while (statement.Step())
              ++read;
            return read;
          }
        case "insert":
          BindRow(statement, ++next);
          return statement.Execute();
        case "update":
          statement.Reset();
          statement.Bind(1, (long)random.Next(1, rows + 1));
          statement.Bind(2, random.NextDouble());
          return statement.Execute();
        case "transfer":
          from = random.Next(1, Accounts + 1);
          to = random.Next(1, Accounts + 1);
          amount = random.Next(1, 100);
          return session.Execute(transfer, 1000);
        case "bulk":
          {
            session.BeginTransaction();
            long written = 0;
            for (var i = 0; i < BulkRows; ++i)
            {
              BindRow(statement, ++next);
              written += statement.Execute();
            }
            session.Commit();
            return written;
          }
        default:
          {
            statement.Reset();
            long read = 0;
            while (statement.Step())
              read += statement.GetInt64(0) > 0 ? 1 : 0;
            return read;
          }
      }
    }

    static void BindRow(ZoneTreeSqlStatement statement, long n)
    {
      statement.Reset();
      statement.Bind(1, n);
      statement.Bind(2, SqlValue.Text(InsertedName));
      statement.Bind(3, n * 0.5);
      statement.Bind(4, new DateTime(2026, 6, 1).AddTicks(n));
    }

    public void Dispose()
    {
      statement?.Dispose();
      second?.Dispose();
      session.Dispose();
    }
  }
}

/// <summary>
/// Latencies in a log-linear histogram: 16 sub-buckets per power of two of nanoseconds, so a percentile is within
/// about 6% and recording allocates nothing.
/// </summary>
sealed class Histogram
{
  const int SubBits = 4;
  readonly long[] counts = new long[64 << SubBits];

  public long Count { get; private set; }

  public void Record(long nanoseconds)
  {
    if (nanoseconds < 1)
      nanoseconds = 1;
    var exponent = 63 - (int)long.LeadingZeroCount(nanoseconds);
    var sub = (int)(exponent <= SubBits ? nanoseconds & ((1 << SubBits) - 1) : (nanoseconds >> (exponent - SubBits)) & ((1 << SubBits) - 1));
    ++counts[(exponent << SubBits) | sub];
    ++Count;
  }

  public void Add(Histogram other)
  {
    for (var i = 0; i < counts.Length; ++i)
      counts[i] += other.counts[i];
    Count += other.Count;
  }

  /// <summary>The value at a percentile, in microseconds.</summary>
  public double Percentile(double percentile)
  {
    if (Count == 0)
      return 0;
    var target = (long)Math.Ceiling(Count * percentile / 100.0);
    long seen = 0;
    for (var i = 0; i < counts.Length; ++i)
    {
      seen += counts[i];
      if (seen >= target)
      {
        var exponent = i >> SubBits;
        var sub = i & ((1 << SubBits) - 1);
        double value = exponent <= SubBits ? sub : (1L << exponent) + ((long)sub << (exponent - SubBits));
        return value / 1000.0;
      }
    }
    return 0;
  }
}
