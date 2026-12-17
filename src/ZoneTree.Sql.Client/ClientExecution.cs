using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using PureGate.Socket.Protocol;
using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Client;

/// <summary>
/// One execution of statements on the server, read result by result and row by row. It sends the execute request,
/// reads the results its response carries, streams the rest of a large result through its cursor, and when the
/// server stopped after that cursor, sends the remaining statements once the cursor is done. A large value sent as
/// a reference is read through value.stream while the reader stays on its row (<see cref="RemoteValue"/>). A native
/// statement, a batch and the ADO.NET reader all read through it; each owner reuses one.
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

  // The large values of the current batch's last row that came as references, by column, and a count of the
  // batches loaded, so a value can tell its batch from a later one.
  RemoteValue[] remoteValues;
  int loads;
  WireBuffer valueRequest;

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

  /// <summary>
  /// The next execution runs every statement to its end and receives no rows (<see cref="ExecuteFlags.Discard"/>),
  /// as ExecuteNonQuery and the native ExecuteAsync want; Set clears it.
  /// </summary>
  public bool Discard { get; set; }

  public void Set(ZoneTreeSqlClientStatement statement, TimeSpan timeout)
  {
    Discard = false;
    items[0] = statement;
    itemCount = 1;
    atomic = false;
    attempts = 1;
    this.timeout = timeout;
  }

  public void Set(IReadOnlyList<ZoneTreeSqlClientStatement> statements, bool atomic, int attempts, TimeSpan timeout)
  {
    Discard = false;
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
  public ValueTask StartAsync(CancellationToken cancellationToken, bool synchronous = false) =>
      // Only a dedicated caller waits directly on the socket. Pool workers use cooperative blocking.
      SendAsync(0, 0, cancellationToken, synchronous && !Thread.CurrentThread.IsThreadPoolThread);

  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
  async ValueTask SendAsync(int startItem, int startStatement, CancellationToken cancellationToken, bool synchronous = false)
  {
    var request = session.BeginRequest();
    try
    {
      var executeFlags = atomic ? ExecuteFlags.Atomic : ExecuteFlags.None;
      if (session.ResetPending)
        executeFlags |= ExecuteFlags.Reset;
      if (Discard)
        executeFlags |= ExecuteFlags.Discard;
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
      // Parameters travel inline; the server would close the connection on a message past its limit.
      if (request.Length > WireProtocol.MaxPayloadBytes)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.TooBig,
            $"string or blob too big: the statements and their parameters take {request.Length} bytes, and a request may take {WireProtocol.MaxPayloadBytes}");
      var result = await ZoneTreeSqlClient.RequestAsync(session.Peer, WireProtocol.Service, WireProtocol.Execute, request, cancellationToken, synchronous)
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
    await KeepStreamsAsync(cancellationToken).ConfigureAwait(false);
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
        // What the failure left in the session: a failed write reports the rows a FAIL conflict kept, or none.
        session.Changes = (long)reader.ReadVarint();
        session.LastInsertRowid = reader.ReadZigzag();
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
        ReleaseValues();
        ++loads;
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

  // A buffered step never crosses a batch boundary. ReadAsync owns advancing
  // past the last row, including retention of any open large-value streams.
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool TryReadBuffered()
  {
    if (!hasRows || Row + 1 >= Batch.Rows)
      return false;
    ++Row;
    return true;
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
    // The reader leaves the batch's last row, whose large values may have come as references.
    await KeepStreamsAsync(cancellationToken).ConfigureAwait(false);
    ReleaseValues();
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
            ++loads;
            Batch.Load(body, 0, length);
            if (Batch.ColumnCount != Columns.Length)
              throw new WireFormatException("A batch's columns differ from its statement's.");
            Row = 0;
            // The server ends the stream after a batch with references, its cursor held on the batch's last row
            // while the reader is there: the rows after it come in a stream opened again.
            if (Batch.HasReferences)
              await DisposeStreamAsync().ConfigureAwait(false);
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
              session.Changes = (long)reader.ReadVarint();
              session.LastInsertRowid = reader.ReadZigzag();
              session.InTransaction = (reader.ReadByte() & (byte)SessionState.InTransaction) != 0;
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
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      // Cancelled while a batch came: the result ends, as an interrupted statement's does, and its cursor closes
      // on the server (a stream read in part cannot go on). The session and its transaction go on.
      await AbandonAsync().ConfigureAwait(false);
      throw;
    }
    catch (SocketProtocolException e) when (e.ErrorCode != SocketProtocolError.ConnectionClosed)
    {
      // The transport ended the stream, as when it was cancelled while it opened: the result ends, as above.
      await AbandonAsync().ConfigureAwait(false);
      throw ZoneTreeSqlClient.Transport(e.ErrorCode, e.Message, cancellationToken);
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
    await KeepOnCloseAsync().ConfigureAwait(false);
    ReleaseValues();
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
    await KeepOnCloseAsync().ConfigureAwait(false);
    ReleaseValues();
    if (cursorOpen)
      await CloseCursorAsync().ConfigureAwait(false);
    hasRows = false;
    resultsLeft = 0;
    stopped = false;
    Active = false;
    Row = -1;
  }

  // ───────────────────────────── Large values ─────────────────────────────

  /// <summary>True while the reader is on the row of a value of batch <paramref name="load"/>: its last row, with its cursor open.</summary>
  internal bool IsOnRow(int load) => load == loads && cursorOpen && Row == Batch.Rows - 1;

  /// <summary>The current row's value of a column when it came as a reference and has not been read whole; else null.</summary>
  internal RemoteValue Remote(int column)
  {
    if (!Batch.IsReference(column, Row))
      return null;
    var value = Reference(column);
    return value.Whole == null ? value : null;
  }

  /// <summary>The reference of the current row's value of a column, which <see cref="BatchView.IsReference"/> confirmed.</summary>
  RemoteValue Reference(int column)
  {
    var values = remoteValues;
    if (values == null || values.Length <= column)
      remoteValues = values = new RemoteValue[Math.Max(column + 1, Batch.ColumnCount)];
    return values[column] ??= new RemoteValue(this, column, Batch.ReferenceLength(column), loads);
  }

  /// <summary>
  /// The reader is about to leave the row of the references, while the server still holds it: values whose
  /// GetStream streams are open are read whole first, so those streams read on after the reader moves.
  /// </summary>
  ValueTask KeepStreamsAsync(CancellationToken cancellationToken)
  {
    var values = remoteValues;
    if (values == null)
      return ValueTask.CompletedTask;
    foreach (var value in values)
    {
      if (value != null && value.HasOpenStreams)
        return KeepAllAsync(values, cancellationToken);
    }
    return ValueTask.CompletedTask;
  }

  /// <summary>
  /// Keeps open streams as the execution or its cursor closes: a failure, such as a lost connection, does not stop
  /// the close, and the streams report it when read.
  /// </summary>
  async ValueTask KeepOnCloseAsync()
  {
    try
    {
      await KeepStreamsAsync(default).ConfigureAwait(false);
    }
    catch (ZoneTreeSqlException)
    {
    }
  }

  static async ValueTask KeepAllAsync(RemoteValue[] values, CancellationToken cancellationToken)
  {
    // Each value is tried: one too big to keep does not stop the others. The first failure is reported.
    Exception failure = null;
    foreach (var value in values)
    {
      if (value == null)
        continue;
      try
      {
        await value.KeepStreamsAsync(cancellationToken).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception e)
      {
        failure ??= e;
      }
    }
    if (failure != null)
      ExceptionDispatchInfo.Throw(failure);
  }

  /// <summary>The reader leaves the row of the references: their streams from the server close.</summary>
  void ReleaseValues()
  {
    var values = remoteValues;
    if (values == null)
      return;
    for (var i = 0; i < values.Length; ++i)
    {
      values[i]?.Release();
      values[i] = null;
    }
  }

  /// <summary>Opens a value stream: bytes of the current row's large value at a column, from an offset, for a count.</summary>
  internal async ValueTask<Stream> OpenValueStreamAsync(int column, long offset, long count, CancellationToken cancellationToken)
  {
    // Serialized before the first await, so the buffer can serve the next stream.
    var request = valueRequest ??= new WireBuffer(32);
    request.Clear();
    request.WriteVarint((ulong)session.Id);
    request.WriteVarint((ulong)cursorText.Number);
    request.WriteVarint((ulong)column);
    request.WriteVarint((ulong)offset);
    request.WriteVarint((ulong)count);
    return await session.Peer.OpenStreamAsync(WireProtocol.Service, WireProtocol.ValueStream, request, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The exception of a value stream that failed outside the protocol's own errors.</summary>
  internal Exception ValueStreamFailed(Exception exception, CancellationToken cancellationToken)
  {
    switch (exception)
    {
      case WireFormatException:
        return new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, exception.Message, exception);
      case EndOfStreamException:
        return new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, "A large value's stream ended before its bytes.", exception);
      case SocketProtocolException transport when transport.ErrorCode != SocketProtocolError.ConnectionClosed:
        return ZoneTreeSqlClient.Transport(transport.ErrorCode, transport.Message, cancellationToken);
      default:
        session.Broken = true;
        return ZoneTreeSqlClient.Lost(exception.Message, exception);
    }
  }

  // ───────────────────────────── Values of the current row ─────────────────────────────
  //
  // The getters of the native statement and of the ADO.NET reader, converting as ZoneTreeSqlStatement's do. The
  // caller checks that there is a current row. A large value that came as a reference is read whole from the
  // server by the getters that return it whole, once per row.

  /// <summary>True when the current row's value is NULL.</summary>
  public bool IsNull(int column) => Batch.IsNull(column, Row);

  /// <summary>The current row's value. TEXT and BLOB values point into the response: no copy.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public SqlValue GetValue(int column)
  {
    var batch = Batch;
    var row = Row;
    if (!batch.IsReference(column, row))
      return batch.GetValue(column, row);
    var bytes = Reference(column).ReadAll(default);
    return batch.ColumnType(column) == SqlType.Text ? SqlValue.Text(bytes) : SqlValue.Blob(bytes);
  }

  /// <summary>The bytes of a TEXT or BLOB value, in the response or read whole from the server.</summary>
  ReadOnlySpan<byte> Bytes(int column, int row)
  {
    var batch = Batch;
    return batch.IsReference(column, row) ? Reference(column).ReadAll(default) : batch.GetSpan(column, row);
  }

  /// <summary>
  /// The length in bytes of the current row's value, as <see cref="ReadBytes"/> reads it: a BLOB's bytes, the UTF-8
  /// of TEXT or of another type's text; -1 for NULL. A large value that came as a reference is not read.
  /// </summary>
  public long GetLength(int column)
  {
    var batch = Batch;
    var row = Row;
    if (batch.IsNull(column, row))
      return -1;
    if (batch.IsReference(column, row))
      return batch.ReferenceLength(column);
    if (batch.ColumnType(column) is SqlType.Text or SqlType.Blob)
    {
      batch.GetBytes(column, row, out var length);
      return length;
    }
    return GetUtf8(column).Length;
  }

  /// <summary>
  /// Copies bytes of the current row's value from an offset, as <see cref="ZoneTreeSqlStatement.ReadBytes"/> does;
  /// a large value that came as a reference is read from the server, only the bytes asked for.
  /// </summary>
  public int ReadBytes(int column, long offset, Span<byte> destination)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(offset);
    if (Remote(column) is not { } value)
      return CopyPart(GetUtf8(column), offset, destination);
    var count = (int)Math.Clamp(value.Length - offset, 0, destination.Length);
    if (count == 0)
      return 0;
    // The bytes come into memory first: a span cannot wait for them.
    var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(count, 64 * 1024));
    try
    {
      var done = 0;
      while (done < count)
      {
        var n = RemoteValue.Wait(value.ReadAsync(offset + done, buffer.AsMemory(0, Math.Min(buffer.Length, count - done)), default));
        if (n == 0)
          break;
        buffer.AsSpan(0, n).CopyTo(destination[done..]);
        done += n;
      }
      return done;
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
    }
  }

  /// <summary>Copies bytes of the current row's value from an offset, as <see cref="ReadBytes"/> does, without waiting on the thread.</summary>
  public ValueTask<int> ReadBytesAsync(int column, long offset, Memory<byte> destination, CancellationToken cancellationToken)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(offset);
    return Remote(column) is { } value
        ? value.ReadAsync(offset, destination, cancellationToken)
        : new ValueTask<int>(CopyPart(GetUtf8(column), offset, destination.Span));
  }

  static int CopyPart(ReadOnlySpan<byte> value, long offset, Span<byte> destination)
  {
    if (offset >= value.Length)
      return 0;
    var n = Math.Min(destination.Length, value.Length - (int)offset);
    value.Slice((int)offset, n).CopyTo(destination);
    return n;
  }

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
      _ => GetValue(column).ToInt64(),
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
      _ => GetValue(column).ToDouble(),
    };
  }

  /// <summary>The value as a decimal, converted as <see cref="ZoneTreeSqlStatement.GetDecimal"/> converts it; NULL reads as 0.</summary>
  public decimal GetDecimal(int column)
  {
    var batch = Batch;
    var row = Row;
    if (batch.IsNull(column, row))
      return 0;
    return batch.ColumnType(column) == SqlType.Decimal ? batch.GetDecimal(column, row) : GetValue(column).ToDecimal();
  }

  /// <summary>The value's UTF-8 text, without making a string: TEXT and BLOB as they are, other types as text.</summary>
  public ReadOnlySpan<byte> GetUtf8(int column)
  {
    var batch = Batch;
    var row = Row;
    if (batch.IsNull(column, row))
      return default;
    if (batch.ColumnType(column) is SqlType.Text or SqlType.Blob)
      return Bytes(column, row);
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
      return Encoding.UTF8.GetString(Bytes(column, row));
    return GetValue(column).ToString();
  }

  /// <summary>A copy of the value's bytes: BLOB and TEXT as they are, other types as UTF-8 text; null for NULL.</summary>
  public byte[] GetBlob(int column)
  {
    var batch = Batch;
    var row = Row;
    if (batch.IsNull(column, row))
      return null;
    if (batch.ColumnType(column) is SqlType.Text or SqlType.Blob)
      return Bytes(column, row).ToArray();
    return Encoding.UTF8.GetBytes(batch.GetValue(column, row).ToString());
  }
}
