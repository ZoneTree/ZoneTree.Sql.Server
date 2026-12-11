using PureGate.Socket.Transport;
using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Client;

/// <summary>
/// A session on a ZoneTree.Sql server: a <see cref="ZoneTreeSqlSession"/> there, with its transaction state,
/// settings and temporary tables. It runs one request at a time, as an embedded session belongs to one thread at
/// a time; open more sessions for concurrent work, over the same connection.
/// </summary>
public sealed class ZoneTreeSqlClientSession : IAsyncDisposable
{
  readonly Dictionary<string, StatementText> texts = new(StringComparer.Ordinal);
  readonly Dictionary<string, ZoneTreeSqlClientStatement> cache = new(StringComparer.Ordinal);
  int nextNumber;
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

  internal long Id { get; }

  /// <summary>The request buffer, reused request after request.</summary>
  internal WireBuffer Request { get; } = new(1024);

  /// <summary>The session is reset on the server with its next request, as a pooled session is for its next user.</summary>
  internal bool ResetPending { get; set; }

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

  /// <summary>Runs every statement of the text; returns the rows the last INSERT, UPDATE or DELETE changed.</summary>
  public ValueTask<long> ExecuteAsync(string sql, params object[] parameters) =>
      Cached(sql, parameters).ExecuteAsync();

  /// <summary>Runs every statement of the text; returns the first column of the first row a statement returns, or null.</summary>
  public async ValueTask<object> ExecuteScalarAsync(string sql, params object[] parameters)
  {
    var statement = Cached(sql, parameters);
    try
    {
      while (await statement.StepAsync().ConfigureAwait(false))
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
  public ZoneTreeSqlClientBatch CreateBatch() => new(this);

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
      texts[sql] = text = new StatementText(++nextNumber);
    return text;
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
      throw ZoneTreeSqlClient.Lost("the session's connection is closed");
    }
    Request.Clear();
    Request.WriteVarint((ulong)Id);
    return Request;
  }

  internal void EndRequest() => Volatile.Write(ref inFlight, 0);

  /// <summary>After a failed request, the server may hold less than the client thinks: send texts and keys again.</summary>
  internal void ForgetServerState()
  {
    foreach (var text in texts.Values)
      text.Forget();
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

  public int Number { get; } = number;

  public bool Defined { get; set; }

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
  public string Text;
}

/// <summary>A result column.</summary>
sealed class ClientColumn(string name, SqlType type, string declaredType)
{
  public string Name { get; } = name;

  public SqlType Type { get; } = type;

  public string DeclaredType { get; } = declaredType;
}
