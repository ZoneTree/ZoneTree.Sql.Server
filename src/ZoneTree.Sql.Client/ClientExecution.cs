using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Client;

/// <summary>
/// One execution of statements on the server, read result by result and row by row. It sends the execute request,
/// reads the results its response carries, streams the rest of a large result through its cursor, and when the
/// server stopped after that cursor, sends the remaining statements once the cursor is done. A native statement, a
/// batch and the ADO.NET reader all read through it; each owner reuses one.
/// </summary>
sealed class ClientExecution(ZoneTreeSqlClientSession session)
{
  static readonly ClientColumn[] NoColumns = [];

  readonly byte[] header = new byte[5];
  ZoneTreeSqlClientStatement[] items = new ZoneTreeSqlClientStatement[1];
  // The number each item went out under in the last request: its text's, or another of the same text when an
  // execution still open holds that number's cursor (see ZoneTreeSqlClientSession.Free).
  StatementText[] texts = new StatementText[1];
  int itemCount;
  bool atomic;
  int attempts;
  TimeSpan timeout;
  WireBuffer cursorRequest;

  // The response being read.
  byte[] payload;
  int position;
  int end;
  int resultsLeft;
  int nextItem;
  int nextStatement;
  bool stopped;

  // The cursor of the current result, when it has more rows than its response carried.
  bool cursorOpen;
  Stream stream;
  StatementText cursorText;

  ResultFlags flags;
  bool hasRows;

  public ZoneTreeSqlClientSession Session => session;

  /// <summary>The statement whose result is current.</summary>
  public ZoneTreeSqlClientStatement Statement { get; private set; }

  /// <summary>The index of the item (a statement of the execution) whose result is current.</summary>
  public int Item { get; private set; }

  /// <summary>The index, in its statement's text, of the statement whose result is current.</summary>
  public int StatementIndex { get; private set; }

  public ClientColumn[] Columns { get; private set; } = NoColumns;

  public BatchView Batch { get; } = new();

  public int Row { get; private set; } = -1;

  public bool IsDml => (flags & ResultFlags.IsDml) != 0;

  /// <summary>The current result has at least one row.</summary>
  public bool ResultHasRows => (flags & ResultFlags.HasRows) != 0;

  public long Changes { get; private set; }

  public long LastInsertRowid { get; private set; }

  /// <summary>True between the start and the last result.</summary>
  public bool Active { get; private set; }

  public void Set(ZoneTreeSqlClientStatement statement, TimeSpan timeout)
  {
    items[0] = statement;
    itemCount = 1;
    atomic = false;
    attempts = 1;
    this.timeout = timeout;
  }

  public void Set(IReadOnlyList<ZoneTreeSqlClientStatement> statements, bool atomic, int attempts, TimeSpan timeout)
  {
    if (items.Length < statements.Count)
    {
      items = new ZoneTreeSqlClientStatement[statements.Count];
      texts = new StatementText[statements.Count];
    }
    for (var i = 0; i < statements.Count; ++i)
      items[i] = statements[i];
    itemCount = statements.Count;
    this.atomic = atomic;
    this.attempts = attempts;
    this.timeout = timeout;
  }

  /// <summary>Sends the statements and reads the response, positioned before its first result.</summary>
  public ValueTask StartAsync(CancellationToken cancellationToken) => SendAsync(0, 0, cancellationToken);

  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
  async ValueTask SendAsync(int startItem, int startStatement, CancellationToken cancellationToken)
  {
    var request = session.BeginRequest();
    try
    {
      var executeFlags = atomic ? ExecuteFlags.Atomic : ExecuteFlags.None;
      if (session.ResetPending)
        executeFlags |= ExecuteFlags.Reset;
      request.WriteVarint((ulong)executeFlags);
      if (atomic)
        request.WriteVarint((ulong)Math.Max(1, attempts));
      request.WriteVarint(timeout <= TimeSpan.Zero ? 0UL : (ulong)Math.Max(1, (long)timeout.TotalMilliseconds));
      request.WriteVarint((ulong)Math.Max(0, session.FetchBytes));
      request.WriteVarint((ulong)(itemCount - startItem));
      for (var i = startItem; i < itemCount; ++i)
      {
        var text = texts[i] = session.Free(items[i].Text, this);
        items[i].WriteItem(request, i == startItem ? startStatement : 0, text);
      }
      var result = await ZoneTreeSqlClient.RequestAsync(session.Peer, WireProtocol.Service, WireProtocol.Execute, request, cancellationToken)
          .ConfigureAwait(false);
      session.ResetPending = false;
      Load(result.Payload);
    }
    catch (Exception e)
    {
      // The server may not hold what the request defined: define it again next time.
      session.Failed(e);
      Active = false;
      throw;
    }
    finally
    {
      session.EndRequest();
    }
    nextItem = startItem;
    nextStatement = startStatement;
    stopped = false;
    Active = true;
  }

  void Load(ReadOnlyMemory<byte> memory)
  {
    if (!MemoryMarshal.TryGetArray(memory, out var segment) || segment.Count == 0)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, "An empty response.");
    var reader = ZoneTreeSqlClient.OpenResponse(segment.AsSpan());
    payload = segment.Array;
    end = segment.Offset + segment.Count;
    try
    {
      resultsLeft = reader.ReadInt32();
    }
    catch (WireFormatException e)
    {
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, e.Message, e);
    }
    position = segment.Offset + reader.Position;
    // The session's state closes the response.
    session.InTransaction = (payload[end - 1] & (byte)SessionState.InTransaction) != 0;
    end -= 1;
  }

  /// <summary>
  /// Moves to the next statement's result; false after the last. Rows left of the current result are skipped
  /// (its cursor closed). A statement that failed throws its error here.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  public async ValueTask<bool> NextResultAsync(CancellationToken cancellationToken)
  {
    if (!Active)
      return false;
    if (cursorOpen)
      await CloseCursorAsync().ConfigureAwait(false);
    hasRows = false;
    Row = -1;
    if (resultsLeft == 0 && stopped && nextItem < itemCount)
      await SendAsync(nextItem, nextStatement, cancellationToken).ConfigureAwait(false);
    if (resultsLeft == 0)
    {
      Active = false;
      return false;
    }
    ReadResult();
    return true;
  }

  void ReadResult()
  {
    --resultsLeft;
    var reader = new WireReader(payload.AsSpan(position, end - position));
    var statement = items[nextItem];
    var text = texts[nextItem];
    var index = nextStatement;
    Statement = statement;
    Item = nextItem;
    StatementIndex = index;
    try
    {
      flags = (ResultFlags)reader.ReadByte();
      if ((flags & ResultFlags.LastOfItem) != 0)
      {
        ++nextItem;
        nextStatement = 0;
      }
      else
        ++nextStatement;
      if ((flags & ResultFlags.Error) != 0)
      {
        var error = WireError.Read(ref reader);
        resultsLeft = 0;
        stopped = false;
        Active = false;
        throw error;
      }
      if ((flags & ResultFlags.HasColumns) != 0)
      {
        var count = reader.ReadCount();
        var columns = new ClientColumn[count];
        for (var c = 0; c < count; ++c)
        {
          var name = reader.ReadString();
          var type = WireValue.ReadType(reader.ReadByte());
          columns[c] = new ClientColumn(name, type, reader.ReadString());
        }
        // The server sends a statement's columns once per number of the session, whatever statement object ran it.
        text.SetColumns(index, columns);
      }
      Columns = text.GetColumns(index) ?? NoColumns;
      if ((flags & ResultFlags.HasRows) != 0)
      {
        var at = position + reader.Position;
        var after = Batch.Load(payload, at, end);
        reader.Skip(after - at);
        hasRows = true;
        if (Batch.ColumnCount != Columns.Length)
          throw new WireFormatException("A batch's columns differ from its statement's.");
      }
      Changes = (long)reader.ReadVarint();
      LastInsertRowid = reader.ReadZigzag();
    }
    catch (WireFormatException e)
    {
      resultsLeft = 0;
      Active = false;
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, e.Message, e);
    }
    position += reader.Position;
    Row = -1;
    if ((flags & ResultFlags.HasMore) != 0)
    {
      cursorOpen = true;
      cursorText = text;
      session.CursorOpened(text, this);
      stopped = true;
      resultsLeft = 0;
    }
    else
      Publish();
  }

  /// <summary>The session sees a finished statement's changes and rowid.</summary>
  void Publish()
  {
    session.LastInsertRowid = LastInsertRowid;
    if (IsDml)
      session.Changes = Changes;
  }

  /// <summary>Moves to the next row of the current result; false after the last.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public ValueTask<bool> ReadAsync(CancellationToken cancellationToken)
  {
    if (!hasRows)
      return new ValueTask<bool>(false);
    if (++Row < Batch.Rows)
      return new ValueTask<bool>(true);
    if (!cursorOpen)
    {
      hasRows = false;
      return new ValueTask<bool>(false);
    }
    return ReadStreamAsync(cancellationToken);
  }

  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  async ValueTask<bool> ReadStreamAsync(CancellationToken cancellationToken)
  {
    try
    {
      if (stream == null)
      {
        // The pool's reset of the session closed every cursor of its last user.
        if (cursorText.CursorOwner != this)
        {
          await AbandonAsync().ConfigureAwait(false);
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "The result's cursor was closed with its connection.");
        }
        stream = await OpenStreamAsync(cancellationToken).ConfigureAwait(false);
      }
      while (true)
      {
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var kind = (StreamMessage)header[0];
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (length < 0)
          throw new WireFormatException("A stream message has a negative length.");
        // Each message has an array of its own: values read from it may outlive the next message.
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        switch (kind)
        {
          case StreamMessage.Batch:
            Batch.Load(body, 0, length);
            if (Batch.ColumnCount != Columns.Length)
              throw new WireFormatException("A batch's columns differ from its statement's.");
            Row = 0;
            if (Batch.Rows > 0)
              return true;
            continue;
          case StreamMessage.End:
            {
              var reader = new WireReader(body);
              flags = (flags & ~ResultFlags.IsDml) | ((ResultFlags)reader.ReadByte() & ResultFlags.IsDml);
              Changes = (long)reader.ReadVarint();
              LastInsertRowid = reader.ReadZigzag();
              session.InTransaction = (reader.ReadByte() & (byte)SessionState.InTransaction) != 0;
              Publish();
              // The server ended the statement's iteration itself.
              await ReleaseCursorAsync().ConfigureAwait(false);
              hasRows = false;
              return false;
            }
          case StreamMessage.Error:
            {
              var reader = new WireReader(body);
              var error = WireError.Read(ref reader);
              await ReleaseCursorAsync().ConfigureAwait(false);
              hasRows = false;
              stopped = false;
              Active = false;
              throw error;
            }
          default:
            throw new WireFormatException($"Unknown stream message {(int)kind}.");
        }
      }
    }
    catch (WireFormatException e)
    {
      await AbandonAsync().ConfigureAwait(false);
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, e.Message, e);
    }
    catch (Exception e) when (e is not ZoneTreeSqlException and not OperationCanceledException)
    {
      session.Broken = true;
      await AbandonAsync().ConfigureAwait(false);
      throw ZoneTreeSqlClient.Lost(e.Message, e);
    }
  }

  async ValueTask<Stream> OpenStreamAsync(CancellationToken cancellationToken)
  {
    var request = cursorRequest ??= new WireBuffer(32);
    request.Clear();
    request.WriteVarint((ulong)session.Id);
    request.WriteVarint((ulong)cursorText.Number);
    request.WriteVarint((ulong)Math.Max(0, session.FetchBytes));
    return await session.Peer.OpenStreamAsync(WireProtocol.Service, WireProtocol.CursorStream, request, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The server ended the cursor: its stream closes, and its number is free for other executions.</summary>
  async ValueTask ReleaseCursorAsync()
  {
    cursorOpen = false;
    session.CursorClosed(cursorText, this);
    cursorText = null;
    await DisposeStreamAsync().ConfigureAwait(false);
  }

  async ValueTask DisposeStreamAsync()
  {
    var s = stream;
    stream = null;
    if (s != null)
      await s.DisposeAsync().ConfigureAwait(false);
  }

  async ValueTask AbandonAsync()
  {
    hasRows = false;
    stopped = false;
    Active = false;
    await CloseCursorAsync().ConfigureAwait(false);
  }

  /// <summary>Stops the current result's cursor: the server ends the statement's iteration and its snapshot.</summary>
  async ValueTask CloseCursorAsync()
  {
    if (!cursorOpen)
      return;
    cursorOpen = false;
    var text = cursorText;
    cursorText = null;
    await DisposeStreamAsync().ConfigureAwait(false);
    // The pool's reset of the session closed it already.
    if (text.CursorOwner != this)
      return;
    var request = cursorRequest ??= new WireBuffer(32);
    request.Clear();
    request.WriteVarint((ulong)session.Id);
    request.WriteVarint((ulong)text.Number);
    try
    {
      await ZoneTreeSqlClient.RequestAsync(session.Peer, WireProtocol.ControlService, WireProtocol.CloseCursor, request, default)
          .ConfigureAwait(false);
    }
    catch (ZoneTreeSqlException)
    {
      // A lost connection took the cursor with it.
    }
    // Only now, with the server done with it, may another execution take the number.
    session.CursorClosed(text, this);
  }

  /// <summary>Ends the execution: an open cursor closes; statements the server had not reached do not run.</summary>
  public async ValueTask CloseAsync()
  {
    if (cursorOpen)
      await CloseCursorAsync().ConfigureAwait(false);
    hasRows = false;
    resultsLeft = 0;
    stopped = false;
    Active = false;
    Row = -1;
  }

  // ───────────────────────────── Values of the current row ─────────────────────────────
  //
  // The getters of the native statement and of the ADO.NET reader, converting as ZoneTreeSqlStatement's do. The
  // caller checks that there is a current row.

  /// <summary>True when the current row's value is NULL.</summary>
  public bool IsNull(int column) => Batch.IsNull(column, Row);

  /// <summary>The current row's value. TEXT and BLOB values point into the response: no copy.</summary>
  public SqlValue GetValue(int column) => Batch.GetValue(column, Row);

  /// <summary>The value as an integer, converted as <see cref="ZoneTreeSqlStatement.GetInt64"/> converts it; NULL reads as 0.</summary>
  public long GetInt64(int column)
  {
    var batch = Batch;
    var row = Row;
    if (batch.IsNull(column, row))
      return 0;
    return batch.ColumnType(column) switch
    {
      SqlType.Integer or SqlType.Boolean or SqlType.Date or SqlType.Time or SqlType.Timestamp => batch.GetInt64(column, row),
      _ => batch.GetValue(column, row).ToInt64(),
    };
  }

  /// <summary>The value as a double, converted as <see cref="ZoneTreeSqlStatement.GetDouble"/> converts it; NULL reads as 0.</summary>
  public double GetDouble(int column)
  {
    var batch = Batch;
    var row = Row;
    if (batch.IsNull(column, row))
      return 0;
    return batch.ColumnType(column) switch
    {
      SqlType.Real => batch.GetDouble(column, row),
      SqlType.Integer or SqlType.Boolean or SqlType.Date or SqlType.Time or SqlType.Timestamp => batch.GetInt64(column, row),
      _ => batch.GetValue(column, row).ToDouble(),
    };
  }

  /// <summary>The value as a decimal, converted as <see cref="ZoneTreeSqlStatement.GetDecimal"/> converts it; NULL reads as 0.</summary>
  public decimal GetDecimal(int column)
  {
    var batch = Batch;
    var row = Row;
    if (batch.IsNull(column, row))
      return 0;
    return batch.ColumnType(column) == SqlType.Decimal ? batch.GetDecimal(column, row) : batch.GetValue(column, row).ToDecimal();
  }

  /// <summary>The value's UTF-8 text, without making a string: TEXT and BLOB as they are, other types as text.</summary>
  public ReadOnlySpan<byte> GetUtf8(int column)
  {
    var batch = Batch;
    var row = Row;
    if (batch.IsNull(column, row))
      return default;
    if (batch.ColumnType(column) is SqlType.Text or SqlType.Blob)
      return batch.GetSpan(column, row);
    return Encoding.UTF8.GetBytes(batch.GetValue(column, row).ToString());
  }

  /// <summary>The value as a string: TEXT as it is, other types as text; null for NULL.</summary>
  public string GetString(int column)
  {
    var batch = Batch;
    var row = Row;
    if (batch.IsNull(column, row))
      return null;
    if (batch.ColumnType(column) == SqlType.Text)
      return Encoding.UTF8.GetString(batch.GetSpan(column, row));
    return batch.GetValue(column, row).ToString();
  }

  /// <summary>A copy of the value's bytes: BLOB and TEXT as they are, other types as UTF-8 text; null for NULL.</summary>
  public byte[] GetBlob(int column)
  {
    var batch = Batch;
    var row = Row;
    if (batch.IsNull(column, row))
      return null;
    if (batch.ColumnType(column) is SqlType.Text or SqlType.Blob)
      return batch.GetSpan(column, row).ToArray();
    return Encoding.UTF8.GetBytes(batch.GetValue(column, row).ToString());
  }
}
