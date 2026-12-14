using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Client;

/// <summary>
/// Reads the results of a command's statements, one result set per statement that returns columns, as
/// ZoneTree.Sql's <see cref="ZoneTreeSqlDataReader"/> does. Rows arrive in batches: within a batch,
/// <see cref="ReadAsync(CancellationToken)"/> completes at once; the rest of a large result streams from the
/// server as the reader reads. Text getters can read UTF-8 in place through
/// GetFieldValue&lt;ReadOnlyMemory&lt;byte&gt;&gt;.
/// </summary>
public sealed class ZoneTreeSqlClientDataReader : DbDataReader
{
  static readonly Task<bool> TrueTask = Task.FromResult(true);

  static readonly Task<bool> FalseTask = Task.FromResult(false);

  readonly ZoneTreeSqlClientConnection connection;

  readonly ZoneTreeSqlClientCommand command;

  readonly ZoneTreeSqlClientBatch batch;

  readonly ClientExecution execution;

  readonly CommandBehavior behavior;

  // The execution is on a result set: a statement's result with columns.
  bool current;

  bool hasRows;

  bool closed;

  int recordsAffected = -1;

  // The current result's changes count in recordsAffected already.
  bool counted;

  /// <summary>Creates a reader over an execution set up to run; <see cref="StartAsync"/> runs it to its first result set.</summary>
  internal ZoneTreeSqlClientDataReader(ZoneTreeSqlClientConnection connection, ZoneTreeSqlClientCommand command, ZoneTreeSqlClientBatch batch,
      ClientExecution execution, CommandBehavior behavior)
  {
    this.connection = connection;
    this.command = command;
    this.batch = batch;
    this.execution = execution;
    this.behavior = behavior;
  }

  /// <summary>Sends the statements and moves to the first result set; a failure closes the reader.</summary>
  internal async Task StartAsync(CancellationToken cancellationToken, bool synchronous = false)
  {
    var token = connection.Begin(cancellationToken, out var registration);
    try
    {
      await execution.StartAsync(token, synchronous).ConfigureAwait(false);
      await AdvanceAsync(token).ConfigureAwait(false);
    }
    catch (Exception e)
    {
      closed = true;
      current = false;
      await execution.CloseAsync().ConfigureAwait(false);
      await EndCloseAsync().ConfigureAwait(false);
      if (e is OperationCanceledException cancelled && token.IsCancellationRequested)
        throw ZoneTreeSqlClientConnection.Interrupted(cancelled);
      throw;
    }
    finally
    {
      registration.Dispose();
    }
  }

  /// <summary>Moves to the next result with columns; the changes of the statements on the way count.</summary>
  async ValueTask<bool> AdvanceAsync(CancellationToken token)
  {
    current = false;
    hasRows = false;
    while (await execution.NextResultAsync(token).ConfigureAwait(false))
    {
      counted = false;
      if (execution.Columns.Length == 0)
      {
        // A statement without columns, or a PRAGMA that sets a value: not a result set.
        Count();
        continue;
      }
      current = true;
      hasRows = execution.ResultHasRows;
      // An INSERT, UPDATE or DELETE with RETURNING counts when the reader reaches it, unless its rows go on in
      // a stream, whose end brings its changes.
      Count();
      return true;
    }
    return false;
  }

  void Count()
  {
    if (counted || !execution.IsDml)
      return;
    counted = true;
    recordsAffected = (recordsAffected < 0 ? 0 : recordsAffected) + (int)execution.Changes;
  }

  /// <summary>Moves to the next row of the current result set; false after the last. Blocks while a batch of rows comes.</summary>
  public override bool Read()
  {
    if (!current)
      return false;
    var token = connection.CancelToken;
    var read = execution.ReadAsync(token);
    bool row;
    try
    {
      row = read.IsCompletedSuccessfully ? read.Result : read.AsTask().GetAwaiter().GetResult();
    }
    catch (OperationCanceledException e) when (token.IsCancellationRequested)
    {
      throw ZoneTreeSqlClientConnection.Interrupted(e);
    }
    if (!row)
      Count();
    return row;
  }

  /// <summary>
  /// Moves to the next row as <see cref="Read"/> does. Within a batch of rows it returns a completed task; the next
  /// batch of a large result comes from the server without holding the thread. A token cancelled before the call
  /// cancels the task; cancelled while a batch comes, it stops the read with <see cref="ZoneTreeSqlErrorCode.Interrupt"/>.
  /// </summary>
  public override Task<bool> ReadAsync(CancellationToken cancellationToken)
  {
    if (cancellationToken.IsCancellationRequested)
      return Task.FromCanceled<bool>(cancellationToken);
    if (!current)
      return FalseTask;
    var token = connection.CancelToken;
    var read = execution.ReadAsync(token);
    if (!read.IsCompletedSuccessfully)
      return ReadSlowAsync(read, token, cancellationToken);
    if (read.Result)
      return TrueTask;
    Count();
    return FalseTask;
  }

  async Task<bool> ReadSlowAsync(ValueTask<bool> read, CancellationToken token, CancellationToken cancellationToken)
  {
    using var registration = connection.Link(cancellationToken);
    try
    {
      if (await read.ConfigureAwait(false))
        return true;
    }
    catch (OperationCanceledException e) when (token.IsCancellationRequested)
    {
      throw ZoneTreeSqlClientConnection.Interrupted(e);
    }
    Count();
    return false;
  }

  /// <summary>
  /// Moves to the next statement that returns rows; the statements before it run on the way. Rows of the current
  /// result set that were not read are not fetched.
  /// </summary>
  public override bool NextResult() => NextResultCoreAsync(CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>
  /// Moves to the next statement that returns rows as <see cref="NextResult"/> does, without holding the thread
  /// while the server works. When the result is in hand, it completes synchronously. A token cancelled before the
  /// call cancels the task.
  /// </summary>
  public override Task<bool> NextResultAsync(CancellationToken cancellationToken) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<bool>(cancellationToken) : NextResultCoreAsync(cancellationToken);

  async Task<bool> NextResultCoreAsync(CancellationToken cancellationToken)
  {
    if (closed)
      return false;
    var token = connection.Begin(cancellationToken, out var registration);
    try
    {
      return await AdvanceAsync(token).ConfigureAwait(false);
    }
    catch (OperationCanceledException e) when (token.IsCancellationRequested)
    {
      await execution.CloseAsync().ConfigureAwait(false);
      throw ZoneTreeSqlClientConnection.Interrupted(e);
    }
    finally
    {
      registration.Dispose();
    }
  }

  /// <inheritdoc/>
  public override int Depth => 0;

  /// <inheritdoc/>
  public override bool IsClosed => closed;

  /// <summary>
  /// The rows the INSERT, UPDATE and DELETE statements the reader has passed changed, or -1 when it has passed
  /// none. Statements that <see cref="Close"/> runs are not counted.
  /// </summary>
  public override int RecordsAffected => recordsAffected;

  /// <inheritdoc/>
  public override bool HasRows => hasRows;

  /// <inheritdoc/>
  public override int FieldCount => current ? execution.Columns.Length : 0;

  /// <inheritdoc/>
  public override object this[int ordinal] => GetValue(ordinal);

  /// <inheritdoc/>
  public override object this[string name] => GetValue(GetOrdinal(name));

  ClientExecution Current => current ? execution : throw new InvalidOperationException("No result set is open.");

  /// <summary>The execution on a row, for a column of the result set.</summary>
  ClientExecution Row(int ordinal)
  {
    var e = Current;
    if ((uint)ordinal >= (uint)e.Columns.Length)
      throw new IndexOutOfRangeException($"no column {ordinal}");
    if (e.Row < 0 || e.Row >= e.Batch.Rows)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "no current row");
    return e;
  }

  /// <inheritdoc/>
  public override string GetName(int ordinal) => Current.Columns[ordinal].Name;

  /// <summary>
  /// The ordinal of a column by name: an exact match first, then one without regard to case.
  /// Throws <see cref="IndexOutOfRangeException"/> when none matches.
  /// </summary>
  public override int GetOrdinal(string name)
  {
    var columns = Current.Columns;
    for (var i = 0; i < columns.Length; ++i)
    {
      if (string.Equals(columns[i].Name, name, StringComparison.Ordinal))
        return i;
    }
    for (var i = 0; i < columns.Length; ++i)
    {
      if (string.Equals(columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
        return i;
    }
    throw new IndexOutOfRangeException($"no column named {name}");
  }

  /// <summary>
  /// The declared type of a column read from a table, as its CREATE TABLE wrote it; otherwise the
  /// name of the column's type.
  /// </summary>
  public override string GetDataTypeName(int ordinal)
  {
    var column = Current.Columns[ordinal];
    return column.DeclaredType ?? column.Type.Declared();
  }

  /// <summary>
  /// The .NET type <see cref="GetValue"/> returns for a column: long, double, string, byte[], bool,
  /// decimal, DateOnly, TimeOnly, DateTime or Guid, by its SQL type.
  /// </summary>
  [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
  public override Type GetFieldType(int ordinal) => Current.Columns[ordinal].Type switch
  {
    SqlType.Integer => typeof(long),
    SqlType.Real => typeof(double),
    SqlType.Text => typeof(string),
    SqlType.Blob => typeof(byte[]),
    SqlType.Boolean => typeof(bool),
    SqlType.Decimal => typeof(decimal),
    SqlType.Date => typeof(DateOnly),
    SqlType.Time => typeof(TimeOnly),
    SqlType.Timestamp => typeof(DateTime),
    SqlType.Uuid => typeof(Guid),
    _ => typeof(object),
  };

  /// <inheritdoc/>
  public override bool IsDBNull(int ordinal) => Row(ordinal).IsNull(ordinal);

  /// <summary>A column's value as the type <see cref="GetFieldType"/> gives, or <see cref="DBNull"/>.</summary>
  public override object GetValue(int ordinal) => Row(ordinal).GetValue(ordinal).ToObject();

  /// <inheritdoc/>
  public override int GetValues(object[] values)
  {
    var n = Math.Min(values.Length, FieldCount);
    for (var i = 0; i < n; ++i)
      values[i] = GetValue(i);
    return n;
  }

  /// <summary>True when a column's value is not 0, as <see cref="ZoneTreeSqlStatement.GetBoolean"/> reads it.</summary>
  public override bool GetBoolean(int ordinal) => Row(ordinal).GetInt64(ordinal) != 0;

  /// <summary>
  /// A column's value as <see cref="ZoneTreeSqlStatement.GetInt64"/> reads it, as a byte; a value out of range
  /// throws <see cref="OverflowException"/>.
  /// </summary>
  public override byte GetByte(int ordinal) => checked((byte)Row(ordinal).GetInt64(ordinal));

  /// <summary>
  /// A column's value as <see cref="ZoneTreeSqlStatement.GetInt64"/> reads it, as a short; a value out of range
  /// throws <see cref="OverflowException"/>.
  /// </summary>
  public override short GetInt16(int ordinal) => checked((short)Row(ordinal).GetInt64(ordinal));

  /// <summary>
  /// A column's value as <see cref="ZoneTreeSqlStatement.GetInt64"/> reads it, as an int; a value out of range
  /// throws <see cref="OverflowException"/>.
  /// </summary>
  public override int GetInt32(int ordinal) => checked((int)Row(ordinal).GetInt64(ordinal));

  /// <summary>A column's value as <see cref="ZoneTreeSqlStatement.GetInt64"/> reads it.</summary>
  public override long GetInt64(int ordinal) => Row(ordinal).GetInt64(ordinal);

  /// <summary>A column's value as <see cref="ZoneTreeSqlStatement.GetDouble"/> reads it, narrowed to a float.</summary>
  public override float GetFloat(int ordinal) => (float)Row(ordinal).GetDouble(ordinal);

  /// <summary>A column's value as <see cref="ZoneTreeSqlStatement.GetDouble"/> reads it.</summary>
  public override double GetDouble(int ordinal) => Row(ordinal).GetDouble(ordinal);

  /// <summary>A column's value as <see cref="ZoneTreeSqlStatement.GetDecimal"/> reads it.</summary>
  public override decimal GetDecimal(int ordinal) => Row(ordinal).GetDecimal(ordinal);

  /// <summary>A column's value as <see cref="ZoneTreeSqlStatement.GetString"/> reads it: any type reads as text.</summary>
  public override string GetString(int ordinal) => Row(ordinal).GetString(ordinal);

  /// <summary>The first character of a column's text; '\0' for empty text or NULL.</summary>
  public override char GetChar(int ordinal)
  {
    var s = Row(ordinal).GetString(ordinal);
    return string.IsNullOrEmpty(s) ? '\0' : s[0];
  }

  /// <summary>
  /// A column's value as a GUID: a UUID, TEXT parsed, or a 16-byte BLOB as its bytes. Other types
  /// throw <see cref="InvalidCastException"/>.
  /// </summary>
  public override Guid GetGuid(int ordinal)
  {
    var v = Row(ordinal).GetValue(ordinal);
    return v.Type switch
    {
      SqlType.Uuid => v.Guid,
      SqlType.Text => Guid.Parse(v.TextValue),
      SqlType.Blob => new Guid(v.Span),
      _ => throw new InvalidCastException($"cannot read {v.Type.Declared()} as Guid"),
    };
  }

  /// <summary>
  /// A column's value as a DateTime: a TIMESTAMP; a DATE at midnight; TEXT parsed as a date and
  /// time; an INTEGER as Unix seconds. Other types throw <see cref="InvalidCastException"/>.
  /// </summary>
  public override DateTime GetDateTime(int ordinal)
  {
    var v = Row(ordinal).GetValue(ordinal);
    return v.Type switch
    {
      SqlType.Timestamp => v.TimestampValue,
      SqlType.Date => v.DateValue.ToDateTime(TimeOnly.MinValue),
      SqlType.Text => ParseTimestamp(v.TextValue),
      SqlType.Integer => DateTime.UnixEpoch.AddSeconds(v.Int64),
      _ => throw new InvalidCastException($"cannot read {v.Type.Declared()} as DateTime"),
    };
  }

  /// <summary>
  /// Text as a timestamp: a time with an offset in UTC, without a kind, as ZoneTree.Sql reads timestamp text; other
  /// text as <see cref="DateTime.Parse(string, IFormatProvider)"/> reads it.
  /// </summary>
  static DateTime ParseTimestamp(string text) =>
      DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var value)
          ? DateTime.SpecifyKind(value, DateTimeKind.Unspecified)
          : DateTime.Parse(text, CultureInfo.InvariantCulture);

  // ───────────────────────── Parts of large values ─────────────────────────
  //
  // A TEXT or BLOB value past the server's LargeValueBytes comes as a reference (docs/protocol.md). GetBytes,
  // GetChars and GetStream then read from the server only the parts they ask for, while the reader stays on the
  // row; once it moves on, reading such a value fails with ZoneTreeSqlErrorCode.Misuse.

  /// <summary>Waits for a part of a large value, as <see cref="Read"/> waits for rows: the connection's cancellation stops it.</summary>
  T Wait<T>(Func<CancellationToken, T> read)
  {
    var token = connection.CancelToken;
    try
    {
      return read(token);
    }
    catch (OperationCanceledException e) when (token.IsCancellationRequested)
    {
      throw ZoneTreeSqlClientConnection.Interrupted(e);
    }
  }

  /// <summary>
  /// Copies bytes of a column's value from <paramref name="dataOffset"/>: a BLOB's bytes, or the UTF-8 of text.
  /// Returns the number copied, or the whole length when <paramref name="buffer"/> is null. A large value is read
  /// from the server only in the part asked for; sequential calls go on in one stream.
  /// </summary>
  public override long GetBytes(int ordinal, long dataOffset, byte[] buffer, int bufferOffset, int length)
  {
    var e = Row(ordinal);
    if (e.Remote(ordinal) is { } value)
    {
      if (buffer == null)
        return value.Length;
      var count = (int)Math.Max(0, Math.Min(length, value.Length - dataOffset));
      var destination = buffer.AsMemory(bufferOffset, count);
      return Wait(token => RemoteValue.Wait(value.ReadAsync(dataOffset, destination, token)));
    }
    var span = e.GetUtf8(ordinal);
    if (buffer == null)
      return span.Length;
    var n = (int)Math.Max(0, Math.Min(length, span.Length - dataOffset));
    span.Slice((int)dataOffset, n).CopyTo(buffer.AsSpan(bufferOffset));
    return n;
  }

  /// <summary>
  /// Copies characters of a column's text from <paramref name="dataOffset"/>. Returns the number
  /// copied, or the whole length when <paramref name="buffer"/> is null. Sequential reads of a large value decode
  /// it once, reading from the server only up to the last character asked for; its length reads all of it.
  /// </summary>
  public override long GetChars(int ordinal, long dataOffset, char[] buffer, int bufferOffset, int length)
  {
    var e = Row(ordinal);
    if (e.Columns[ordinal].Type == SqlType.Text && e.Remote(ordinal) is { } value)
    {
      var text = value.Text;
      if (buffer == null)
        return Wait(text.CharCount);
      return Wait(token => text.Read(dataOffset, buffer.AsSpan(bufferOffset, length), token));
    }
    var s = e.GetString(ordinal) ?? "";
    if (buffer == null)
      return s.Length;
    var n = (int)Math.Max(0, Math.Min(length, s.Length - dataOffset));
    s.CopyTo((int)dataOffset, buffer, bufferOffset, n);
    return n;
  }

  /// <summary>
  /// A read-only stream over a column's bytes: a BLOB's, or the UTF-8 of text, read in place. A large value is
  /// read from the server as the stream is read, while the reader stays on the row.
  /// </summary>
  public override Stream GetStream(int ordinal)
  {
    var e = Row(ordinal);
    if (e.Remote(ordinal) is { } value)
      return value.OpenStream();
    var v = e.GetValue(ordinal);
    if (v.Type is SqlType.Text or SqlType.Blob && !v.IsNull)
    {
      // The bytes are the response's and do not change: the stream reads them in place.
      var b = v.Bytes;
      return new MemoryStream(b.Array, b.Offset, b.Length, writable: false);
    }
    return new MemoryStream(e.GetBlob(ordinal) ?? [], writable: false);
  }

  /// <summary>A reader over a column's text; a large value is decoded as it is read from the server.</summary>
  public override TextReader GetTextReader(int ordinal) =>
      Row(ordinal).Remote(ordinal) != null
          ? new StreamReader(GetStream(ordinal), Encoding.UTF8, detectEncodingFromByteOrderMarks: false)
          : new StringReader(Row(ordinal).GetString(ordinal) ?? "");

  /// <summary>
  /// A column's value as <typeparamref name="T"/>. <see cref="ReadOnlyMemory{T}"/> of bytes reads TEXT (UTF-8)
  /// or a BLOB in place, without a copy; DateTimeOffset reads a timestamp as UTC; an enum reads the
  /// integer value; Stream and TextReader read as <see cref="GetStream"/> and <see cref="GetTextReader"/>.
  /// Other types convert <see cref="GetValue"/>'s result with <see cref="Convert.ChangeType(object, Type, IFormatProvider)"/>.
  /// </summary>
  public override T GetFieldValue<T>(int ordinal)
  {
    var s = Row(ordinal);
    if (typeof(T) == typeof(long))
      return (T)(object)s.GetInt64(ordinal);
    if (typeof(T) == typeof(int))
      return (T)(object)GetInt32(ordinal);
    if (typeof(T) == typeof(string))
      return (T)(object)s.GetString(ordinal);
    if (typeof(T) == typeof(double))
      return (T)(object)s.GetDouble(ordinal);
    if (typeof(T) == typeof(bool))
      return (T)(object)(s.GetInt64(ordinal) != 0);
    if (typeof(T) == typeof(byte[]))
      return (T)(object)s.GetBlob(ordinal);
    if (typeof(T) == typeof(ReadOnlyMemory<byte>))
    {
      var v = s.GetValue(ordinal);
      return (T)(object)(v.IsNull ? ReadOnlyMemory<byte>.Empty : v.Type is SqlType.Text or SqlType.Blob ? new ReadOnlyMemory<byte>(v.Bytes.Array, v.Bytes.Offset, v.Bytes.Length) : Encoding.UTF8.GetBytes(v.ToString()));
    }
    if (typeof(T) == typeof(decimal))
      return (T)(object)s.GetDecimal(ordinal);
    if (typeof(T) == typeof(Guid))
      return (T)(object)GetGuid(ordinal);
    if (typeof(T) == typeof(DateTime))
      return (T)(object)GetDateTime(ordinal);
    if (typeof(T) == typeof(DateOnly))
    {
      var v = s.GetValue(ordinal);
      return (T)(object)(v.Type == SqlType.Date ? v.DateValue : DateOnly.FromDateTime(GetDateTime(ordinal)));
    }
    if (typeof(T) == typeof(TimeOnly))
    {
      var v = s.GetValue(ordinal);
      return (T)(object)(v.Type == SqlType.Time ? v.TimeValue : TimeOnly.Parse(v.ToString(), CultureInfo.InvariantCulture));
    }
    if (typeof(T) == typeof(TimeSpan))
    {
      var v = s.GetValue(ordinal);
      return (T)(object)(v.Type == SqlType.Time ? v.TimeValue.ToTimeSpan() : TimeSpan.Parse(v.ToString(), CultureInfo.InvariantCulture));
    }
    if (typeof(T) == typeof(DateTimeOffset))
      return (T)(object)new DateTimeOffset(DateTime.SpecifyKind(GetDateTime(ordinal), DateTimeKind.Utc));
    if (typeof(T) == typeof(short))
      return (T)(object)GetInt16(ordinal);
    if (typeof(T) == typeof(byte))
      return (T)(object)GetByte(ordinal);
    if (typeof(T) == typeof(float))
      return (T)(object)GetFloat(ordinal);
    if (typeof(T) == typeof(char))
      return (T)(object)GetChar(ordinal);
    if (typeof(T) == typeof(Stream))
      return (T)(object)GetStream(ordinal);
    if (typeof(T) == typeof(TextReader))
      return (T)(object)GetTextReader(ordinal);
    if (s.IsNull(ordinal) && default(T) == null)
      return default;
    var value = GetValue(ordinal);
    if (value is T t)
      return t;
    var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
    if (target.IsEnum)
      return (T)Enum.ToObject(target, s.GetInt64(ordinal));
    return (T)Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
  }

  /// <inheritdoc/>
  public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);

  /// <summary>
  /// Describes the current result set's columns: ColumnName, ColumnOrdinal, ColumnSize (always -1), DataType,
  /// DataTypeName, AllowDBNull, BaseColumnName, BaseTableName and IsKey. The server sends no column's table
  /// column, so AllowDBNull is true, IsKey false, and BaseColumnName and BaseTableName are DBNull.
  /// </summary>
  [UnconditionalSuppressMessage("Trimming", "IL2111", Justification = "The DataType column holds System.Type values of primitive types, which are always kept.")]
  public override DataTable GetSchemaTable()
  {
    var table = new DataTable("SchemaTable");
    table.Columns.Add("ColumnName", typeof(string));
    table.Columns.Add("ColumnOrdinal", typeof(int));
    table.Columns.Add("ColumnSize", typeof(int));
    table.Columns.Add("DataType", typeof(Type));
    table.Columns.Add("DataTypeName", typeof(string));
    table.Columns.Add("AllowDBNull", typeof(bool));
    table.Columns.Add("BaseColumnName", typeof(string));
    table.Columns.Add("BaseTableName", typeof(string));
    table.Columns.Add("IsKey", typeof(bool));
    for (var i = 0; i < FieldCount; ++i)
    {
      var row = table.NewRow();
      row["ColumnName"] = Current.Columns[i].Name;
      row["ColumnOrdinal"] = i;
      row["ColumnSize"] = -1;
      row["DataType"] = GetFieldType(i);
      row["DataTypeName"] = GetDataTypeName(i);
      row["AllowDBNull"] = true;
      row["BaseColumnName"] = DBNull.Value;
      row["BaseTableName"] = DBNull.Value;
      row["IsKey"] = false;
      table.Rows.Add(row);
    }
    return table;
  }

  /// <summary>
  /// Closes the reader. The statements it has not reached still run, as other ADO.NET providers run them; rows it
  /// has not read are not fetched. With <see cref="CommandBehavior.CloseConnection"/> the connection closes too.
  /// Blocks until <see cref="CloseAsync"/> completes.
  /// </summary>
  public override void Close() => CloseAsync().GetAwaiter().GetResult();

  /// <summary>Closes the reader as <see cref="Close"/> does, without holding the thread while the server works.</summary>
  public override Task CloseAsync() => closed ? Task.CompletedTask : CloseCoreAsync();

  async Task CloseCoreAsync()
  {
    closed = true;
    current = false;
    try
    {
      // Statements after the current one still run, as ADO.NET providers run them on close.
      var token = connection.CancelToken;
      try
      {
        while (await execution.NextResultAsync(token).ConfigureAwait(false))
        {
        }
      }
      catch (OperationCanceledException e) when (token.IsCancellationRequested)
      {
        await execution.CloseAsync().ConfigureAwait(false);
        throw ZoneTreeSqlClientConnection.Interrupted(e);
      }
    }
    finally
    {
      await EndCloseAsync().ConfigureAwait(false);
    }
  }

  async ValueTask EndCloseAsync()
  {
    if (command != null && command.ActiveReader == this)
      command.ActiveReader = null;
    if (batch != null && batch.ActiveReader == this)
      batch.ActiveReader = null;
    if ((behavior & CommandBehavior.CloseConnection) != 0)
      await connection.CloseAsync().ConfigureAwait(false);
  }

  /// <inheritdoc/>
  protected override void Dispose(bool disposing)
  {
    if (disposing)
      Close();
    base.Dispose(disposing);
  }

  /// <summary>Closes the reader as <see cref="CloseAsync"/> does, then disposes it.</summary>
  public override async ValueTask DisposeAsync()
  {
    await CloseAsync().ConfigureAwait(false);
    Dispose();
  }
}
