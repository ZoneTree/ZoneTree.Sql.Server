using System.Runtime.CompilerServices;
using System.Text;
using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Client;

/// <summary>
/// A statement of a <see cref="ZoneTreeSqlClientSession"/>, shaped like <see cref="ZoneTreeSqlStatement"/>: bind
/// parameters, step through the rows with typed getters, reset and run again. The first execution in the session
/// sends the text; later ones send the statement's number and its parameters. Rows arrive in batches, so
/// <see cref="StepAsync"/> completes without waiting within a batch.
/// </summary>
public sealed class ZoneTreeSqlClientStatement : IAsyncDisposable
{
  StatementText text;
  ParameterSlot[] slots = [];
  int slotCount;
  ClientExecution execution;
  // The rows have ended: StepAsync returns false until ResetAsync, as an embedded statement's Step does.
  bool done;

  internal ZoneTreeSqlClientStatement(ZoneTreeSqlClientSession session, string sql)
  {
    Session = session;
    Sql = sql;
    text = session.Text(sql);
  }

  /// <summary>The statement's SQL text.</summary>
  public string Sql { get; }

  // A copy of an old lease must never return the statement a second time.
  internal long LeaseGeneration;

  /// <summary>The session the statement runs in.</summary>
  public ZoneTreeSqlClientSession Session { get; }

  /// <summary>Limits each step of the statement's work on the server, as <see cref="ZoneTreeSqlStatement.Timeout"/>; zero for none.</summary>
  public TimeSpan Timeout { get; set; }

  internal int Number => Text.Number;

  /// <summary>
  /// The session's record of the statement's text. The session may have evicted it to make room for other texts;
  /// the statement then takes its text's current record, with a number again.
  /// </summary>
  internal StatementText Text => text.Number != 0 ? text : text = Session.Text(Sql);

  /// <summary>The statement's execution, which the ADO.NET command and reader run through too.</summary>
  internal ClientExecution Execution => execution ??= new ClientExecution(Session);

  // ───────────────────────────── Parameters ─────────────────────────────

  /// <summary>Binds a value to a parameter, numbered from 1 (<c>?</c>, <c>?NNN</c>, or a named parameter's number).</summary>
  public void Bind(int index, in SqlValue value) => Set(index, null, value, null);

  /// <summary>Binds an INTEGER.</summary>
  public void Bind(int index, long value) => Set(index, null, SqlValue.Integer(value), null);

  /// <summary>Binds an INTEGER.</summary>
  public void Bind(int index, int value) => Set(index, null, SqlValue.Integer(value), null);

  /// <summary>Binds a REAL; NaN binds NULL.</summary>
  public void Bind(int index, double value) => Set(index, null, SqlValue.Real(value), null);

  /// <summary>Binds a BOOLEAN.</summary>
  public void Bind(int index, bool value) => Set(index, null, SqlValue.Boolean(value), null);

  /// <summary>Binds a DECIMAL.</summary>
  public void Bind(int index, decimal value) => Set(index, null, SqlValue.Decimal(value), null);

  /// <summary>Binds a UUID.</summary>
  public void Bind(int index, Guid value) => Set(index, null, SqlValue.Uuid(value), null);

  /// <summary>Binds a TIMESTAMP.</summary>
  public void Bind(int index, DateTime value) => Set(index, null, SqlValue.Timestamp(value), null);

  /// <summary>Binds a DATE.</summary>
  public void Bind(int index, DateOnly value) => Set(index, null, SqlValue.Date(value), null);

  /// <summary>Binds a TIME.</summary>
  public void Bind(int index, TimeOnly value) => Set(index, null, SqlValue.Time(value), null);

  /// <summary>Binds text; it is encoded as UTF-8 straight into the request, with no copy of its own.</summary>
  public void Bind(int index, string value) => Set(index, null, value == null ? SqlValue.Null : default, value);

  /// <summary>Binds a BLOB; null binds NULL.</summary>
  public void Bind(int index, byte[] value) => Set(index, null, value == null ? SqlValue.Null : SqlValue.Blob(value), null);

  /// <summary>Binds UTF-8 text without decoding it.</summary>
  public void BindUtf8(int index, byte[] utf8) => Set(index, null, utf8 == null ? SqlValue.Null : SqlValue.Text(utf8), null);

  /// <summary>Binds NULL.</summary>
  public void BindNull(int index) => Set(index, null, SqlValue.Null, null);

  /// <summary>Binds a typed IN or NOT IN parameter. Keep its input unchanged until rebound or cleared.</summary>
  public void BindList<T>(int index, IReadOnlyList<T> values)
  {
    ArgumentNullException.ThrowIfNull(values);
    Set(index, null, default, values);
  }

  /// <summary>Binds a named IN or NOT IN parameter.</summary>
  public void BindList<T>(string name, IReadOnlyList<T> values)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    ArgumentNullException.ThrowIfNull(values);
    Set(0, name, default, values);
  }

  /// <summary>Binds a .NET value of any supported type, as <see cref="SqlValue.FromObject"/> converts it.</summary>
  public void Bind(int index, object value) => BindObject(index, null, value);

  /// <summary>Binds a named parameter (":a", "@a", "$a" or just "a").</summary>
  public void Bind(string name, object value)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    BindObject(0, name, value);
  }

  void BindObject(int index, string name, object value)
  {
    if (value is string)
    {
      Set(index, name, default, value);
      return;
    }
    var scalar = SqlValue.FromParameter(value, out var list);
    Set(index, name, scalar, list);
  }

  /// <summary>Binds a named parameter.</summary>
  public void Bind(string name, in SqlValue value)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    Set(0, name, value, null);
  }

  /// <summary>Forgets every binding: unbound parameters are NULL.</summary>
  public void ClearBindings()
  {
    Array.Clear(slots, 0, slotCount);
    slotCount = 0;
  }

  void Set(int index, string name, in SqlValue value, object source)
  {
    if (name == null && index < 1)
      throw new ArgumentOutOfRangeException(nameof(index), "Parameters are numbered from 1.");
    for (var i = 0; i < slotCount; ++i)
    {
      ref var slot = ref slots[i];
      if (name == null ? slot.Index == index : string.Equals(slot.Name, name, StringComparison.Ordinal))
      {
        slot.Value = value;
        slot.Source = source;
        return;
      }
    }
    AddBinding(name == null ? index : 0, name, value, source);
  }

  /// <summary>
  /// Binds a value by index (from 1) or, with <paramref name="index"/> 0, by name, after the bindings made so far,
  /// replacing none: the server binds the keys in order, so a later key of the same parameter wins, as
  /// ZoneTree.Sql's ADO.NET command binds a command's parameters. A string is encoded when sent.
  /// </summary>
  internal void AddBinding(int index, string name, in SqlValue value, object source)
  {
    if (slotCount == slots.Length)
      Array.Resize(ref slots, Math.Max(4, slots.Length * 2));
    slots[slotCount++] = new ParameterSlot { Index = index, Name = name, Value = value, Source = source };
  }

  /// <summary>Writes the statement as an item of an execute request (docs/protocol.md), under the number of <paramref name="number"/>.</summary>
  internal void WriteItem(WireBuffer request, int start, StatementText number)
  {
    var bound = slots.AsSpan(0, slotCount);
    var flags = ItemFlags.None;
    if (!number.Defined)
      flags |= ItemFlags.HasText;
    if (!number.KeysMatch(bound))
      flags |= ItemFlags.HasKeys;
    if (start > 0)
      flags |= ItemFlags.HasStart;
    request.WriteVarint(((ulong)number.Number << 3) | (ulong)flags);
    if ((flags & ItemFlags.HasText) != 0)
    {
      request.WriteString(Sql);
      number.Defined = true;
    }
    if (start > 0)
      request.WriteVarint((ulong)start);
    request.WriteVarint((ulong)slotCount);
    if ((flags & ItemFlags.HasKeys) != 0)
    {
      foreach (ref readonly var slot in bound)
      {
        request.WriteVarint((ulong)slot.Index);
        if (slot.Index == 0)
          request.WriteString(slot.Name);
      }
      number.SetKeys(bound);
    }
    foreach (ref readonly var slot in bound)
    {
      if (slot.Source == null)
        WireValue.Write(request, slot.Value);
      else if (slot.Source is string text)
      {
        request.WriteByte((byte)SqlType.Text);
        var length = Encoding.UTF8.GetByteCount(text);
        request.WriteVarint((ulong)length);
        Encoding.UTF8.GetBytes(text, request.GetSpan(length));
        request.Advance(length);
      }
      else
        WireList.Write(request, SqlList.From(slot.Source));
    }
  }

  // ───────────────────────────── Execution ─────────────────────────────

  /// <summary>
  /// Advances to the next row, waiting for the server when necessary. Returns false after the last row
  /// until <see cref="ResetAsync"/> is called. Shares the current position with <see cref="StepAsync"/>.
  /// </summary>
  public bool Step(CancellationToken cancellationToken = default)
  {
    if (done)
      return false;
    if (execution is { Active: true } current && current.TryReadBuffered())
      return true;
    return RemoteValue.Wait(StepCoreAsync(cancellationToken, synchronous: true));
  }

  /// <summary>
  /// Advances to the next row; false when there are no more. The first call runs the statement on the server.
  /// Within a batch of rows it completes at once.
  /// </summary>
  public ValueTask<bool> StepAsync(CancellationToken cancellationToken = default) =>
      StepCoreAsync(cancellationToken, synchronous: false);

  ValueTask<bool> StepCoreAsync(CancellationToken cancellationToken, bool synchronous)
  {
    if (done)
      return new ValueTask<bool>(false);
    var e = execution;
    if (e != null && e.Active)
    {
      var read = e.ReadAsync(cancellationToken);
      if (!read.IsCompletedSuccessfully)
        return StepSlowAsync(read, cancellationToken);
      // A ValueTask gives its result once: a read of the cursor's stream that finished on another thread since it
      // returned is a pooled box, which taking the result returns to its pool. So it is read here once, not returned.
      return read.Result ? new ValueTask<bool>(true) : StepSlowAsync(default, cancellationToken);
    }
    return StartAsync(cancellationToken, synchronous);
  }

  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  async ValueTask<bool> StepSlowAsync(ValueTask<bool> read, CancellationToken cancellationToken)
  {
    if (await read.ConfigureAwait(false))
      return true;
    // A text of several statements steps through each one's rows in turn.
    while (await execution.NextResultAsync(cancellationToken).ConfigureAwait(false))
    {
      if (await execution.ReadAsync(cancellationToken).ConfigureAwait(false))
        return true;
    }
    done = true;
    return false;
  }

  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  async ValueTask<bool> StartAsync(CancellationToken cancellationToken, bool synchronous)
  {
    var execution = Execution;
    execution.Set(this, Timeout);
    await execution.StartAsync(cancellationToken, synchronous).ConfigureAwait(false);
    while (await execution.NextResultAsync(cancellationToken).ConfigureAwait(false))
    {
      if (await execution.ReadAsync(cancellationToken).ConfigureAwait(false))
        return true;
    }
    done = true;
    return false;
  }

  /// <summary>
  /// Starts a script on the first call and advances one result at a time, including empty results.
  /// Skips any unread rows of the previous result. After the last result, reset before rerunning.
  /// Use <see cref="ReadResultAsync"/> to stay inside the current result.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  public async ValueTask<bool> NextResultAsync(CancellationToken cancellationToken = default)
  {
    if (done)
      return false;
    cancellationToken.ThrowIfCancellationRequested();
    var current = Execution;
    // A server error also ends the execution. A later NextResultAsync must
    // never resubmit a script whose earlier writes may already have run.
    done = true;
    if (!current.Active)
    {
      current.Set(this, Timeout);
      await current.StartAsync(cancellationToken).ConfigureAwait(false);
    }
    done = !await current.NextResultAsync(cancellationToken).ConfigureAwait(false);
    return !done;
  }

  /// <summary>
  /// Advances one row in the result selected by <see cref="NextResultAsync"/>.
  /// Returns false at the result boundary, even when the script has more results.
  /// </summary>
  public ValueTask<bool> ReadResultAsync(CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested();
    if (execution is not { Active: true } current)
      throw new InvalidOperationException("Call NextResultAsync before reading a result.");
    return current.ReadAsync(cancellationToken);
  }

  /// <summary>
  /// Runs the statement to its end and resets it; returns the rows it changed, when it is an INSERT, UPDATE or
  /// DELETE (for a text of several statements, the last such statement's).
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  public async ValueTask<long> ExecuteAsync(CancellationToken cancellationToken = default)
  {
    done = false;
    var execution = Execution;
    if (execution.Active)
      await execution.CloseAsync().ConfigureAwait(false);
    execution.Set(this, Timeout);
    // The server runs every statement to its end and sends no rows.
    execution.Discard = true;
    await execution.StartAsync(cancellationToken).ConfigureAwait(false);
    long changes = 0;
    while (await execution.NextResultAsync(cancellationToken).ConfigureAwait(false))
    {
      if (execution.IsDml)
        changes = execution.Changes;
    }
    return changes;
  }

  /// <summary>Ends the current execution, so the statement can run again; its bindings stay.</summary>
  public ValueTask ResetAsync()
  {
    done = false;
    return execution != null && execution.Active ? execution.CloseAsync() : ValueTask.CompletedTask;
  }

  // ───────────────────────────── Columns and values ─────────────────────────────

  ClientExecution Current
  {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get
    {
      var e = execution;
      if (e == null || e.Row < 0 || e.Row >= e.Batch.Rows)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "no current row");
      return e;
    }
  }

  /// <summary>The number of result columns of the current result.</summary>
  public int ColumnCount => execution?.Columns.Length ?? 0;

  /// <summary>The name of a result column, numbered from 0.</summary>
  public string GetName(int column) => execution.Columns[column].Name;

  /// <summary>The type of a result column.</summary>
  public SqlType GetColumnType(int column) => execution.Columns[column].Type;

  /// <summary>The declared type of a result column, as its table declares it; null for an expression.</summary>
  public string GetDeclaredType(int column) => execution.Columns[column].DeclaredType;

  /// <summary>True when the current row's value is NULL.</summary>
  public bool IsNull(int column) => Current.IsNull(column);

  /// <summary>
  /// The current row's value. TEXT and BLOB values point into the response: no copy. A large value the server sent
  /// as a reference is read from the server whole, once, as an embedded statement reads a value stored out of row.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public SqlValue GetValue(int column) => Current.GetValue(column);

  /// <summary>The value as an integer, converted as <see cref="ZoneTreeSqlStatement.GetInt64"/> converts it; NULL reads as 0.</summary>
  public long GetInt64(int column) => Current.GetInt64(column);

  /// <summary>The value as <see cref="GetInt64"/> reads it, which must fit an int.</summary>
  public int GetInt32(int column) => checked((int)GetInt64(column));

  /// <summary>The value as a double, converted as <see cref="ZoneTreeSqlStatement.GetDouble"/> converts it; NULL reads as 0.</summary>
  public double GetDouble(int column) => Current.GetDouble(column);

  /// <summary>The value as a decimal, converted as <see cref="ZoneTreeSqlStatement.GetDecimal"/> converts it; NULL reads as 0.</summary>
  public decimal GetDecimal(int column) => Current.GetDecimal(column);

  /// <summary>True when <see cref="GetInt64"/> is not 0.</summary>
  public bool GetBoolean(int column) => GetInt64(column) != 0;

  /// <summary>The value's UTF-8 text, without making a string: TEXT and BLOB as they are, other types as text.</summary>
  public ReadOnlySpan<byte> GetUtf8(int column) => Current.GetUtf8(column);

  /// <summary>The value as a string: TEXT as it is, other types as text; null for NULL.</summary>
  public string GetString(int column) => Current.GetString(column);

  /// <summary>A copy of the value's bytes: BLOB and TEXT as they are, other types as UTF-8 text; null for NULL.</summary>
  public byte[] GetBlob(int column) => Current.GetBlob(column);

  /// <summary>
  /// The length in bytes of the current row's value at a column, as <see cref="ReadBytes"/> reads it: a BLOB's
  /// bytes, the UTF-8 of TEXT, or the UTF-8 of another type's text; -1 for NULL, which tells it from an empty
  /// value. A large value the server sent as a reference is not read: the row holds its length.
  /// </summary>
  public long GetLength(int column) => Current.GetLength(column);

  /// <summary>
  /// Copies bytes of the current row's value at a column from a byte offset into a destination, as
  /// <see cref="ZoneTreeSqlStatement.ReadBytes"/> does: a BLOB's bytes, or the UTF-8 of text. Returns how many it
  /// copied: as many as fit, fewer at the end of the value, 0 past it or for NULL. A large value the server sent
  /// as a reference (past its <c>LargeValueBytes</c>) is read from the server, only the bytes asked for, and
  /// sequential calls go on in one stream; the call blocks while they come (see <see cref="ReadBytesAsync"/>).
  /// Once <see cref="StepAsync"/> moves on, reading such a value fails with <see cref="ZoneTreeSqlErrorCode.Misuse"/>.
  /// </summary>
  public int ReadBytes(int column, long offset, Span<byte> destination) => Current.ReadBytes(column, offset, destination);

  /// <summary>Copies bytes of the current row's value at a column from a byte offset, as <see cref="ReadBytes"/> does, without blocking.</summary>
  public ValueTask<int> ReadBytesAsync(int column, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) =>
      Current.ReadBytesAsync(column, offset, destination, cancellationToken);

  /// <summary>Ends the current execution. The session keeps the statement's text for its next use.</summary>
  public ValueTask DisposeAsync() => ResetAsync();
}
