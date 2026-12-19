using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server.Slt;

/// <summary>
/// Runs sqllogictest files (https://www.sqlite.org/sqllogictest/) through a ZoneTree.Sql.Server in this process,
/// embedded, or both ways at once.
/// </summary>
/// <remarks>
/// <para>
/// Copied from ZoneTree.Sql's tools/ZoneTree.Sql.Slt/SltRunner.cs and kept in its shape, so that a fix ports both
/// ways: the records, the skipif and onlyif rules, the formatting of values, the sort modes and the hashing are the
/// reference's. It differs where the client does: a record runs on an <see cref="Engine"/>, the server's through
/// the native client, and ZoneTree.Sql's internal conversions are reached through <see cref="SqlValue"/>'s public
/// ones, which are the same.
/// </para>
/// <para>
/// Values print as sqllogictest's SQLite driver prints them: by the column's type letter, I as a 64-bit integer,
/// R with three decimals, T as text; NULL as "NULL", an empty string as "(empty)", and characters outside
/// printable ASCII as '@'.
/// </para>
/// </remarks>
public sealed class SltRunner
{
  public sealed class Result
  {
    public int Statements;
    public int Queries;
    public int Passed;
    public int Failed;
    public int Skipped;
    /// <summary>With both engines: records whose embedded result does not match the expected one.</summary>
    public int EmbeddedFailed;
    /// <summary>With both engines: records whose remote result is not the embedded one, byte for byte.</summary>
    public int Differences;
    public readonly List<string> Failures = [];
  }

  public const string EngineName = "zonetree";

  /// <summary>
  /// Records whose expectation is SQLite's alone, by file and record line, with the reason: ZoneTree.Sql follows the
  /// behavior strict SQLite, PostgreSQL and SQL Server share instead. They count as skipped.
  /// </summary>
  static readonly Dictionary<string, string> Deviations = new(StringComparer.Ordinal)
  {
    // Values longer than VARCHAR(16): strict SQLite rejects the type, PostgreSQL and SQL Server the values.
    ["slt_lang_replace.test:37"] = "declared length",
    ["slt_lang_replace.test:41"] = "declared length",
    ["slt_lang_replace.test:57"] = "declared length",
    ["slt_lang_replace.test:61"] = "declared length",
  };

  readonly SltOptions options;
  readonly int maxFailures;

  /// <summary>Records slower than this many milliseconds are reported, or never when 0.</summary>
  public int SlowMilliseconds { get; set; }

  public SltRunner(SltOptions options, int maxFailures = 50)
  {
    this.options = options;
    this.maxFailures = maxFailures;
  }

  public Task<Result> RunFileAsync(string path) => RunAsync(File.ReadAllLines(path), Path.GetFileName(path));

  public async Task<Result> RunAsync(string[] lines, string name)
  {
    var result = new Result();
    // The engine whose results are checked against the expected ones, and with --both the embedded one, whose
    // results the remote ones must equal.
    await using var primary = options.Mode == SltMode.Embedded ? Engine.Embedded(options) : await Engine.RemoteAsync(options);
    await using var embedded = options.Mode == SltMode.Both ? Engine.Embedded(options) : null;
    var dirty = false;
    var hashThreshold = 0;
    var i = 0;
    while (i < lines.Length)
    {
      if (options.StopOnFirst && result.Failed + result.Differences > 0)
        break;
      // Skip blank lines and comments between records.
      if (lines[i].Trim().Length == 0 || lines[i].StartsWith('#'))
      {
        ++i;
        continue;
      }
      var recordLine = i + 1;
      var skip = Deviations.ContainsKey($"{name}:{recordLine}");
      var header = lines[i].Trim();
      while (header.StartsWith("skipif ", StringComparison.Ordinal) || header.StartsWith("onlyif ", StringComparison.Ordinal))
      {
        var engine = header[7..].Trim();
        if (header.StartsWith("skipif", StringComparison.Ordinal) ? engine == EngineName : engine != EngineName && engine != "sqlite")
          skip = true;
        ++i;
        header = lines[i].Trim();
      }
      if (header == "halt")
      {
        if (!skip)
          break;
        ++i;
        continue;
      }
      if (header.StartsWith("hash-threshold", StringComparison.Ordinal))
      {
        hashThreshold = int.Parse(header[14..].Trim(), CultureInfo.InvariantCulture);
        ++i;
        continue;
      }
      ++i;
      var sql = new StringBuilder();
      var expected = new List<string>();
      var isQuery = header.StartsWith("query", StringComparison.Ordinal);
      while (i < lines.Length && lines[i].Trim().Length > 0 && lines[i] != "----")
      {
        sql.AppendLine(lines[i]);
        ++i;
      }
      if (i < lines.Length && lines[i] == "----")
      {
        ++i;
        while (i < lines.Length && lines[i].Trim().Length > 0)
        {
          expected.Add(lines[i]);
          ++i;
        }
      }
      if (skip)
      {
        ++result.Skipped;
        continue;
      }
      var text = sql.ToString().Trim();
      if (header.StartsWith("statement", StringComparison.Ordinal))
      {
        ++result.Statements;
        var expectError = header.Contains("error", StringComparison.Ordinal);
        dirty = true;
        var outcome = await primary.ExecuteAsync(text);
        var error = StatementError(outcome);
        if (expectError == (error != null) && !(error?.StartsWith("CRASH", StringComparison.Ordinal) ?? false))
          ++result.Passed;
        else
          Fail(result, name, recordLine, text, expectError ? "expected an error" : error);
        if (embedded != null)
        {
          var other = await embedded.ExecuteAsync(text);
          var otherError = StatementError(other);
          if (expectError != (otherError != null) || (otherError?.StartsWith("CRASH", StringComparison.Ordinal) ?? false))
            ++result.EmbeddedFailed;
          Compare(result, name, recordLine, text, outcome, other, "nosort");
        }
        continue;
      }
      if (!isQuery)
      {
        Fail(result, name, recordLine, header, "unknown record");
        continue;
      }
      ++result.Queries;
      if (options.Disk && dirty)
      {
        primary.Database.Checkpoint();
        embedded?.Database.Checkpoint();
        dirty = false;
      }
      var parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
      var types = parts.Length > 1 ? parts[1] : "";
      var sort = parts.Length > 2 ? parts[2] : "nosort";
      var started = System.Diagnostics.Stopwatch.GetTimestamp();
      var got = await primary.QueryAsync(text, types, exact: embedded != null);
      var ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
      if (SlowMilliseconds > 0 && ms > SlowMilliseconds)
        Console.WriteLine($"SLOW {ms:N0} ms {name}:{recordLine}: {text.Replace('\n', ' ')}");
      if (got.Error != null)
        Fail(result, name, recordLine, text, got.Error.GetType().Name + ": " + got.Error.Message + Trace(got.Error));
      else
      {
        var actual = Flatten(got.Rows, sort);
        if (Matches(actual, expected, hashThreshold))
          ++result.Passed;
        else
          Fail(result, name, recordLine, text, $"expected {Describe(expected)} but got {Describe(Render(actual, hashThreshold))}");
      }
      if (embedded != null)
      {
        var other = await embedded.QueryAsync(text, types, exact: true);
        if (other.Error != null || !Matches(Flatten(other.Rows, sort), expected, hashThreshold))
          ++result.EmbeddedFailed;
        Compare(result, name, recordLine, text, got, other, sort);
      }
    }
    return result;
  }

  /// <summary>A statement's error as the reference reports it: the message, or CRASH for an exception of another kind.</summary>
  static string StatementError(Outcome outcome) => outcome.Error switch
  {
    null => null,
    ZoneTreeSqlException e => e.Message,
    var e => "CRASH " + e.GetType().Name + ": " + e.Message + Trace(e),
  };

  /// <summary>Where an exception other than an engine's error came from: a bug of the client, the server or the engine.</summary>
  static string Trace(Exception e) => e is ZoneTreeSqlException ? "" : "\n" + e.StackTrace;

  void Fail(Result result, string file, int line, string sql, string message)
  {
    ++result.Failed;
    if (result.Failures.Count < maxFailures)
      result.Failures.Add($"{file}:{line}: {message}\n    {sql.Replace("\n", "\n    ", StringComparison.Ordinal)}");
  }

  /// <summary>Counts and reports a record whose remote outcome is not the embedded one.</summary>
  void Compare(Result result, string file, int line, string sql, Outcome remote, Outcome embedded, string sort)
  {
    var a = remote.Transcript(sort);
    var b = embedded.Transcript(sort);
    var at = 0;
    while (at < a.Count && at < b.Count && a[at] == b[at])
      ++at;
    if (at == a.Count && at == b.Count)
      return;
    ++result.Differences;
    if (result.Failures.Count < maxFailures)
    {
      var remoteLine = at < a.Count ? a[at] : "(nothing)";
      var embeddedLine = at < b.Count ? b[at] : "(nothing)";
      result.Failures.Add($"{file}:{line}: remote differs from embedded at line {at} of {a.Count} and {b.Count}:" +
          $"\n      remote:   {remoteLine}\n      embedded: {embeddedLine}\n    {sql.Replace("\n", "\n    ", StringComparison.Ordinal)}");
    }
  }

  static string Describe(List<string> values) =>
      values.Count <= 12 ? "[" + string.Join(", ", values) + "]" : $"[{values.Count} values: {string.Join(", ", values.Take(12))}, ...]";

  /// <summary>
  /// The value as the reference formats it. Its conversions are ZoneTree.Sql's internal ones; SqlValue's public
  /// ToInt64 and ToDouble are those, and a text's own value converts as the reference converts the text of a value.
  /// </summary>
  internal static string Format(in SqlValue v, char type)
  {
    if (v.IsNull)
      return "NULL";
    switch (type)
    {
      case 'I':
        return v.Type switch
        {
          SqlType.Integer or SqlType.Boolean => v.Int64.ToString(CultureInfo.InvariantCulture),
          SqlType.Real or SqlType.Decimal => v.ToInt64().ToString(CultureInfo.InvariantCulture),
          _ => SqlValue.Text(v.ToString()).ToInt64().ToString(CultureInfo.InvariantCulture),
        };
      case 'R':
        {
          var d = v.Type switch
          {
            SqlType.Real => v.Double,
            SqlType.Integer or SqlType.Boolean => v.Int64,
            SqlType.Decimal => (double)v.DecimalValue,
            _ => SqlValue.Text(v.ToString()).ToDouble(),
          };
          return d.ToString("F3", CultureInfo.InvariantCulture);
        }
      default:
        {
          var s = v.ToString();
          if (s.Length == 0)
            return "(empty)";
          var sb = new StringBuilder(s.Length);
          foreach (var ch in s)
            sb.Append(ch < ' ' || ch > '~' ? '@' : ch);
          return sb.ToString();
        }
    }
  }

  /// <summary>The value exactly, with its type, for comparing the engines: what formatting rounds or masks shows here.</summary>
  internal static string Exact(in SqlValue v)
  {
    if (v.IsNull)
      return "NULL";
    switch (v.Type)
    {
      case SqlType.Real:
        return "real " + v.Double.ToString("R", CultureInfo.InvariantCulture);
      case SqlType.Decimal:
        return "decimal " + v.DecimalValue.ToString(CultureInfo.InvariantCulture);
      case SqlType.Text:
        {
          var s = v.TextValue;
          // Bytes that are not UTF-8 decode alike: compare them as they are.
          return s.Contains('\uFFFD') ? "text x'" + Convert.ToHexString(v.Span) + "'" : "text '" + s + "'";
        }
      case SqlType.Blob:
        return "blob x'" + Convert.ToHexString(v.Span) + "'";
      case SqlType.Uuid:
        return "uuid " + v.Guid.ToString();
      default:
        // INTEGER, BOOLEAN, DATE (day number), TIME and TIMESTAMP (ticks).
        return v.Type.ToString().ToLowerInvariant() + " " + v.Int64.ToString(CultureInfo.InvariantCulture);
    }
  }

  static List<string> Flatten(List<string[]> rows, string sort)
  {
    if (sort == "rowsort")
      rows.Sort((a, b) =>
      {
        for (var i = 0; i < a.Length && i < b.Length; ++i)
        {
          var c = string.CompareOrdinal(a[i], b[i]);
          if (c != 0)
            return c;
        }
        return a.Length.CompareTo(b.Length);
      });
    var values = rows.SelectMany(r => r).ToList();
    if (sort == "valuesort")
      values.Sort(string.CompareOrdinal);
    return values;
  }

  static List<string> Render(List<string> values, int hashThreshold)
  {
    if (hashThreshold > 0 && values.Count > hashThreshold)
      return [$"{values.Count} values hashing to {Hash(values)}"];
    return values;
  }

  static bool Matches(List<string> actual, List<string> expected, int hashThreshold)
  {
    if (expected.Count == 1 && expected[0].Contains(" values hashing to ", StringComparison.Ordinal))
    {
      var parts = expected[0].Split(' ');
      var count = int.Parse(parts[0], CultureInfo.InvariantCulture);
      return actual.Count == count && Hash(actual) == parts[^1];
    }
    // Expected results may list one row per line with values separated by spaces.
    if (expected.Count != actual.Count)
    {
      var split = expected.SelectMany(e => e.Split(' ')).ToList();
      if (split.Count == actual.Count)
        expected = split;
    }
    return actual.SequenceEqual(expected);
  }

  static string Hash(List<string> values)
  {
    var sb = new StringBuilder();
    foreach (var v in values)
      sb.Append(v).Append('\n');
    return Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
  }
}

/// <summary>Which engines a record runs on.</summary>
public enum SltMode
{
  /// <summary>Through the server only.</summary>
  Remote,
  /// <summary>Embedded only, as ZoneTree.Sql's runner runs it.</summary>
  Embedded,
  /// <summary>Through the server and embedded: both must match the expected result, and each other byte for byte.</summary>
  Both,
}

/// <summary>How the runner runs the records.</summary>
public sealed class SltOptions
{
  public SltMode Mode { get; set; }

  /// <summary>unix or tcp (loopback, a port the system chooses).</summary>
  public string Transport { get; set; } = "unix";

  /// <summary>The Unix socket's path; one server listens on it at a time.</summary>
  public string Socket { get; set; }

  /// <summary>
  /// The bytes of rows in a response and in each batch of a cursor stream, or 0 for the server's defaults. A tiny
  /// value sends every result of more than one row through a cursor stream, a batch per row.
  /// </summary>
  public int BatchBytes { get; set; }

  /// <summary>Stops at the first failing record.</summary>
  public bool StopOnFirst { get; set; }

  /// <summary>
  /// The longest TEXT or BLOB value stored in its row (ZTSQL_OUT_OF_ROW_THRESHOLD, as the reference reads it): a
  /// small value runs the corpus over out-of-row values.
  /// </summary>
  public int OutOfRowThreshold { get; set; } = 4096;

  /// <summary>
  /// Databases in a temporary directory, checkpointed before the first query after statements (ZTSQL_SLT_DISK=1, as
  /// the reference reads it): tables then have stored-record estimates, which the planner uses.
  /// </summary>
  public bool Disk { get; set; }

  /// <summary>A fresh database of the options: in memory, or in a directory of its own that <paramref name="directory"/> names.</summary>
  internal ZoneTreeSqlDatabase OpenDatabase(out string directory)
  {
    directory = Disk ? Path.Combine(Path.GetTempPath(), "ztsql-slt-" + Guid.NewGuid().ToString("N")) : null;
    return ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
    {
      InMemory = !Disk,
      DataDirectory = directory,
      // The reference's plain mode: parallel scans only where it forces them, which public options cannot.
      MaxDegreeOfParallelism = 1,
      OutOfRowThreshold = OutOfRowThreshold,
    });
  }
}

/// <summary>A record's result on one engine.</summary>
sealed class Outcome
{
  /// <summary>The exception the record ended with, or null.</summary>
  public Exception Error;

  /// <summary>A query's rows, formatted by the query's type letters.</summary>
  public List<string[]> Rows;

  /// <summary>With exact values asked for: a query's rows, each value with its type and every digit.</summary>
  public List<string> ExactRows;

  /// <summary>A query's columns, or a statement's changes, rowid and transaction state.</summary>
  public string State;

  /// <summary>The outcome as lines to compare: the error, or the state and the exact rows in the order the sort mode keeps.</summary>
  public List<string> Transcript(string sort)
  {
    if (Error != null)
    {
      var detail = Error is ZoneTreeSqlException e ? $"{e.Code} {e.Constraint}" : "crash";
      return [$"error {Error.GetType().Name} {detail}: {Error.Message}"];
    }
    var lines = new List<string> { State };
    if (ExactRows != null)
    {
      var rows = ExactRows;
      // Rows of a query that sqllogictest sorts have no order of their own.
      if (sort != "nosort")
      {
        rows = [.. rows];
        rows.Sort(string.CompareOrdinal);
      }
      lines.AddRange(rows);
    }
    return lines;
  }
}

/// <summary>Where records run: an embedded session, or a session of a server in this process. Each has a fresh database.</summary>
abstract class Engine : IAsyncDisposable
{
  readonly string directory;

  protected Engine(ZoneTreeSqlDatabase database, string directory)
  {
    Database = database;
    this.directory = directory;
  }

  public ZoneTreeSqlDatabase Database { get; }

  public static Engine Embedded(SltOptions options)
  {
    var database = options.OpenDatabase(out var directory);
    return new EmbeddedEngine(database, directory);
  }

  public static async Task<Engine> RemoteAsync(SltOptions options)
  {
    var database = options.OpenDatabase(out var directory);
    try
    {
      return await RemoteEngine.StartAsync(database, directory, options);
    }
    catch
    {
      Cleanup(database, directory);
      throw;
    }
  }

  /// <summary>Runs a statement record's SQL.</summary>
  public abstract ValueTask<Outcome> ExecuteAsync(string sql);

  /// <summary>Runs a query record's SQL; its values formatted by <paramref name="types"/>, and exactly when asked.</summary>
  public abstract ValueTask<Outcome> QueryAsync(string sql, string types, bool exact);

  protected static string State(long changes, long rowid, bool inTransaction) =>
      $"changes {changes}, rowid {rowid}{(inTransaction ? ", in a transaction" : "")}";

  /// <summary>Adds the current row of a statement, as <see cref="SltRunner"/> formats it and exactly.</summary>
  protected static void AddRow(Outcome outcome, int columns, Func<int, SqlValue> value, string types)
  {
    var row = new string[columns];
    StringBuilder exact = outcome.ExactRows != null ? new() : null;
    for (var c = 0; c < columns; ++c)
    {
      var v = value(c);
      row[c] = SltRunner.Format(v, c < types.Length ? types[c] : 'T');
      exact?.Append(c == 0 ? "" : " | ").Append(SltRunner.Exact(v));
    }
    outcome.Rows.Add(row);
    outcome.ExactRows?.Add(exact.ToString());
  }

  protected static string Columns(int count, Func<int, string> name, Func<int, SqlType> type, Func<int, string> declaredType)
  {
    var sb = new StringBuilder("columns");
    for (var c = 0; c < count; ++c)
      sb.Append(c == 0 ? " " : ", ").Append(name(c)).Append(' ').Append(type(c)).Append(' ').Append(declaredType(c) ?? "-");
    return sb.ToString();
  }

  public virtual ValueTask DisposeAsync()
  {
    Cleanup(Database, directory);
    return ValueTask.CompletedTask;
  }

  static void Cleanup(ZoneTreeSqlDatabase database, string directory)
  {
    database.Dispose();
    if (directory != null && Directory.Exists(directory))
      Directory.Delete(directory, true);
  }
}

/// <summary>Records run on an embedded session, as the reference runs them.</summary>
sealed class EmbeddedEngine(ZoneTreeSqlDatabase database, string directory) : Engine(database, directory)
{
  readonly ZoneTreeSqlSession session = database.OpenSession();

  public override ValueTask<Outcome> ExecuteAsync(string sql)
  {
    var outcome = new Outcome();
    try
    {
      var changes = session.Execute(sql);
      outcome.State = State(changes, session.LastInsertRowid, session.InTransaction);
    }
    catch (Exception e)
    {
      outcome.Error = e;
    }
    return ValueTask.FromResult(outcome);
  }

  public override ValueTask<Outcome> QueryAsync(string sql, string types, bool exact)
  {
    var outcome = new Outcome { Rows = [], ExactRows = exact ? [] : null };
    try
    {
      foreach (var s in session.PrepareScript(sql))
      {
        using var _ = s;
        while (s.Step())
          AddRow(outcome, s.ColumnCount, c => s.GetValue(c), types);
        outcome.State = Columns(s.ColumnCount, s.GetName, s.GetColumnType, s.GetDeclaredType);
      }
    }
    catch (Exception e)
    {
      outcome.Error = e;
    }
    return ValueTask.FromResult(outcome);
  }

  public override ValueTask DisposeAsync()
  {
    session.Dispose();
    return base.DisposeAsync();
  }
}

/// <summary>Records run through a server in this process, on a session of the native client.</summary>
sealed class RemoteEngine : Engine
{
  readonly ZoneTreeSqlServer server;
  readonly ZoneTreeSqlClient client;
  readonly ZoneTreeSqlClientSession session;

  RemoteEngine(ZoneTreeSqlDatabase database, string directory, ZoneTreeSqlServer server, ZoneTreeSqlClient client, ZoneTreeSqlClientSession session)
      : base(database, directory)
  {
    this.server = server;
    this.client = client;
    this.session = session;
  }

  public static async Task<Engine> StartAsync(ZoneTreeSqlDatabase database, string directory, SltOptions options)
  {
    var serverOptions = new ZoneTreeSqlServerOptions();
    var unix = options.Transport == "unix";
    if (unix)
    {
      // The last file's server is gone; its socket file may remain.
      File.Delete(options.Socket);
      serverOptions.EndPoints.Add(new UnixDomainSocketEndPoint(options.Socket));
    }
    else
      serverOptions.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    serverOptions.Databases["slt"] = database;
    if (options.BatchBytes > 0)
    {
      serverOptions.FirstBatchBytes = options.BatchBytes;
      serverOptions.StreamBatchBytes = options.BatchBytes;
    }
    var server = await ZoneTreeSqlServer.StartAsync(serverOptions);
    ZoneTreeSqlClient client = null;
    try
    {
      var clientOptions = unix
          ? new ZoneTreeSqlClientOptions { UnixSocket = options.Socket }
          : new ZoneTreeSqlClientOptions { Host = "127.0.0.1", Port = ((IPEndPoint)server.LocalEndPoints[0]).Port };
      client = await ZoneTreeSqlClient.ConnectAsync(clientOptions);
      var session = await client.OpenSessionAsync();
      return new RemoteEngine(database, directory, server, client, session);
    }
    catch
    {
      if (client != null)
        await client.DisposeAsync();
      await server.DisposeAsync();
      throw;
    }
  }

  public override async ValueTask<Outcome> ExecuteAsync(string sql)
  {
    var outcome = new Outcome();
    try
    {
      var changes = await session.ExecuteAsync(sql);
      outcome.State = State(changes, session.LastInsertRowid, session.InTransaction);
    }
    catch (Exception e)
    {
      outcome.Error = e;
    }
    return outcome;
  }

  public override async ValueTask<Outcome> QueryAsync(string sql, string types, bool exact)
  {
    var outcome = new Outcome { Rows = [], ExactRows = exact ? [] : null };
    var s = session.Prepare(sql);
    try
    {
      // The statement steps through the rows of each statement of the text in turn, as the reference's script.
      while (await s.StepAsync())
        AddRow(outcome, s.ColumnCount, s.GetValue, types);
      outcome.State = Columns(s.ColumnCount, s.GetName, s.GetColumnType, s.GetDeclaredType);
    }
    catch (Exception e)
    {
      outcome.Error = e;
    }
    finally
    {
      await s.DisposeAsync();
    }
    return outcome;
  }

  public override async ValueTask DisposeAsync()
  {
    await session.DisposeAsync();
    await client.DisposeAsync();
    await server.DisposeAsync();
    await base.DisposeAsync();
  }
}
