using PureGate.Socket.Transport;
using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Client;

/// <summary>
/// A session on a ZoneTree.Sql server: a <see cref="ZoneTreeSqlSession"/> there, with its transaction state,
/// settings and temporary tables. It runs one request at a time, as an embedded session belongs to one thread at
/// a time; open more sessions for concurrent work, over the same connection.
/// </summary>
public sealed partial class ZoneTreeSqlClientSession : IAsyncDisposable
{
  /// <summary>The statements an ADO.NET command takes for a text, at most this many kept idle.</summary>
  const int MaxIdleStatements = 256;

  readonly Dictionary<string, StatementText> texts = new(StringComparer.Ordinal);
  readonly Dictionary<string, ZoneTreeSqlClientStatement> cache = new(StringComparer.Ordinal);
  readonly Dictionary<string, ZoneTreeSqlClientStatement> idleStatements = new(StringComparer.Ordinal);
  int nextNumber;
  int openCursors;
  int inFlight;
  int disposed;

  internal ZoneTreeSqlClientSession(ZoneTreeSqlClient client, SocketPeer peer, long id)
  {
    Client = client;
    Peer = peer;
    Id = id;
    FetchBytes = client.Options.FetchBytes;
  }

  internal ZoneTreeSqlClient Client { get; }

  internal SocketPeer Peer { get; }

  /// <summary>The session's id on the server, unique across it, as the administrator's session list shows it.</summary>
  public long Id { get; }

  /// <summary>The request buffer, reused request after request.</summary>
  internal WireBuffer Request { get; } = new(1024);

  /// <summary>The session is reset on the server with its next request, as a pooled session is for its next user.</summary>
  internal bool ResetPending { get; set; }

  /// <summary>A request of the session failed because the connection was lost: the session is gone with it.</summary>
  internal bool Broken { get; set; }

  /// <summary>The session can take no more requests: it was disposed, or its connection was lost or has closed.</summary>
  internal bool IsDead => Broken || Volatile.Read(ref disposed) != 0 || Peer.State == SocketPeerState.Closed;

  /// <summary>The bytes of rows a statement's response carries at most; 0 leaves it to the server.</summary>
  public int FetchBytes { get; set; }

  /// <summary>The rowid of the last row a statement of the session inserted, as <c>last_insert_rowid()</c>.</summary>
  public long LastInsertRowid { get; internal set; }

  /// <summary>The rows the last INSERT, UPDATE or DELETE changed, as <c>changes()</c>.</summary>
  public long Changes { get; internal set; }

  /// <summary>True while an explicit transaction is open.</summary>
  public bool InTransaction { get; internal set; }

  /// <summary>
  /// Prepares a statement. Nothing goes to the server yet: its text travels with its first execution, once per
  /// session; later executions send its number and its parameters only.
  /// </summary>
  public ZoneTreeSqlClientStatement Prepare(string sql)
  {
    ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
    ArgumentNullException.ThrowIfNull(sql);
    return new ZoneTreeSqlClientStatement(this, sql);
  }

  /// <summary>
  /// Borrows a prepared statement from the session's cache. Dispose the lease asynchronously
  /// after use. Do not retain the statement. Its bindings and timeout are cleared on return.
  /// </summary>
  public StatementLease LeaseStatement(string sql)
  {
    ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
    return new StatementLease(RentStatement(sql));
  }

  /// <summary>Exclusive use of a cached statement until the lease is disposed.</summary>
  public readonly struct StatementLease : IAsyncDisposable
  {
    readonly ZoneTreeSqlClientStatement statement;
    readonly long generation;

    internal StatementLease(ZoneTreeSqlClientStatement statement)
    {
      this.statement = statement;
      generation = ++statement.LeaseGeneration;
    }

    /// <summary>The borrowed statement. Only valid while this lease is active.</summary>
    public ZoneTreeSqlClientStatement Statement => statement != null && statement.LeaseGeneration == generation
        ? statement : throw new ObjectDisposedException(nameof(StatementLease));

    /// <summary>Ends any open cursor before returning the statement to its session.</summary>
    public async ValueTask DisposeAsync()
    {
      if (statement == null || statement.LeaseGeneration != generation) return;
      ++statement.LeaseGeneration;
      await statement.ResetAsync().ConfigureAwait(false);
      statement.Session.ReturnStatement(statement);
    }
  }

  /// <summary>Runs every statement of the text; returns the rows the last INSERT, UPDATE or DELETE changed.</summary>
  public ValueTask<long> ExecuteAsync(string sql, params object[] parameters) =>
      Cached(sql, parameters).ExecuteAsync();

  /// <summary>
  /// Runs every statement of the text as <see cref="ExecuteAsync(string, object[])"/> does; a token cancelled
  /// while it runs interrupts it on the server, with <see cref="ZoneTreeSqlErrorCode.Interrupt"/>.
  /// </summary>
  public ValueTask<long> ExecuteAsync(string sql, CancellationToken cancellationToken, params object[] parameters) =>
      Cached(sql, parameters).ExecuteAsync(cancellationToken);

  /// <summary>Runs every statement of the text; returns the first column of the first row a statement returns, or null.</summary>
  public ValueTask<object> ExecuteScalarAsync(string sql, params object[] parameters) =>
      ExecuteScalarAsync(sql, CancellationToken.None, parameters);

  /// <summary>
  /// Runs every statement of the text as <see cref="ExecuteScalarAsync(string, object[])"/> does; a token
  /// cancelled while it runs interrupts it on the server.
  /// </summary>
  public async ValueTask<object> ExecuteScalarAsync(string sql, CancellationToken cancellationToken, params object[] parameters)
  {
    var statement = Cached(sql, parameters);
    try
    {
      while (await statement.StepAsync(cancellationToken).ConfigureAwait(false))
      {
        if (statement.ColumnCount > 0)
          return statement.GetValue(0).ToObject();
      }
      return null;
    }
    finally
    {
      await statement.ResetAsync().ConfigureAwait(false);
    }
  }

  /// <summary>Begins an explicit transaction, as <c>BEGIN</c>.</summary>
  public ValueTask BeginTransactionAsync(CancellationToken cancellationToken = default) => Run("BEGIN", cancellationToken);

  /// <summary>Commits the explicit transaction, as <c>COMMIT</c>.</summary>
  public ValueTask CommitAsync(CancellationToken cancellationToken = default) => Run("COMMIT", cancellationToken);

  /// <summary>Rolls back the explicit transaction, as <c>ROLLBACK</c>.</summary>
  public ValueTask RollbackAsync(CancellationToken cancellationToken = default) => Run("ROLLBACK", cancellationToken);

  /// <summary>
  /// A batch of statements that runs in one round trip; optionally as one transaction that the server runs again
  /// when it conflicts.
  /// </summary>
  public ZoneTreeSqlClientStatementBatch CreateBatch() => new(this);

  async ValueTask Run(string sql, CancellationToken cancellationToken)
  {
    var statement = Cached(sql, null);
    await statement.ExecuteAsync(cancellationToken).ConfigureAwait(false);
  }

  ZoneTreeSqlClientStatement Cached(string sql, object[] parameters)
  {
    ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
    if (!cache.TryGetValue(sql, out var statement))
      cache[sql] = statement = new ZoneTreeSqlClientStatement(this, sql);
    statement.ClearBindings();
    if (parameters != null)
    {
      for (var i = 0; i < parameters.Length; ++i)
        statement.Bind(i + 1, parameters[i]);
    }
    return statement;
  }

  /// <summary>The session's record of a statement text: its number, and what the server holds of it.</summary>
  internal StatementText Text(string sql)
  {
    if (!texts.TryGetValue(sql, out var text))
      texts[sql] = text = new StatementText(AcquireNumber());
    return text;
  }

  /// <summary>
  /// The prepared statements a session keeps on the server, as an embedded session caches as many: past them, a
  /// new text takes the number of the text least recently used, and the server replaces that statement.
  /// </summary>
  internal const int MaxStatements = 256;

  readonly Stack<int> freeNumbers = new();
  int liveNumbers;
  long requests;
  long clock;

  /// <summary>A number for a new text: a new one under the cap, else the least recently used text's.</summary>
  int AcquireNumber()
  {
    if (liveNumbers >= MaxStatements)
      Evict();
    ++liveNumbers;
    return freeNumbers.Count > 0 ? freeNumbers.Pop() : ++nextNumber;
  }

  /// <summary>
  /// Takes the numbers of the least recently used text that no open cursor holds and the request being written
  /// does not use (the server applies a request's definitions before it runs any item, so a number cannot change
  /// texts within one request). When every text is held, nothing is evicted: the cap is exceeded for a while.
  /// </summary>
  void Evict()
  {
    string victimSql = null;
    StatementText victim = null;
    var oldest = long.MaxValue;
    foreach (var (sql, head) in texts)
    {
      if (head.LastUsed >= oldest || !Evictable(head))
        continue;
      victim = head;
      victimSql = sql;
      oldest = head.LastUsed;
    }
    if (victim == null)
      return;
    texts.Remove(victimSql);
    // The statement ExecuteAsync keeps for the text goes with it, or every text ever run would keep one.
    cache.Remove(victimSql);
    for (var t = victim; t != null; t = t.Next)
    {
      freeNumbers.Push(t.Number);
      t.Number = 0;
      t.Forget();
      --liveNumbers;
    }
  }

  bool Evictable(StatementText head)
  {
    for (var t = head; t != null; t = t.Next)
    {
      if (t.CursorOwner != null || t.Request == requests)
        return false;
    }
    return true;
  }

  /// <summary>
  /// The number an execution sends a text under: the text's first number whose cursor no other execution holds,
  /// or a new number for the same text. The server keeps one cursor per number, so two executions of one text
  /// open at once, as two readers of the same SQL, each keep their own, as two embedded statements do.
  /// </summary>
  internal StatementText Free(StatementText text, ClientExecution execution)
  {
    // The text is in this request, and it was just used.
    text.LastUsed = ++clock;
    text.Request = requests;
    while (true)
    {
      var owner = text.CursorOwner;
      if (owner == null || ReferenceEquals(owner, execution))
      {
        text.Request = requests;
        return text;
      }
      text = text.Next ??= new StatementText(AcquireNumber());
    }
  }

  /// <summary>An execution's result left the number's cursor open on the server.</summary>
  internal void CursorOpened(StatementText text, ClientExecution execution)
  {
    text.CursorOwner = execution;
    ++openCursors;
  }

  /// <summary>The number's cursor, if the execution still holds it, is closed on the server.</summary>
  internal void CursorClosed(StatementText text, ClientExecution execution)
  {
    if (text == null || !ReferenceEquals(text.CursorOwner, execution))
      return;
    text.CursorOwner = null;
    --openCursors;
  }

  /// <summary>Closes every cursor the session's executions hold open, as a closing ADO.NET connection does.</summary>
  internal async ValueTask CloseCursorsAsync()
  {
    if (openCursors == 0)
      return;
    foreach (var first in texts.Values)
    {
      for (var text = first; text != null; text = text.Next)
      {
        if (text.CursorOwner is { } owner)
          await owner.CloseAsync().ConfigureAwait(false);
      }
    }
  }

  /// <summary>A statement of the text that no ADO.NET command uses, or a new one, so commands made per call reuse one.</summary>
  internal ZoneTreeSqlClientStatement RentStatement(string sql) =>
      idleStatements.Remove(sql, out var statement) ? statement : Prepare(sql);

  /// <summary>Takes back a statement a command used: its bindings and timeout go, the statement stays for the next command.</summary>
  internal void ReturnStatement(ZoneTreeSqlClientStatement statement)
  {
    statement.ClearBindings();
    statement.Timeout = TimeSpan.Zero;
    if (idleStatements.Count < MaxIdleStatements)
      idleStatements.TryAdd(statement.Sql, statement);
  }

  /// <summary>
  /// Readies the session for the pool's next user: the server resets it with its next request (rolls back, ends
  /// every cursor), and the client forgets the last user's state. Prepared statements stay.
  /// </summary>
  internal void Recycle()
  {
    ResetPending = true;
    InTransaction = false;
    Changes = 0;
    LastInsertRowid = 0;
    FetchBytes = Client.Options.FetchBytes;
    if (openCursors == 0)
      return;
    foreach (var first in texts.Values)
    {
      for (var text = first; text != null; text = text.Next)
        text.CursorOwner = null;
    }
    openCursors = 0;
  }

  /// <summary>Starts a request: one at a time per session. Returns the cleared request buffer, its session id written.</summary>
  internal WireBuffer BeginRequest()
  {
    ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
    if (Interlocked.Exchange(ref inFlight, 1) != 0)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse,
          "The session runs one request at a time; open another session for concurrent work.");
    if (Peer.State == SocketPeerState.Closed)
    {
      Volatile.Write(ref inFlight, 0);
      Broken = true;
      throw ZoneTreeSqlClient.Lost("the session's connection is closed");
    }
    ++requests;
    Request.Clear();
    Request.WriteVarint((ulong)Id);
    return Request;
  }

  internal void EndRequest() => Volatile.Write(ref inFlight, 0);

  /// <summary>
  /// A request failed: the server may hold less than the client thinks, so texts and keys go again; a lost
  /// connection took the session with it.
  /// </summary>
  internal void Failed(Exception exception)
  {
    if (exception is ZoneTreeSqlException { Code: ZoneTreeSqlErrorCode.Connection })
      Broken = true;
    foreach (var first in texts.Values)
    {
      for (var text = first; text != null; text = text.Next)
        text.Forget();
    }
  }

  /// <summary>Ends the session on the server; it rolls back an open transaction.</summary>
  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    if (Peer.State == SocketPeerState.Closed)
      return;
    var request = new WireBuffer(16);
    request.WriteVarint((ulong)Id);
    try
    {
      await ZoneTreeSqlClient.RequestAsync(Peer, WireProtocol.ControlService, WireProtocol.CloseSession, request, default).ConfigureAwait(false);
    }
    catch (ZoneTreeSqlException)
    {
      // The connection is gone, and the session with it.
    }
  }
}

/// <summary>
/// A statement text's number in a session, whether the server holds its text, and the parameter keys the
/// server binds by, so statements of the same text share one prepared statement on the server.
/// </summary>
sealed class StatementText(int number)
{
  int[] indexes = [];
  string[] names = [];
  int keyCount = -1;
  ClientColumn[][] columns = [];

  /// <summary>The number on the server; 0 once the session evicted the text, whose statements then take a new record.</summary>
  public int Number { get; set; } = number;

  /// <summary>When the text was last used, by the session's clock: the least recently used text is evicted first.</summary>
  public long LastUsed { get; set; }

  /// <summary>The last request that used this number.</summary>
  public long Request { get; set; }

  public bool Defined { get; set; }

  /// <summary>The execution whose result holds this number's cursor open on the server; null when none does.</summary>
  public ClientExecution CursorOwner { get; set; }

  /// <summary>Another number of the same text, for executions that start while this number's cursor is held.</summary>
  public StatementText Next { get; set; }

  public void Forget()
  {
    Defined = false;
    keyCount = -1;
    Array.Clear(columns);
  }

  /// <summary>The result columns the server last sent for a statement of the text.</summary>
  public ClientColumn[] GetColumns(int statement) => statement < columns.Length ? columns[statement] : null;

  public void SetColumns(int statement, ClientColumn[] value)
  {
    if (columns.Length <= statement)
      Array.Resize(ref columns, statement + 1);
    columns[statement] = value;
  }

  /// <summary>True when the server binds by exactly these keys.</summary>
  public bool KeysMatch(ReadOnlySpan<ParameterSlot> slots)
  {
    if (keyCount != slots.Length)
      return false;
    for (var i = 0; i < slots.Length; ++i)
    {
      if (indexes[i] != slots[i].Index || !string.Equals(names[i], slots[i].Name, StringComparison.Ordinal))
        return false;
    }
    return true;
  }

  public void SetKeys(ReadOnlySpan<ParameterSlot> slots)
  {
    if (indexes.Length < slots.Length)
    {
      indexes = new int[slots.Length];
      names = new string[slots.Length];
    }
    for (var i = 0; i < slots.Length; ++i)
    {
      indexes[i] = slots[i].Index;
      names[i] = slots[i].Name;
    }
    keyCount = slots.Length;
  }
}

/// <summary>A bound parameter: by index (from 1) or by name, and its value; a string is encoded when sent.</summary>
struct ParameterSlot
{
  public int Index;
  public string Name;
  public SqlValue Value;
  public object Source;
}

/// <summary>A result column.</summary>
sealed class ClientColumn(string name, SqlType type, string declaredType)
{
  public string Name { get; } = name;

  public SqlType Type { get; } = type;

  public string DeclaredType { get; } = declaredType;
}
