using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace ZoneTree.Sql.Client;

/// <summary>
/// An ADO.NET connection to a database a ZoneTree.Sql server serves. Connections with the same connection string
/// share one connection to the server, process-wide, which carries a session for each open connection; a closed
/// connection's session goes back to a pool (<see cref="ZoneTreeSqlClientConnectionStringBuilder.Pooling"/>)
/// and is reset on the server with its next request.
/// </summary>
public sealed partial class ZoneTreeSqlClientConnection : DbConnection
{
  string connectionString = "";

  ConnectionState state = ConnectionState.Closed;

  SessionPool pool;

  // Cancels the request running on the connection's session: Cancel and the callers' tokens cancel it.
  CancellationTokenSource cancel;

  internal ZoneTreeSqlClientSession Session { get; private set; }

  internal ZoneTreeSqlClientTransaction Transaction { get; set; }

  /// <summary>Creates a closed connection with no connection string.</summary>
  public ZoneTreeSqlClientConnection()
  {
  }

  /// <summary>Creates a closed connection with a connection string (<see cref="ZoneTreeSqlClientConnectionStringBuilder"/> lists its keys).</summary>
  public ZoneTreeSqlClientConnection(string connectionString)
  {
    ConnectionString = connectionString;
  }

  /// <summary>
  /// Ends the idle sessions of every pool, and closes the connections to servers that no open connection uses.
  /// Sessions in use end when their connections close.
  /// </summary>
  public static void ClearAllPools() => SessionPool.ClearAll();

  /// <summary>
  /// Ends the idle sessions of the pool of a connection's connection string, and its connection to the server once
  /// no open connection uses it. Sessions in use end when their connections close.
  /// </summary>
  public static void ClearPool(ZoneTreeSqlClientConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    SessionPool.Clear(connection.ConnectionString);
  }

  /// <summary>
  /// The connection string (<see cref="ZoneTreeSqlClientConnectionStringBuilder"/> lists its keys). It cannot
  /// change while the connection is open.
  /// </summary>
  [AllowNull]
  public override string ConnectionString
  {
    get => connectionString;
    set
    {
      if (state != ConnectionState.Closed)
        throw new InvalidOperationException("The connection string cannot change while the connection is open.");
      connectionString = value ?? "";
    }
  }

  // Read once per connection string, by its pool, which connects only when a session is first asked for: a closed
  // connection's commands (Dapper makes them before it opens) load no certificate files.
  ZoneTreeSqlClientOptions Options => (pool ?? SessionPool.Get(connectionString)).Options;

  /// <summary>The database the connection's session opens, as the connection string names it; empty for the server's default.</summary>
  public override string Database => Options.Database ?? "";

  /// <summary>The server: <c>host:port</c>, or the path of its Unix socket.</summary>
  public override string DataSource
  {
    get
    {
      var options = Options;
      return string.IsNullOrEmpty(options.UnixSocket) ? $"{options.Host}:{options.Port}" : options.UnixSocket;
    }
  }

  /// <summary>The version of ZoneTree.Sql the server runs, as an embedded connection reports its own. The connection must be open.</summary>
  public override string ServerVersion => OpenSession().Client.EngineVersion;

  /// <inheritdoc/>
  public override ConnectionState State => state;

  /// <summary>The session behind this connection, for the native API; it goes back to the pool when the connection closes.</summary>
  public ZoneTreeSqlClientSession NativeSession => OpenSession();

  internal ZoneTreeSqlClientSession OpenSession() =>
      state == ConnectionState.Open ? Session : throw new InvalidOperationException("The connection is not open.");

  /// <summary>
  /// Opens the connection: takes a session from the pool of the connection string, or opens one, connecting to
  /// the server first when no connection of the process is connected to it. Blocks until <see cref="OpenAsync"/>
  /// completes.
  /// </summary>
  public override void Open() => OpenAsync(CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>
  /// Opens the connection as <see cref="Open"/> does, without holding the thread while it waits for the server
  /// or for a pooled session. A token cancelled before the call cancels the task.
  /// </summary>
  public override Task OpenAsync(CancellationToken cancellationToken) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : OpenCoreAsync(cancellationToken);

  async Task OpenCoreAsync(CancellationToken cancellationToken)
  {
    if (state == ConnectionState.Open)
      return;
    var p = SessionPool.Get(connectionString);
    Session = await p.RentAsync(cancellationToken).ConfigureAwait(false);
    pool = p;
    state = ConnectionState.Open;
    OnStateChange(new StateChangeEventArgs(ConnectionState.Closed, ConnectionState.Open));
  }

  /// <summary>
  /// Closes the connection: its open cursors close, its open transaction rolls back, and its session goes back to
  /// the pool, or ends without pooling. Blocks until <see cref="CloseAsync"/> completes.
  /// </summary>
  public override void Close() => CloseAsync().GetAwaiter().GetResult();

  /// <summary>Closes the connection as <see cref="Close"/> does, without holding the thread while the server answers.</summary>
  public override Task CloseAsync() => state == ConnectionState.Closed ? Task.CompletedTask : CloseCoreAsync();

  async Task CloseCoreAsync()
  {
    var session = Session;
    var p = pool;
    Session = null;
    pool = null;
    state = ConnectionState.Closed;
    Transaction?.Complete();
    Transaction = null;
    try
    {
      if (!session.IsDead)
      {
        await session.CloseCursorsAsync().ConfigureAwait(false);
        // Rolled back now, not when the pool hands the session out again: an open transaction holds what it read.
        if (session.InTransaction)
          await ExecuteAsync(session, "ROLLBACK", CancellationToken.None).ConfigureAwait(false);
      }
    }
    catch (ZoneTreeSqlException)
    {
      // A session whose state is in doubt does not go back to the pool; closing it rolls it back.
      session.Broken = true;
    }
    finally
    {
      await p.ReturnAsync(session).ConfigureAwait(false);
      OnStateChange(new StateChangeEventArgs(ConnectionState.Open, ConnectionState.Closed));
    }
  }

  /// <summary>Not supported: a connection has one database. Throws <see cref="NotSupportedException"/>.</summary>
  public override void ChangeDatabase(string databaseName) =>
      throw new NotSupportedException("A ZoneTree.Sql connection has one database; open another connection for another database.");

  // ───────────────────────────── Requests and cancellation ─────────────────────────────

  /// <summary>
  /// The token of the next request on the connection: <see cref="CancelCurrent"/> cancels it, and so does
  /// <paramref name="cancellationToken"/>, through <paramref name="registration"/>, which the caller disposes.
  /// </summary>
  internal CancellationToken Begin(CancellationToken cancellationToken, out CancellationTokenRegistration registration)
  {
    var token = CancelToken;
    registration = Link(cancellationToken);
    return token;
  }

  /// <summary>The token of the connection's requests, which <see cref="CancelCurrent"/> cancels.</summary>
  internal CancellationToken CancelToken
  {
    get
    {
      var source = cancel;
      if (source == null || source.IsCancellationRequested)
        cancel = source = new CancellationTokenSource();
      return source.Token;
    }
  }

  /// <summary>Makes a caller's token cancel the connection's request too.</summary>
  internal CancellationTokenRegistration Link(CancellationToken cancellationToken) =>
      cancellationToken.CanBeCanceled
          ? cancellationToken.UnsafeRegister(static source => ((CancellationTokenSource)source).Cancel(), cancel)
          : default;

  /// <summary>Cancels the request running on the connection, from any thread; the server interrupts its statement.</summary>
  internal void CancelCurrent() => Volatile.Read(ref cancel)?.Cancel();

  /// <summary>The error of a statement a cancellation stopped, as an embedded statement's interruption.</summary>
  internal static ZoneTreeSqlException Interrupted(OperationCanceledException e) =>
      new(ZoneTreeSqlErrorCode.Interrupt, "interrupted", e);

  /// <summary>Runs every statement of a text that takes no parameters, such as COMMIT, on the connection's session.</summary>
  internal async Task RunAsync(string sql, CancellationToken cancellationToken)
  {
    var session = OpenSession();
    var token = Begin(cancellationToken, out var registration);
    try
    {
      await ExecuteAsync(session, sql, token).ConfigureAwait(false);
    }
    catch (OperationCanceledException e) when (token.IsCancellationRequested)
    {
      throw Interrupted(e);
    }
    finally
    {
      registration.Dispose();
    }
  }

  static async Task ExecuteAsync(ZoneTreeSqlClientSession session, string sql, CancellationToken token)
  {
    var statement = session.RentStatement(sql);
    try
    {
      var execution = statement.Execution;
      if (execution.Active)
        await execution.CloseAsync().ConfigureAwait(false);
      execution.Set(statement, TimeSpan.Zero);
      await execution.StartAsync(token).ConfigureAwait(false);
      while (await execution.NextResultAsync(token).ConfigureAwait(false))
      {
      }
    }
    finally
    {
      session.ReturnStatement(statement);
    }
  }

  // ───────────────────────────── Transactions ─────────────────────────────

  /// <inheritdoc/>
  protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => BeginTransaction(isolationLevel);

  /// <summary>Begins a transaction as <see cref="BeginTransaction(IsolationLevel)"/> does, without holding the thread while the server answers.</summary>
  protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    return await BeginCoreAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Begins a serializable transaction.</summary>
  public new ZoneTreeSqlClientTransaction BeginTransaction() => BeginTransaction(IsolationLevel.Unspecified);

  /// <summary>
  /// Begins a transaction. <see cref="IsolationLevel.Snapshot"/> runs it under snapshot isolation
  /// (<c>BEGIN ISOLATION LEVEL SNAPSHOT</c>); every other level runs it serializable (<c>BEGIN</c>), at least as
  /// strict as asked. A connection has one transaction at a time.
  /// </summary>
  public new ZoneTreeSqlClientTransaction BeginTransaction(IsolationLevel isolationLevel) =>
      BeginCoreAsync(isolationLevel, CancellationToken.None).GetAwaiter().GetResult();

  async Task<ZoneTreeSqlClientTransaction> BeginCoreAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
  {
    OpenSession();
    if (Transaction != null)
      throw new InvalidOperationException("The connection already has a transaction.");
    await RunAsync(isolationLevel == IsolationLevel.Snapshot ? "BEGIN ISOLATION LEVEL SNAPSHOT" : "BEGIN", cancellationToken).ConfigureAwait(false);
    Transaction = new ZoneTreeSqlClientTransaction(this, isolationLevel == IsolationLevel.Unspecified ? IsolationLevel.Serializable : isolationLevel);
    return Transaction;
  }

  // ───────────────────────────── Commands ─────────────────────────────

  /// <summary>Creates a command on this connection, in its open transaction.</summary>
  public new ZoneTreeSqlClientCommand CreateCommand() => new() { Connection = this, Transaction = Transaction, CommandTimeout = Options.CommandTimeout };

  /// <inheritdoc/>
  protected override DbCommand CreateDbCommand() => CreateCommand();

  /// <inheritdoc/>
  protected override DbProviderFactory DbProviderFactory => ZoneTreeSqlClientFactory.Instance;

  /// <inheritdoc/>
  public override bool CanCreateBatch => true;

  /// <inheritdoc/>
  protected override DbBatch CreateDbBatch() => new ZoneTreeSqlClientBatch(this) { Timeout = Options.CommandTimeout };

  /// <summary>Creates a batch on this connection.</summary>
  public new ZoneTreeSqlClientBatch CreateBatch() => new(this);

  /// <inheritdoc/>
  protected override void Dispose(bool disposing)
  {
    if (disposing)
      Close();
    base.Dispose(disposing);
  }

  /// <summary>Closes the connection as <see cref="CloseAsync"/> does, then disposes it.</summary>
  public override async ValueTask DisposeAsync()
  {
    await CloseAsync().ConfigureAwait(false);
    Dispose();
  }
}

/// <summary>A transaction of a <see cref="ZoneTreeSqlClientConnection"/>. Disposing it before it commits rolls it back.</summary>
public sealed class ZoneTreeSqlClientTransaction : DbTransaction
{
  ZoneTreeSqlClientConnection connection;

  readonly IsolationLevel isolationLevel;

  internal ZoneTreeSqlClientTransaction(ZoneTreeSqlClientConnection connection, IsolationLevel isolationLevel)
  {
    this.connection = connection;
    this.isolationLevel = isolationLevel;
  }

  /// <summary>
  /// The level asked for; <see cref="IsolationLevel.Serializable"/> for Unspecified. Only
  /// <see cref="IsolationLevel.Snapshot"/> changes how the transaction runs: every other level runs serializable.
  /// </summary>
  public override IsolationLevel IsolationLevel => isolationLevel;

  /// <inheritdoc/>
  protected override DbConnection DbConnection => connection;

  /// <summary>The connection; null once the transaction has committed or rolled back.</summary>
  public new ZoneTreeSqlClientConnection Connection => connection;

  /// <summary>The connection closed: its session rolled the transaction back.</summary>
  internal void Complete() => connection = null;

  ZoneTreeSqlClientConnection Open() => connection ?? throw new InvalidOperationException("The transaction has completed.");

  /// <summary>
  /// Commits the transaction. A conflict with a transaction that committed first fails it with
  /// <see cref="ZoneTreeSqlErrorCode.Busy"/> and rolls it back. A violated deferred foreign key fails
  /// it and leaves it open, as SQLite does, to fix the rows and commit again, or to roll back.
  /// </summary>
  public override void Commit() => CommitCoreAsync(CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>
  /// Commits the transaction as <see cref="Commit"/> does, without holding the thread while the server answers. A
  /// token cancelled before the call cancels the task, and the transaction stays open.
  /// </summary>
  public override Task CommitAsync(CancellationToken cancellationToken = default) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : CommitCoreAsync(cancellationToken);

  async Task CommitCoreAsync(CancellationToken cancellationToken)
  {
    var c = Open();
    try
    {
      if (c.OpenSession().InTransaction)
        await c.RunAsync("COMMIT", cancellationToken).ConfigureAwait(false);
    }
    finally
    {
      // A transaction a failed commit leaves open stays this object's, for Rollback or Dispose to end.
      if (c.Session == null || !c.Session.InTransaction)
      {
        connection = null;
        if (c.Transaction == this)
          c.Transaction = null;
      }
    }
  }

  /// <inheritdoc/>
  public override void Rollback() => RollbackCoreAsync(CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>Rolls the transaction back as <see cref="Rollback()"/> does, without holding the thread while the server answers.</summary>
  public override Task RollbackAsync(CancellationToken cancellationToken = default) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : RollbackCoreAsync(cancellationToken);

  async Task RollbackCoreAsync(CancellationToken cancellationToken)
  {
    var c = Open();
    connection = null;
    c.Transaction = null;
    // A lost connection rolled the transaction back on the server.
    var session = c.OpenSession();
    if (session.InTransaction && !session.IsDead)
      await c.RunAsync("ROLLBACK", cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc/>
  public override bool SupportsSavepoints => true;

  static string Quote(string name)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    return "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
  }

  /// <summary>Creates a savepoint, as <c>SAVEPOINT name</c>.</summary>
  public override void Save(string savepointName) => Open().RunAsync("SAVEPOINT " + Quote(savepointName), CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>Creates a savepoint as <see cref="Save"/> does, without holding the thread while the server answers.</summary>
  public override Task SaveAsync(string savepointName, CancellationToken cancellationToken = default) =>
      Open().RunAsync("SAVEPOINT " + Quote(savepointName), cancellationToken);

  /// <summary>Rolls back to a savepoint, as <c>ROLLBACK TO name</c>.</summary>
  public override void Rollback(string savepointName) => Open().RunAsync("ROLLBACK TO " + Quote(savepointName), CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>Rolls back to a savepoint as <see cref="Rollback(string)"/> does, without holding the thread while the server answers.</summary>
  public override Task RollbackAsync(string savepointName, CancellationToken cancellationToken = default) =>
      Open().RunAsync("ROLLBACK TO " + Quote(savepointName), cancellationToken);

  /// <summary>Releases a savepoint, as <c>RELEASE name</c>.</summary>
  public override void Release(string savepointName) => Open().RunAsync("RELEASE " + Quote(savepointName), CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>Releases a savepoint as <see cref="Release"/> does, without holding the thread while the server answers.</summary>
  public override Task ReleaseAsync(string savepointName, CancellationToken cancellationToken = default) =>
      Open().RunAsync("RELEASE " + Quote(savepointName), cancellationToken);

  /// <inheritdoc/>
  protected override void Dispose(bool disposing)
  {
    if (disposing && connection != null)
      Rollback();
    base.Dispose(disposing);
  }

  /// <summary>Rolls the transaction back if it has not completed, without holding the thread while the server answers.</summary>
  public override async ValueTask DisposeAsync()
  {
    if (connection != null)
      await RollbackAsync().ConfigureAwait(false);
    Dispose();
  }
}

/// <summary>Creates the provider's ADO.NET objects, for code that works through <see cref="DbProviderFactory"/>.</summary>
public sealed class ZoneTreeSqlClientFactory : DbProviderFactory
{
  /// <summary>The factory's one instance, as <see cref="DbProviderFactories"/> registration expects.</summary>
  public static readonly ZoneTreeSqlClientFactory Instance = new();

  ZoneTreeSqlClientFactory()
  {
  }

  /// <inheritdoc/>
  public override DbCommand CreateCommand() => new ZoneTreeSqlClientCommand();

  /// <inheritdoc/>
  public override DbConnection CreateConnection() => new ZoneTreeSqlClientConnection();

  /// <inheritdoc/>
  public override DbConnectionStringBuilder CreateConnectionStringBuilder() => new ZoneTreeSqlClientConnectionStringBuilder();

  /// <inheritdoc/>
  public override DbParameter CreateParameter() => new ZoneTreeSqlClientParameter();

  /// <inheritdoc/>
  public override bool CanCreateBatch => true;

  /// <inheritdoc/>
  public override DbBatch CreateBatch() => new ZoneTreeSqlClientBatch();

  /// <inheritdoc/>
  public override DbBatchCommand CreateBatchCommand() => new ZoneTreeSqlClientBatchCommand();

  /// <inheritdoc/>
  public override DbDataSource CreateDataSource(string connectionString) => new ZoneTreeSqlClientDataSource(connectionString);
}
