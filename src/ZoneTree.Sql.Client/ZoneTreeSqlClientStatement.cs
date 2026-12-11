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
  readonly StatementText text;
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

  /// <summary>The session the statement runs in.</summary>
  public ZoneTreeSqlClientSession Session { get; }

  /// <summary>Limits each step of the statement's work on the server, as <see cref="ZoneTreeSqlStatement.Timeout"/>; zero for none.</summary>
  public TimeSpan Timeout { get; set; }

  internal int Number => text.Number;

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

  /// <summary>Binds a .NET value of any supported type, as <see cref="SqlValue.FromObject"/> converts it.</summary>
  public void Bind(int index, object value)
  {
    if (value is string s)
      Set(index, null, default, s);
    else
      Set(index, null, SqlValue.FromObject(value), null);
  }

  /// <summary>Binds a named parameter (":a", "@a", "$a" or just "a").</summary>
  public void Bind(string name, object value)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    if (value is string s)
      Set(0, name, default, s);
    else
      Set(0, name, SqlValue.FromObject(value), null);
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

  void Set(int index, string name, in SqlValue value, string textValue)
  {
    if (name == null && index < 1)
      throw new ArgumentOutOfRangeException(nameof(index), "Parameters are numbered from 1.");
    for (var i = 0; i < slotCount; ++i)
    {
      ref var slot = ref slots[i];
      if (name == null ? slot.Index == index : string.Equals(slot.Name, name, StringComparison.Ordinal))
      {
        slot.Value = value;
        slot.Text = textValue;
        return;
      }
    }
    if (slotCount == slots.Length)
      Array.Resize(ref slots, Math.Max(4, slots.Length * 2));
    slots[slotCount++] = new ParameterSlot { Index = name == null ? index : 0, Name = name, Value = value, Text = textValue };
  }

  /// <summary>Writes the statement as an item of an execute request (docs/protocol.md).</summary>
  internal void WriteItem(WireBuffer request, int start)
  {
    var bound = slots.AsSpan(0, slotCount);
    var flags = ItemFlags.None;
    if (!text.Defined)
      flags |= ItemFlags.HasText;
    if (!text.KeysMatch(bound))
      flags |= ItemFlags.HasKeys;
    if (start > 0)
      flags |= ItemFlags.HasStart;
    request.WriteVarint(((ulong)text.Number << 3) | (ulong)flags);
    if ((flags & ItemFlags.HasText) != 0)
    {
      request.WriteString(Sql);
      text.Defined = true;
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
      text.SetKeys(bound);
    }
    foreach (ref readonly var slot in bound)
    {
      if (slot.Text != null)
      {
        request.WriteByte((byte)SqlType.Text);
        var length = Encoding.UTF8.GetByteCount(slot.Text);
        request.WriteVarint((ulong)length);
        Encoding.UTF8.GetBytes(slot.Text, request.GetSpan(length));
        request.Advance(length);
      }
      else
        WireValue.Write(request, slot.Value);
    }
  }

  // The server sends a statement's columns once per number of the session, whatever statement object ran it.
  internal ClientColumn[] GetColumns(int statement) => text.GetColumns(statement);

  internal void SetColumns(int statement, ClientColumn[] value) => text.SetColumns(statement, value);

  // ───────────────────────────── Execution ─────────────────────────────

  /// <summary>
  /// Advances to the next row; false when there are no more. The first call runs the statement on the server.
  /// Within a batch of rows it completes at once.
  /// </summary>
  public ValueTask<bool> StepAsync(CancellationToken cancellationToken = default)
  {
    if (done)
      return new ValueTask<bool>(false);
    var e = execution;
    if (e != null && e.Active)
    {
      var read = e.ReadAsync(cancellationToken);
      if (read.IsCompletedSuccessfully && read.Result)
        return read;
      return StepSlowAsync(read, cancellationToken);
    }
    return StartAsync(cancellationToken);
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
  async ValueTask<bool> StartAsync(CancellationToken cancellationToken)
  {
    execution ??= new ClientExecution(Session);
    execution.Set(this, Timeout);
    await execution.StartAsync(cancellationToken).ConfigureAwait(false);
    while (await execution.NextResultAsync(cancellationToken).ConfigureAwait(false))
    {
      if (await execution.ReadAsync(cancellationToken).ConfigureAwait(false))
        return true;
    }
    done = true;
    return false;
  }

  /// <summary>
  /// Runs the statement to its end and resets it; returns the rows it changed, when it is an INSERT, UPDATE or
  /// DELETE (for a text of several statements, the last such statement's).
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  public async ValueTask<long> ExecuteAsync(CancellationToken cancellationToken = default)
  {
    done = false;
    if (execution != null && execution.Active)
      await execution.CloseAsync().ConfigureAwait(false);
    execution ??= new ClientExecution(Session);
    execution.Set(this, Timeout);
    await execution.StartAsync(cancellationToken).ConfigureAwait(false);
    long changes = 0;
    while (await execution.NextResultAsync(cancellationToken).ConfigureAwait(false))
    {
      // Rows nobody reads are not fetched: the next result closes the cursor.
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
  public bool IsNull(int column)
  {
    var e = Current;
    return e.Batch.IsNull(column, e.Row);
  }

  /// <summary>The current row's value. TEXT and BLOB values point into the response: no copy.</summary>
  public SqlValue GetValue(int column)
  {
    var e = Current;
    return e.Batch.GetValue(column, e.Row);
  }

  /// <summary>The value as an integer, converted as <see cref="ZoneTreeSqlStatement.GetInt64"/> converts it; NULL reads as 0.</summary>
  public long GetInt64(int column)
  {
    var e = Current;
    var batch = e.Batch;
    if (batch.IsNull(column, e.Row))
      return 0;
    return batch.ColumnType(column) switch
    {
      SqlType.Integer or SqlType.Boolean or SqlType.Date or SqlType.Time or SqlType.Timestamp => batch.GetInt64(column, e.Row),
      _ => batch.GetValue(column, e.Row).ToInt64(),
    };
  }

  /// <summary>The value as <see cref="GetInt64"/> reads it, which must fit an int.</summary>
  public int GetInt32(int column) => checked((int)GetInt64(column));

  /// <summary>The value as a double, converted as <see cref="ZoneTreeSqlStatement.GetDouble"/> converts it; NULL reads as 0.</summary>
  public double GetDouble(int column)
  {
    var e = Current;
    var batch = e.Batch;
    if (batch.IsNull(column, e.Row))
      return 0;
    return batch.ColumnType(column) switch
    {
      SqlType.Real => batch.GetDouble(column, e.Row),
      SqlType.Integer or SqlType.Boolean or SqlType.Date or SqlType.Time or SqlType.Timestamp => batch.GetInt64(column, e.Row),
      _ => batch.GetValue(column, e.Row).ToDouble(),
    };
  }

  /// <summary>The value as a decimal, converted as <see cref="ZoneTreeSqlStatement.GetDecimal"/> converts it; NULL reads as 0.</summary>
  public decimal GetDecimal(int column)
  {
    var e = Current;
    var batch = e.Batch;
    if (batch.IsNull(column, e.Row))
      return 0;
    return batch.ColumnType(column) == SqlType.Decimal ? batch.GetDecimal(column, e.Row) : batch.GetValue(column, e.Row).ToDecimal();
  }

  /// <summary>True when <see cref="GetInt64"/> is not 0.</summary>
  public bool GetBoolean(int column) => GetInt64(column) != 0;

  /// <summary>The value's UTF-8 text, without making a string: TEXT and BLOB as they are, other types as text.</summary>
  public ReadOnlySpan<byte> GetUtf8(int column)
  {
    var e = Current;
    var batch = e.Batch;
    if (batch.IsNull(column, e.Row))
      return default;
    if (batch.ColumnType(column) is SqlType.Text or SqlType.Blob)
      return batch.GetSpan(column, e.Row);
    return Encoding.UTF8.GetBytes(batch.GetValue(column, e.Row).ToString());
  }

  /// <summary>The value as a string: TEXT as it is, other types as text; null for NULL.</summary>
  public string GetString(int column)
  {
    var e = Current;
    var batch = e.Batch;
    if (batch.IsNull(column, e.Row))
      return null;
    if (batch.ColumnType(column) == SqlType.Text)
      return Encoding.UTF8.GetString(batch.GetSpan(column, e.Row));
    return batch.GetValue(column, e.Row).ToString();
  }

  /// <summary>A copy of the value's bytes: BLOB and TEXT as they are, other types as UTF-8 text; null for NULL.</summary>
  public byte[] GetBlob(int column)
  {
    var e = Current;
    var batch = e.Batch;
    if (batch.IsNull(column, e.Row))
      return null;
    if (batch.ColumnType(column) is SqlType.Text or SqlType.Blob)
      return batch.GetSpan(column, e.Row).ToArray();
    return Encoding.UTF8.GetBytes(batch.GetValue(column, e.Row).ToString());
  }

  /// <summary>Ends the current execution. The session keeps the statement's text for its next use.</summary>
  public ValueTask DisposeAsync() => ResetAsync();
}
