using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using PureGate.Socket.Protocol;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server;

/// <summary>
/// A client's session: one <see cref="ZoneTreeSqlSession"/> and its numbered statements. Requests run on the
/// PureGate.Socket worker that received them, one at a time per session (the gate); only a durable commit's sync
/// is awaited, through ZoneTree.Sql's asynchronous execution.
/// </summary>
sealed partial class ServerSession
{
  /// <summary>The rows of one batch at most, so a scan of narrow rows still streams.</summary>
  const int MaxBatchRows = 64 * 1024;

  /// <summary>The rows of a chunk staged at once, at most: a scan's chunk; a buffered result's goes in slices.</summary>
  const int SliceRows = 2048;

  /// <summary>Why the server ended a session, as its client is told.</summary>
  public const string KilledReason = "an administrator ended it";
  public const string ShutdownReason = "the server is shutting down";
  public const string UserRemovedReason = "its user was removed";

  /// <summary>How often closing a session interrupts its running statement again, until the statement lets go.</summary>
  static readonly TimeSpan InterruptRetry = TimeSpan.FromMilliseconds(50);

  readonly SemaphoreSlim gate = new(1, 1);
  // By number: a number costs only its statement, whatever its value, so a request cannot make the session hold
  // more than it defines.
  readonly Dictionary<int, ServerStatement> statements = [];
  // The session gate serializes execution, but a write can still be in progress
  // when the next request enters. Only the transport can release a sent buffer.
  sealed class ReplyBuffer() : WireBuffer(1024), IMemoryOwner<byte>
  {
    public volatile bool Sending;

    Memory<byte> IMemoryOwner<byte>.Memory => Array;
    void IDisposable.Dispose() => Sending = false;
  }

  ReplyBuffer response = new();
  readonly BatchWriter batch = new();
  readonly Func<ZoneTreeSqlSession, int> atomicBody;
  readonly ServerCore core;
  // A TEXT or BLOB value longer than this travels as a reference; the columns of the batch being staged that
  // may hold one, by their type, and the columns' types.
  readonly long largeValueBytes;
  int[] largeColumns = [];
  Types.SqlType[] columnTypes = [];
  // What each row of a chunk adds to the batch, measured before its columns are copied (MeasureRows), a slice of
  // the chunk at a time.
  long[] rowBytes;
  // The statements whose columns the response being built carries: forgotten again if it is cut back.
  readonly List<(ServerStatement Entry, int Index)> sentColumns = [];
  volatile bool closed;
  // Why the server ended the session; null when it is open, or its client or connection closed it.
  string endReason;
  // Statements whose iteration stays open for the client; changed under the gate.
  int openCursors;

  // What an administrator's session list shows: written by the session's requests, read without the gate.
  readonly long opened = Stopwatch.GetTimestamp();
  string runningSql;
  long runningSince;
  // The request in progress: the rows it sent, and its error, for the metrics and the slow-statement log.
  long rowsSent;
  int statementsRun;
  ZoneTreeSqlErrorCode? failure;
  long transactionSince;

  // At most the current item owns decoded collection parameters. Release the
  // last item on every exit, including a malformed frame or a failed retry.
  ServerStatement listOwner;

  internal void TrackLists(ServerStatement entry) => listOwner = entry;

  void ReleaseLists()
  {
    if (listOwner == null)
      return;
    listOwner.ReleaseLists();
    listOwner = null;
  }

  // The state of the atomic execution in progress, read by atomicBody.
  ReadOnlyMemory<byte> atomicPayload;
  int atomicOffset;
  int atomicItems;
  int atomicResultsStart;
  TimeSpan atomicTimeout;
  bool atomicDiscard;

  // The client opened the session read-only: a reset keeps it so.
  readonly bool readOnly;

  public ServerSession(long id, ServerConnection connection, ZoneTreeSqlSession sql, bool readOnly = false, string databaseName = null)
  {
    Id = id;
    Sql = sql;
    Connection = connection;
    DatabaseName = databaseName;
    this.readOnly = readOnly;
    core = connection.Core;
    largeValueBytes = Math.Max(0, core.Options.LargeValueBytes);
    atomicBody = RunAtomicBody;
    // The session's administration statements, and the zt_ functions it reads, know it through this.
    sql.Administration = new SqlAdministration(this);
  }

  public long Id { get; }

  public ZoneTreeSqlSession Sql { get; }

  public ServerConnection Connection { get; }

  /// <summary>The session is ending or has ended: it starts nothing, but a request may still run.</summary>
  public bool IsEnding => closed;

  /// <summary>The name the session opened its database by.</summary>
  public string DatabaseName { get; }

  internal void CursorChanged(bool opened) => openCursors += opened ? 1 : -1;

  /// <summary>
  /// Runs an execute request. Its layout (docs/protocol.md): flags, [attempts], timeout in milliseconds, the
  /// first batch's byte budget, the item count, then the items.
  /// </summary>
  public ValueTask<SocketResponse> ExecuteAsync(SocketRequest request, int offset, CancellationToken cancellationToken) =>
      ExecuteCoreAsync(request.Payload, offset, cancellationToken, request);

  /// <summary>The statements the session holds prepared.</summary>
  internal int StatementCount => statements.Values.Count(s => s.Statements.Count > 0);

  /// <summary>The response of the last execution.</summary>
  internal WireBuffer Response => response;

  /// <summary>The batch staged last.</summary>
  internal BatchWriter Batch => batch;

  /// <summary>Runs an execute request, writing its response into <see cref="Response"/>.</summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  internal async ValueTask<SocketResponse> ExecuteCoreAsync(ReadOnlyMemory<byte> payload, int offset, CancellationToken cancellationToken, SocketRequest request = null)
  {
    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      if (response.Sending)
        response = new ReplyBuffer();
      response.Clear();
      sentColumns.Clear();
      response.WriteByte((byte)WireStatus.Ok);
      runningSince = Stopwatch.GetTimestamp();
      rowsSent = 0;
      statementsRun = 0;
      failure = null;
      try
      {
        if (closed)
          throw Ended();
        if (core.IsDraining && openCursors == 0 && !Sql.InTransaction)
        {
          // A draining server lets transactions and cursors finish, and starts nothing new.
          EndLocked(ShutdownReason);
          throw Ended();
        }
        var reader = new WireReader(payload.Span, offset);
        var flags = (ExecuteFlags)reader.ReadCount();
        var attempts = (flags & ExecuteFlags.Atomic) != 0 ? Math.Max(1, reader.ReadCount()) : 1;
        var timeoutMs = reader.ReadVarint();
        if (timeoutMs > WireProtocol.MaxTimeoutMs)
          throw new WireFormatException("A timeout is out of range.");
        var budget = reader.ReadCount();
        if (budget == 0)
          budget = core.Options.FirstBatchBytes;
        var items = reader.ReadCount();
        offset = reader.Position;
        var timeout = TimeSpan.FromMilliseconds((long)timeoutMs);

        if ((flags & ExecuteFlags.Reset) != 0)
          Reset();
        // Define the whole batch even if execution stops early. Atomic retries also need
        // definitions in place before the first attempt. A single ordinary item defines itself.
        var atomic = (flags & ExecuteFlags.Atomic) != 0;
        if (items > 1 || atomic)
          Define(payload.Span, offset, items);

        var countAt = response.Reserve(4);
        int results;
        var discard = (flags & ExecuteFlags.Discard) != 0;
        if (atomic)
          results = await RunAtomicAsync(payload, offset, items, attempts, timeout, discard).ConfigureAwait(false);
        else
          results = await RunAsync(payload, offset, items, timeout, budget, discard, cancellationToken).ConfigureAwait(false);
        response.PatchInt32(countAt, results);
        statementsRun = results;
        // Ended while it ran: what its statements did may or may not stay, as when a connection is lost.
        if (closed)
          throw Ended();
        var inTransaction = Sql.InTransaction;
        if (!inTransaction)
          transactionSince = 0;
        else if (transactionSince == 0)
          transactionSince = runningSince;
        response.WriteByte((byte)(inTransaction ? SessionState.InTransaction : SessionState.None));
      }
      catch (Exception e)
      {
        // Every failure is the response: the protocol's errors as they are, any other exception as an Internal error,
        // never a request failed in the transport.
        Failed(e);
        ForgetColumnsFrom(0);
        response.Clear();
        response.WriteByte((byte)WireStatus.Error);
        WireError.Write(response, e);
      }
      if (request == null)
        return null;
      response.Sending = true;
      return request.SuccessOwned(response, response.Length);
    }
    finally
    {
      ReleaseLists();
      Report();
      runningSql = null;
      gate.Release();
    }
  }

  /// <summary>When the session's explicit transaction began (a Stopwatch timestamp), or 0 outside one.</summary>
  internal long TransactionSince => transactionSince;

  void Failed(Exception e) => failure ??= e switch
  {
    ZoneTreeSqlException z => z.Code,
    OperationCanceledException => ZoneTreeSqlErrorCode.Interrupt,
    WireFormatException => ZoneTreeSqlErrorCode.Protocol,
    _ => ZoneTreeSqlErrorCode.Internal,
  };

  /// <summary>The request's metrics, and its report when it was slow; nothing when neither is on.</summary>
  void Report()
  {
    var metrics = core.Metrics;
    if (metrics.Enabled)
      metrics.Executed(runningSince, statementsRun, rowsSent, failure);
    var threshold = core.Options.SlowStatementThreshold;
    if (threshold > TimeSpan.Zero && core.Options.SlowStatementLog is { } log)
    {
      var elapsed = Stopwatch.GetElapsedTime(runningSince);
      if (elapsed >= threshold)
      {
        try
        {
          log(new ZoneTreeSqlSlowStatement(Id, Connection.User, Connection.Client, DatabaseName, runningSql, elapsed, statementsRun, rowsSent, failure));
        }
        catch (Exception)
        {
          // The host's log must not fail the request.
        }
      }
    }
  }

  /// <summary>
  /// The error of a request to a session the server ended: <see cref="ZoneTreeSqlErrorCode.Connection"/>, as for a
  /// lost connection, so the client forgets the session (a pool does not hand it out again).
  /// </summary>
  ZoneTreeSqlException Ended() => endReason == null
      ? new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "The session is closed.")
      : new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Connection, $"The session was ended: {endReason}.");

  /// <summary>
  /// Returns the session to the state of a new one, as for a pooled session's next user: ZoneTree.Sql ends every
  /// iteration, rolls back, drops TEMP objects and restores settings; prepared statements and the restrictions
  /// of the user's role stay.
  /// </summary>
  void Reset()
  {
    Sql.Reset();
    foreach (var s in statements.Values)
      s.Cursor = -1;
    if (readOnly)
      Sql.ReadOnly = true;
  }

  /// <summary>The first pass over the items: defines the texts and keys they carry.</summary>
  void Define(ReadOnlySpan<byte> payload, int offset, int items)
  {
    var reader = new WireReader(payload, offset);
    for (var i = 0; i < items; ++i)
    {
      ReadItemHeader(ref reader, define: true, out _, out var count);
      for (var p = 0; p < count; ++p)
        SkipValue(ref reader);
    }
  }

  ServerStatement Entry(int number, bool create)
  {
    if (statements.TryGetValue(number, out var entry))
      return entry;
    if (!create)
      throw new WireFormatException($"The session has no statement {number}.");
    if (number < 1)
      throw new WireFormatException("A statement number is 1 or more.");
    if (statements.Count >= WireProtocol.MaxSessionStatements)
      throw new WireFormatException($"A session holds at most {WireProtocol.MaxSessionStatements} statements.");
    return statements[number] = new ServerStatement(this);
  }

  // Only the first pass installs the text. A batch may use the same statement with
  // different keys, so each pass applies the keys in force for this particular item.
  ServerStatement ReadItemHeader(ref WireReader reader, bool define, out int start, out int count)
  {
    var head = reader.ReadVarint();
    var itemFlags = (ItemFlags)(head & 7);
    var number = head >> 3;
    if (number == 0 || number > int.MaxValue)
      throw new WireFormatException("A statement number is out of range.");

    ServerStatement entry;
    if ((itemFlags & ItemFlags.HasText) == 0)
      entry = Entry((int)number, create: false);
    else if (define)
    {
      var sql = reader.ReadString() ?? string.Empty;
      entry = Entry((int)number, create: true);
      entry.CloseCursor();
      entry.Define(Sql, sql);
    }
    else
    {
      entry = Entry((int)number, create: false);
      reader.ReadStringBytes(out _);
    }

    start = (itemFlags & ItemFlags.HasStart) != 0 ? reader.ReadCount() : 0;
    count = reader.ReadCount();
    if ((itemFlags & ItemFlags.HasKeys) != 0)
      entry.ReadKeys(ref reader, count);
    return entry;
  }

  ServerStatement ReadItem(ReadOnlySpan<byte> payload, ref int offset, bool define, out int start)
  {
    var reader = new WireReader(payload, offset);
    ReleaseLists();
    var entry = ReadItemHeader(ref reader, define, out start, out var count);
    entry.ReadValues(ref reader, count);
    offset = reader.Position;
    // A text of no statements (empty, or only comments) runs nothing, as embedded; a start continues past one.
    if (start < 0 || start > 0 && start >= entry.Statements.Count)
      throw new WireFormatException($"The text has no statement {start}.");
    return entry;
  }

  static void SkipValue(ref WireReader reader)
  {
    var tag = reader.ReadByte();
    if ((tag & WireList.ListBit) != 0)
    {
      reader.Skip(reader.ReadInt32());
      return;
    }
    if ((tag & WireValue.NullBit) != 0)
      return;
    var type = WireValue.ReadType(tag);
    var width = WireValue.BatchWidth(type);
    if (width < 0)
      reader.ReadLengthPrefixed();
    else if (width > 0)
      reader.Skip(type is Types.SqlType.Decimal or Types.SqlType.Uuid ? 16 : 8);
  }

  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  async ValueTask<int> RunAsync(ReadOnlyMemory<byte> payload, int offset, int items, TimeSpan timeout, int budget, bool discard, CancellationToken cancellationToken)
  {
    var results = 0;
    for (var i = 0; i < items; ++i)
    {
      var entry = ReadItem(payload.Span, ref offset, define: items == 1, out var start);
      entry.CloseCursor();
      for (var s = start; s < entry.Statements.Count; ++s)
      {
        ++results;
        var run = discard
            ? await DiscardStatementAsync(entry, s, timeout, cancellationToken).ConfigureAwait(false)
            : await RunStatementAsync(entry, s, timeout, budget, cancellationToken).ConfigureAwait(false);
        if (!run)
          return results;
      }
    }
    return results;
  }

  /// <summary>
  /// Runs one statement and writes its result. Returns false when the execution stops here: the statement
  /// failed, or its cursor stays open.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  async ValueTask<bool> RunStatementAsync(ServerStatement entry, int index, TimeSpan timeout, int budget, CancellationToken cancellationToken)
  {
    var statement = entry.Statements[index];
    var flagsAt = response.Reserve(1);
    var flags = index == entry.Statements.Count - 1 ? ResultFlags.LastOfItem : ResultFlags.None;
    var columnsMark = sentColumns.Count;
    runningSql = entry.Sql;
    try
    {
      if (closed)
        throw Ended();
      statement.Reset();
      entry.Bind(index);
      if (statement.Timeout != timeout)
        statement.Timeout = timeout;
      var step = statement.StepAsync(cancellationToken);
      var hasRow = step.IsCompletedSuccessfully ? step.Result : await step.ConfigureAwait(false);
      var columns = statement.ColumnCount;
      if (columns > 0 && entry.ColumnsChanged(index, statement, columns))
      {
        flags |= ResultFlags.HasColumns;
        sentColumns.Add((entry, index));
        WriteColumns(statement, columns);
      }
      var more = false;
      if (hasRow)
      {
        flags |= ResultFlags.HasRows;
        var stage = StageAsync(statement, columns, budget, MaxBatchRows, cancellationToken);
        more = stage.IsCompletedSuccessfully ? stage.Result : await stage.ConfigureAwait(false);
        batch.WriteTo(response);
        rowsSent += batch.Rows;
        if (more)
        {
          flags |= ResultFlags.HasMore;
          entry.Cursor = index;
          // The batch's last row has references: the cursor stays on it while the client reads its values.
          if (batch.HasReferences)
            entry.HoldRow();
        }
      }
      if (!more && IsDml(statement))
        flags |= ResultFlags.IsDml;
      response.WriteVarint((flags & ResultFlags.IsDml) != 0 ? (ulong)Sql.Changes : 0);
      response.WriteZigzag(Sql.LastInsertRowid);
      response.Array[flagsAt] = (byte)flags;
      return !more;
    }
    catch (Exception e) when (e is not WireFormatException)
    {
      ForgetColumnsFrom(columnsMark);
      Failed(e);
      response.Truncate(flagsAt + 1);
      response.Array[flagsAt] = (byte)(ResultFlags.Error | (flags & ResultFlags.LastOfItem));
      WireError.Write(response, e);
      WriteFailureState(response);
      entry.Cursor = -1;
      ResetQuietly(statement);
      return false;
    }
  }

  /// <summary>
  /// Runs one statement to its end without sending its rows (<see cref="ExecuteFlags.Discard"/>), and writes its
  /// result: its changes and the last rowid. Returns false when it failed: the execution stops here.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  async ValueTask<bool> DiscardStatementAsync(ServerStatement entry, int index, TimeSpan timeout, CancellationToken cancellationToken)
  {
    var statement = entry.Statements[index];
    var flagsAt = response.Reserve(1);
    var flags = index == entry.Statements.Count - 1 ? ResultFlags.LastOfItem : ResultFlags.None;
    // The session list and the slow-statement log show it as they show a statement that sends rows.
    runningSql = entry.Sql;
    try
    {
      statement.Reset();
      entry.Bind(index);
      if (statement.Timeout != timeout)
        statement.Timeout = timeout;
      var run = statement.ExecuteAsync(cancellationToken);
      var changes = run.IsCompletedSuccessfully ? run.Result : await run.ConfigureAwait(false);
      if (IsDml(statement))
        flags |= ResultFlags.IsDml;
      response.WriteVarint((flags & ResultFlags.IsDml) != 0 ? (ulong)changes : 0);
      response.WriteZigzag(Sql.LastInsertRowid);
      response.Array[flagsAt] = (byte)flags;
      return true;
    }
    catch (Exception e) when (e is not WireFormatException)
    {
      Failed(e);
      response.Truncate(flagsAt + 1);
      response.Array[flagsAt] = (byte)(ResultFlags.Error | (flags & ResultFlags.LastOfItem));
      WireError.Write(response, e);
      WriteFailureState(response);
      ResetQuietly(statement);
      return false;
    }
  }

  /// <summary>
  /// Stages the current row and the rows after it into <see cref="batch"/>, a chunk's columns at a time, until the
  /// budget fills or the rows end. Returns true when rows remain: the statement is then positioned on the next row to send, or, when the
  /// batch <see cref="BatchWriter.HasReferences"/>, on its last row, whose large values the client reads next.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  internal async ValueTask<bool> StageAsync(ZoneTreeSqlStatement statement, int columns, long budget, int maxRows, CancellationToken cancellationToken)
  {
    batch.Begin(columns);
    var large = LargeColumns(statement, columns);
    while (true)
    {
      var fit = StageChunk(statement, columns, large, budget, maxRows);
      if (fit != RowFit.Staged)
        return true;
      var full = batch.Rows >= maxRows || batch.Bytes >= budget;
      var step = statement.StepAsync(cancellationToken);
      var more = step.IsCompletedSuccessfully ? step.Result : await step.ConfigureAwait(false);
      if (!more)
        return false;
      if (full)
        return true;
    }
  }

  /// <summary>
  /// Stages every remaining row, for a statement of an atomic execution: its rows are read inside its transaction,
  /// so every value travels with its row, and the response must fit a message.
  /// </summary>
  internal void StageAll(ZoneTreeSqlStatement statement, int columns)
  {
    batch.Begin(columns);
    var large = LargeColumns(statement, columns);
    do
    {
      var count = Math.Min(statement.ChunkRows, SliceRows);
      if (CanCopy(statement, columns, count))
      {
        // A value that cannot fit is refused before it is read, and so is a row past the response's limit.
        var staged = MeasureRows(statement, columns, count, WireProtocol.MaxPayloadBytes, WireProtocol.MaxPayloadBytes - response.Length + 1L, out var full);
        if (full || staged < count)
          throw ResponseTooBig();
        CopyRows(statement, columns, count);
        statement.Advance(count - 1);
        continue;
      }
      for (var i = 0; i < count; ++i)
      {
        if (i > 0)
          statement.Advance(1);
        StageRowOfAll(statement, columns, large);
      }
    }
    while (statement.Step());
  }

  /// <summary>Stages the current row for <see cref="StageAll"/>, through the getters.</summary>
  void StageRowOfAll(ZoneTreeSqlStatement statement, int columns, int large)
  {
    for (var i = 0; i < large; ++i)
    {
      if (statement.GetLength(largeColumns[i]) > WireProtocol.MaxPayloadBytes)
        throw ResponseTooBig();
    }
    if (StageRow(statement, columns, 0) != RowFit.Staged)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Mismatch,
          "A result column changed its type between rows, which an atomic execution cannot send in one batch.");
    if (response.Length + batch.Bytes > WireProtocol.MaxPayloadBytes)
      throw ResponseTooBig();
  }

  /// <summary>
  /// Stages the current row and the rows after it in the current chunk, copying each column's values at once, until the
  /// batch is full or the chunk ends; a row with a value past the limit ends the batch, staged with references. Leaves
  /// the statement on the last row staged, or on the row that did not fit. A chunk the copy cannot take as the getters
  /// would read it goes a row at a time (<see cref="StageRows"/>).
  /// </summary>
  RowFit StageChunk(ZoneTreeSqlStatement statement, int columns, int large, long budget, int maxRows)
  {
    var count = Math.Min(Math.Min(statement.ChunkRows, maxRows - batch.Rows), SliceRows);
    if (!CanCopy(statement, columns, count))
      return StageRows(statement, columns, large, count, budget, maxRows);
    var staged = MeasureRows(statement, columns, count, largeValueBytes, budget, out var full);
    CopyRows(statement, columns, staged);
    if (!full && staged < count)
    {
      statement.Advance(staged);
      return StageRowWithReferences(statement, columns);
    }
    statement.Advance(staged - 1);
    return RowFit.Staged;
  }

  /// <summary>
  /// Stages up to <paramref name="count"/> rows of the current chunk a row at a time, through the getters, as
  /// <see cref="StageChunk"/> does, and leaves the statement where it does.
  /// </summary>
  RowFit StageRows(ZoneTreeSqlStatement statement, int columns, int large, int count, long budget, int maxRows)
  {
    for (var i = 0; ; ++i)
    {
      var fit = StageRow(statement, columns, large);
      if (fit != RowFit.Staged || i == count - 1 || batch.Rows >= maxRows || batch.Bytes >= budget)
        return fit;
      statement.Advance(1);
    }
  }

  /// <summary>
  /// True when the first <paramref name="count"/> rows of the current chunk can be copied as the getters read them: each
  /// column's values have its type (<see cref="columnTypes"/>), or are all NULL, and fit the batch's column
  /// (<see cref="BatchWriter.CanAddRows"/>).
  /// </summary>
  bool CanCopy(ZoneTreeSqlStatement statement, int columns, int count)
  {
    for (var c = 0; c < columns; ++c)
    {
      var values = statement.GetChunkColumn(c);
      if (values.Type != columnTypes[c] && !(values.Type == Types.SqlType.Null && AllNull(values, count)) || !batch.CanAddRows(c, values, count))
        return false;
    }
    return true;
  }

  static bool AllNull(ZoneTreeSqlChunkColumn values, int count)
  {
    for (var i = 0; i < count; ++i)
    {
      if (!values.IsNull(i))
        return false;
    }
    return true;
  }

  /// <summary>
  /// How many of the first <paramref name="count"/> rows of the current chunk go into the batch: the rows up to the one
  /// that brings its bytes to <paramref name="budget"/>, which sets <paramref name="full"/>, or the rows before the first
  /// with a TEXT or BLOB value longer than <paramref name="large"/>.
  /// </summary>
  int MeasureRows(ZoneTreeSqlStatement statement, int columns, int count, long large, long budget, out bool full)
  {
    var bytes = (rowBytes ??= new long[SliceRows]).AsSpan(0, count);
    bytes.Clear();
    long perRow = 0;
    var limit = count;
    for (var c = 0; c < columns; ++c)
      limit = batch.MeasureRows(c, statement.GetChunkColumn(c), limit, large, bytes, ref perRow);
    var total = batch.Bytes;
    for (var i = 0; i < limit; ++i)
    {
      total += perRow + bytes[i];
      if (total >= budget)
      {
        full = true;
        return i + 1;
      }
    }
    full = false;
    return limit;
  }

  /// <summary>Copies the first <paramref name="count"/> rows of the current chunk into the batch, a column at a time.</summary>
  void CopyRows(ZoneTreeSqlStatement statement, int columns, int count)
  {
    for (var c = 0; c < columns; ++c)
      batch.AddRows(c, statement.GetChunkColumn(c), count);
    batch.CommitRows(count);
  }

  static ZoneTreeSqlException ResponseTooBig() => new(ZoneTreeSqlErrorCode.TooBig,
      $"The results of an atomic execution are larger than a response may be ({WireProtocol.MaxMessageBytes / (1024 * 1024)} MiB): read large values outside an atomic batch.");

  /// <summary>How a row went into the batch.</summary>
  enum RowFit
  {
    /// <summary>Added.</summary>
    Staged,

    /// <summary>Not added: a value's type does not fit its column in the batch. The row starts the next batch.</summary>
    Unfit,

    /// <summary>Added with references to its large values: the batch ends with it, and the cursor stays on it.</summary>
    Held,
  }

  /// <summary>
  /// Records the types of a result's columns into <see cref="columnTypes"/>, and the columns that may hold large values,
  /// the TEXT and BLOB ones, into <see cref="largeColumns"/>; returns how many of those there are.
  /// </summary>
  int LargeColumns(ZoneTreeSqlStatement statement, int columns)
  {
    if (largeColumns.Length < columns)
    {
      largeColumns = new int[columns];
      columnTypes = new Types.SqlType[columns];
    }
    var count = 0;
    for (var c = 0; c < columns; ++c)
    {
      var type = statement.GetColumnType(c);
      columnTypes[c] = type;
      if (type is Types.SqlType.Text or Types.SqlType.Blob)
        largeColumns[count++] = c;
    }
    return count;
  }

  /// <summary>
  /// Stages the current row. The first <paramref name="large"/> columns of <see cref="largeColumns"/> are checked
  /// for a value past the limit, by its length, before any value is read: a large value stored out of row stays
  /// unread.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  RowFit StageRow(ZoneTreeSqlStatement statement, int columns, int large)
  {
    for (var i = 0; i < large; ++i)
    {
      if (statement.GetLength(largeColumns[i]) > largeValueBytes)
        return StageRowWithReferences(statement, columns);
    }
    batch.BeginRow();
    for (var c = 0; c < columns; ++c)
    {
      if (!batch.Add(c, statement.GetValue(c)))
      {
        batch.RollbackRow();
        return RowFit.Unfit;
      }
    }
    batch.CommitRow();
    return RowFit.Staged;
  }

  /// <summary>Stages the current row with references in place of its values past the limit; the batch ends with it.</summary>
  RowFit StageRowWithReferences(ZoneTreeSqlStatement statement, int columns)
  {
    batch.BeginRow();
    for (var c = 0; c < columns; ++c)
    {
      var type = statement.GetColumnType(c);
      long length;
      var fits = type is Types.SqlType.Text or Types.SqlType.Blob && (length = statement.GetLength(c)) > largeValueBytes
          ? batch.AddReference(c, type, length)
          : batch.Add(c, statement.GetValue(c));
      if (!fits)
      {
        batch.RollbackRow();
        return RowFit.Unfit;
      }
    }
    batch.CommitRow();
    return RowFit.Held;
  }

  /// <summary>Forgets the columns recorded as sent since <paramref name="mark"/>: the response no longer carries them.</summary>
  void ForgetColumnsFrom(int mark)
  {
    for (var i = sentColumns.Count - 1; i >= mark; --i)
      sentColumns[i].Entry.ForgetColumns(sentColumns[i].Index);
    sentColumns.RemoveRange(mark, sentColumns.Count - mark);
  }

  void WriteColumns(ZoneTreeSqlStatement statement, int columns)
  {
    response.WriteVarint((ulong)columns);
    for (var c = 0; c < columns; ++c)
    {
      response.WriteString(statement.GetName(c));
      response.WriteByte((byte)statement.GetColumnType(c));
      response.WriteString(statement.GetDeclaredType(c));
    }
  }

  /// <summary>
  /// What a failed statement left in the session, written after its error as a result writes it after its rows:
  /// changes() and the last rowid, as embedded ZoneTree.Sql reads them. A failed write reports the rows that a FAIL
  /// conflict kept, or none.
  /// </summary>
  void WriteFailureState(WireBuffer output)
  {
    output.WriteVarint((ulong)Sql.Changes);
    output.WriteZigzag(Sql.LastInsertRowid);
  }

  static bool IsDml(ZoneTreeSqlStatement statement) =>
      statement.Kind is ZoneTreeSqlStatementKind.Insert or ZoneTreeSqlStatementKind.Update or ZoneTreeSqlStatementKind.Delete;

  static void ResetQuietly(ZoneTreeSqlStatement statement)
  {
    try
    {
      statement.Reset();
    }
    catch (ZoneTreeSqlException)
    {
    }
  }

  // ───────────────────────────── Atomic executions ─────────────────────────────

  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  async ValueTask<int> RunAtomicAsync(ReadOnlyMemory<byte> payload, int offset, int items, int attempts, TimeSpan timeout, bool discard)
  {
    // ZoneTree.Sql runs an atomic body in a transaction of its own, which the session's open one would contain.
    if (Sql.InTransaction)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "An atomic execution is a transaction of its own: it cannot run in the session's open transaction.");
    atomicDiscard = discard;
    atomicPayload = payload;
    atomicOffset = offset;
    atomicItems = items;
    atomicTimeout = timeout;
    atomicResultsStart = response.Length;
    try
    {
      return await Sql.ExecuteAsync(atomicBody, attempts).ConfigureAwait(false);
    }
    catch (Exception e) when (e is ZoneTreeSqlException)
    {
      // The transaction rolled back: one result, the error.
      Failed(e);
      ForgetColumnsFrom(0);
      response.Truncate(atomicResultsStart);
      response.WriteByte((byte)ResultFlags.Error);
      WireError.Write(response, e);
      WriteFailureState(response);
      return 1;
    }
    finally
    {
      atomicPayload = default;
    }
  }

  /// <summary>One attempt of an atomic execution, inside the transaction ZoneTree.Sql runs it in.</summary>
  int RunAtomicBody(ZoneTreeSqlSession session)
  {
    // An attempt after a conflict starts over: what the last attempt wrote is gone, its columns too.
    ForgetColumnsFrom(0);
    response.Truncate(atomicResultsStart);
    var offset = atomicOffset;
    var results = 0;
    for (var i = 0; i < atomicItems; ++i)
    {
      var entry = ReadItem(atomicPayload.Span, ref offset, define: false, out var start);
      entry.CloseCursor();
      for (var s = start; s < entry.Statements.Count; ++s)
      {
        ++results;
        RunAtomicStatement(entry, s);
      }
    }
    return results;
  }

  void RunAtomicStatement(ServerStatement entry, int index)
  {
    var statement = entry.Statements[index];
    var flagsAt = response.Reserve(1);
    var flags = index == entry.Statements.Count - 1 ? ResultFlags.LastOfItem : ResultFlags.None;
    runningSql = entry.Sql;
    if (closed)
      throw Ended();
    statement.Reset();
    entry.Bind(index);
    if (statement.Timeout != atomicTimeout)
      statement.Timeout = atomicTimeout;
    if (atomicDiscard)
    {
      var changes = statement.Execute();
      if (IsDml(statement))
        flags |= ResultFlags.IsDml;
      response.WriteVarint((flags & ResultFlags.IsDml) != 0 ? (ulong)changes : 0);
      response.WriteZigzag(Sql.LastInsertRowid);
      response.Array[flagsAt] = (byte)flags;
      return;
    }
    var hasRow = statement.Step();
    var columns = statement.ColumnCount;
    if (columns > 0 && entry.ColumnsChanged(index, statement, columns))
    {
      flags |= ResultFlags.HasColumns;
      sentColumns.Add((entry, index));
      WriteColumns(statement, columns);
    }
    if (hasRow)
    {
      flags |= ResultFlags.HasRows;
      StageAll(statement, columns);
      batch.WriteTo(response);
      rowsSent += batch.Rows;
    }
    if (IsDml(statement))
      flags |= ResultFlags.IsDml;
    response.WriteVarint((flags & ResultFlags.IsDml) != 0 ? (ulong)Sql.Changes : 0);
    response.WriteZigzag(Sql.LastInsertRowid);
    response.Array[flagsAt] = (byte)flags;
  }

  // ───────────────────────────── Cursors ─────────────────────────────

  public CursorStream OpenCursorStream(int number, int batchBytes)
  {
    if (!statements.TryGetValue(number, out var entry) || entry.Cursor < 0)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, $"Statement {number} has no open cursor.");
    return new CursorStream(this, entry, batchBytes > 0 ? batchBytes : core.Options.StreamBatchBytes);
  }

  /// <summary>
  /// Writes the cursor's next message into <paramref name="output"/>: a batch, then its end or error. Returns false
  /// after the last message of the stream: the end, an error, or a batch with references, after which the cursor
  /// stays on the batch's last row until the client opens the stream again.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  internal async ValueTask<bool> NextCursorMessageAsync(ServerStatement entry, int batchBytes, WireBuffer output, CancellationToken cancellationToken)
  {
    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      output.Clear();
      var index = entry.Cursor;
      if (closed || index < 0)
      {
        var at = BeginMessage(output, StreamMessage.Error);
        WireError.Write(output, closed ? Ended() : new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "The cursor was closed."));
        WriteFailureState(output);
        output.WriteByte((byte)(Sql.InTransaction ? SessionState.InTransaction : SessionState.None));
        EndMessage(output, at);
        return false;
      }
      var statement = entry.Statements[index];
      runningSql = entry.Sql;
      runningSince = Stopwatch.GetTimestamp();
      try
      {
        var more = true;
        if (entry.SentRow != 0)
        {
          // The client has the row the cursor stayed on: the rows after it follow.
          entry.LeaveRow();
          var step = statement.StepAsync(cancellationToken);
          more = step.IsCompletedSuccessfully ? step.Result : await step.ConfigureAwait(false);
        }
        if (more)
        {
          var stage = StageAsync(statement, statement.ColumnCount, batchBytes, MaxBatchRows, cancellationToken);
          more = stage.IsCompletedSuccessfully ? stage.Result : await stage.ConfigureAwait(false);
          var batchAt = BeginMessage(output, StreamMessage.Batch);
          batch.WriteTo(output);
          if (core.Metrics.Enabled)
            core.Metrics.Streamed(batch.Rows);
          EndMessage(output, batchAt);
          if (more)
          {
            if (!batch.HasReferences)
              return true;
            // The stream ends here, and the cursor stays on the batch's last row while the client reads its large
            // values: the producer of a stream reads ahead of its consumer, so it must not step past the row.
            entry.HoldRow();
            return false;
          }
        }
        entry.Cursor = -1;
        var dml = IsDml(statement);
        var at = BeginMessage(output, StreamMessage.End);
        output.WriteByte((byte)(dml ? ResultFlags.IsDml : ResultFlags.None));
        output.WriteVarint(dml ? (ulong)Sql.Changes : 0);
        output.WriteZigzag(Sql.LastInsertRowid);
        output.WriteByte((byte)(Sql.InTransaction ? SessionState.InTransaction : SessionState.None));
        EndMessage(output, at);
        return false;
      }
      catch (Exception e)
      {
        output.Clear();
        var at = BeginMessage(output, StreamMessage.Error);
        WireError.Write(output, closed ? Ended() : e);
        WriteFailureState(output);
        output.WriteByte((byte)(Sql.InTransaction ? SessionState.InTransaction : SessionState.None));
        EndMessage(output, at);
        entry.Cursor = -1;
        ResetQuietly(statement);
        return false;
      }
    }
    finally
    {
      runningSql = null;
      gate.Release();
    }
  }

  /// <summary>A stream message: its kind, then the length of its body, filled in by <see cref="EndMessage"/>.</summary>
  static int BeginMessage(WireBuffer output, StreamMessage kind)
  {
    output.WriteByte((byte)kind);
    return output.Reserve(4);
  }

  static void EndMessage(WireBuffer output, int lengthAt) => output.PatchInt32(lengthAt, output.Length - lengthAt - 4);

  // ───────────────────────────── Large values ─────────────────────────────

  public ValueStream OpenValueStream(int number, int column, long offset, long count) =>
      new(this, number, column, offset, count);

  /// <summary>
  /// Writes a value stream's next message into <paramref name="destination"/>: the next bytes of the value, read
  /// from the row the cursor stays on, or an error. Returns the bytes written; 0 after the last message.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  internal async ValueTask<int> NextValueMessageAsync(ValueStream stream, Memory<byte> destination, CancellationToken cancellationToken)
  {
    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      var number = stream.Number;
      statements.TryGetValue(number, out var entry);
      // Under the gate, the cursor stays where it is while the bytes are read.
      if (closed || entry == null || entry.Cursor < 0 || entry.SentRow == 0 || stream.Row != 0 && stream.Row != entry.SentRow)
        return stream.Fail(destination, new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse,
            "The value's row is no longer current: the reader moved on, or its cursor closed."));
      var statement = entry.Statements[entry.Cursor];
      if (stream.Row == 0)
      {
        if ((uint)stream.Column >= (uint)statement.ColumnCount)
          return stream.Fail(destination, new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Range, $"The result has no column {stream.Column}."));
        stream.Start(entry.SentRow, Math.Max(0, statement.GetLength(stream.Column)));
        if (stream.Finished)
          return 0;
      }
      return stream.Write(statement, destination);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      return stream.Fail(destination, e);
    }
    finally
    {
      gate.Release();
    }
  }

  public async ValueTask<SocketResponse> CloseCursorAsync(int number)
  {
    await gate.WaitAsync().ConfigureAwait(false);
    try
    {
      if (statements.TryGetValue(number, out var entry))
        entry.CloseCursor();
    }
    finally
    {
      gate.Release();
    }
    return SocketResponse.Success();
  }

  /// <summary>Closes the session: a running statement is interrupted, and what it had not committed rolls back.</summary>
  public ValueTask CloseAsync() => EndAsync(null);

  /// <summary>
  /// Ends the session, as <see cref="CloseAsync"/> does, telling its client why at its next request (or in the
  /// response of the request it interrupts). Idempotent; the first reason stays.
  /// </summary>
  public async ValueTask EndAsync(string reason)
  {
    if (reason != null)
      Interlocked.CompareExchange(ref endReason, reason, null);
    closed = true;
    CancelImport();
    Sql.Interrupt();
    // A statement that started just as the session closed, after an interrupt that no statement took, runs on
    // (ZoneTree.Sql drops a stale interrupt): interrupt again until the running request lets the session go.
    while (!await gate.WaitAsync(InterruptRetry).ConfigureAwait(false))
      Sql.Interrupt();
    try
    {
      Release();
    }
    finally
    {
      gate.Release();
    }
  }

  /// <summary>
  /// Ends the session if nothing of it is running and it holds no transaction or cursor, as a drain does; true
  /// when the session is closed now.
  /// </summary>
  public bool TryEndIfIdle(string reason)
  {
    if (!gate.Wait(0))
      return false;
    try
    {
      if (!closed)
      {
        if (openCursors > 0 || Sql.InTransaction)
          return false;
        EndLocked(reason);
      }
      return true;
    }
    finally
    {
      gate.Release();
    }
  }

  /// <summary>
  /// Ends the session once its running request lets go of it, without interrupting that request: the session whose
  /// SHUTDOWN drained the server, whose response is complete by then. Its client learns at its next request.
  /// </summary>
  public async Task EndOnceIdleAsync(string reason)
  {
    await gate.WaitAsync().ConfigureAwait(false);
    try
    {
      if (!closed)
        EndLocked(reason);
    }
    finally
    {
      gate.Release();
    }
  }

  /// <summary>Ends the session from under its gate.</summary>
  void EndLocked(string reason)
  {
    Interlocked.CompareExchange(ref endReason, reason, null);
    closed = true;
    Release();
  }

  /// <summary>
  /// Lets go of what the session holds: its statements and the ZoneTree.Sql session, whose transaction rolls back. It
  /// is one of the server's sessions until then, so that whoever closes its database waits for it.
  /// </summary>
  void Release()
  {
    try
    {
      foreach (var s in statements.Values)
        s.Dispose();
      statements.Clear();
      openCursors = 0;
      Sql.Dispose();
    }
    finally
    {
      core.Sessions.TryRemove(Id, out _);
    }
  }

  /// <summary>
  /// The session as an administrator's list shows it, read without the gate: a running request changes it
  /// meanwhile, so it is a moment's view. The times are in milliseconds up to <paramref name="now"/>, a Stopwatch
  /// timestamp; the transaction's is 0 outside one, and the statement's 0 when none runs.
  /// </summary>
  internal SessionInfo Info(long now)
  {
    var sql = runningSql;
    var since = runningSince;
    var transaction = transactionSince;
    var inTransaction = !closed && Sql.InTransaction;
    return new SessionInfo(Id, Connection.User, DatabaseName, Connection.ApplicationName, Connection.Client, inTransaction, readOnly || Sql.ReadOnly,
        Milliseconds(opened, now), inTransaction && transaction != 0 ? Milliseconds(transaction, now) : 0, sql, sql != null ? Milliseconds(since, now) : 0,
        Math.Max(0, openCursors));
  }

  /// <summary>The session as admin.sessions shows it (docs/protocol.md).</summary>
  internal void WriteInfo(WireBuffer output, long now)
  {
    var info = Info(now);
    var flags = SessionInfoFlags.None;
    if (info.InTransaction)
      flags |= SessionInfoFlags.InTransaction;
    if (info.ReadOnly)
      flags |= SessionInfoFlags.ReadOnly;
    if (info.Statement != null)
      flags |= SessionInfoFlags.Running;
    output.WriteVarint((ulong)info.Id);
    output.WriteString(info.User);
    output.WriteString(info.Database);
    output.WriteString(info.Application);
    output.WriteString(info.Client);
    output.WriteByte((byte)flags);
    output.WriteVarint((ulong)info.AgeMs);
    output.WriteVarint((ulong)info.TransactionMs);
    output.WriteString(info.Statement);
    output.WriteVarint((ulong)info.StatementMs);
    output.WriteVarint((ulong)info.Cursors);
  }

  static long Milliseconds(long from, long now) => Math.Max(0, (long)Stopwatch.GetElapsedTime(from, now).TotalMilliseconds);
}

/// <summary>A session at a moment, as an administrator's list shows it (<see cref="ServerSession.Info"/>).</summary>
readonly record struct SessionInfo(long Id, string User, string Database, string Application, string Client, bool InTransaction, bool ReadOnly,
    long AgeMs, long TransactionMs, string Statement, long StatementMs, int Cursors);
