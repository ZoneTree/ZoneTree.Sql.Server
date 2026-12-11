using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace ZoneTree.Sql.Client;

/// <summary>A command of a <see cref="ZoneTreeSqlClientBatch"/>: its SQL text and its parameters.</summary>
public sealed class ZoneTreeSqlClientBatchCommand : DbBatchCommand
{
  readonly ZoneTreeSqlClientParameterCollection parameters = new();

  ZoneTreeSqlClientStatement statement;

  /// <summary>The SQL text: one statement, or several separated by semicolons.</summary>
  [AllowNull]
  public override string CommandText { get; set; } = "";

  /// <summary>Always <see cref="CommandType.Text"/>: setting another type throws <see cref="NotSupportedException"/>.</summary>
  public override CommandType CommandType
  {
    get => CommandType.Text;
    set
    {
      if (value != CommandType.Text)
        throw new NotSupportedException("Only CommandType.Text is supported.");
    }
  }

  /// <summary>
  /// The rows the command's INSERT, UPDATE and DELETE statements changed, or -1 when it has none.
  /// Set by <see cref="ZoneTreeSqlClientBatch.ExecuteNonQuery"/> and <see cref="ZoneTreeSqlClientBatch.ExecuteNonQueryAsync"/> only.
  /// </summary>
  public override int RecordsAffected => recordsAffected;

  internal int recordsAffected;

  /// <summary>The parameters, bound by name or, without one, by position.</summary>
  public new ZoneTreeSqlClientParameterCollection Parameters => parameters;

  /// <inheritdoc/>
  protected override DbParameterCollection DbParameterCollection => parameters;

  /// <inheritdoc/>
  public override DbParameter CreateParameter() => new ZoneTreeSqlClientParameter();

  /// <inheritdoc/>
  public override bool CanCreateParameter => true;

  /// <summary>The command's statement in a session, bound with its parameters.</summary>
  internal ZoneTreeSqlClientStatement Statement(ZoneTreeSqlClientSession session)
  {
    var text = CommandText ?? "";
    var s = statement;
    if (s == null || !ReferenceEquals(s.Session, session) || !string.Equals(s.Sql, text, StringComparison.Ordinal))
      statement = s = session.Prepare(text);
    parameters.BindTo(s);
    return s;
  }
}

/// <summary>The commands of a <see cref="ZoneTreeSqlClientBatch"/>, in the order they run.</summary>
public sealed class ZoneTreeSqlClientBatchCommandCollection : DbBatchCommandCollection
{
  readonly List<ZoneTreeSqlClientBatchCommand> commands = [];

  /// <inheritdoc/>
  public override int Count => commands.Count;

  /// <inheritdoc/>
  public override bool IsReadOnly => false;

  /// <summary>The command at an index.</summary>
  public new ZoneTreeSqlClientBatchCommand this[int index]
  {
    get => commands[index];
    set => commands[index] = value;
  }

  /// <inheritdoc/>
  public override void Add(DbBatchCommand item) => commands.Add((ZoneTreeSqlClientBatchCommand)item);

  /// <inheritdoc/>
  public override void Clear() => commands.Clear();

  /// <inheritdoc/>
  public override bool Contains(DbBatchCommand item) => commands.Contains((ZoneTreeSqlClientBatchCommand)item);

  /// <inheritdoc/>
  public override void CopyTo(DbBatchCommand[] array, int arrayIndex)
  {
    for (var i = 0; i < commands.Count; ++i)
      array[arrayIndex + i] = commands[i];
  }

  /// <inheritdoc/>
  public override IEnumerator<DbBatchCommand> GetEnumerator() => commands.GetEnumerator();

  /// <inheritdoc/>
  public override int IndexOf(DbBatchCommand item) => commands.IndexOf((ZoneTreeSqlClientBatchCommand)item);

  /// <inheritdoc/>
  public override void Insert(int index, DbBatchCommand item) => commands.Insert(index, (ZoneTreeSqlClientBatchCommand)item);

  /// <inheritdoc/>
  public override bool Remove(DbBatchCommand item) => commands.Remove((ZoneTreeSqlClientBatchCommand)item);

  /// <inheritdoc/>
  public override void RemoveAt(int index) => commands.RemoveAt(index);

  /// <inheritdoc/>
  protected override DbBatchCommand GetBatchCommand(int index) => commands[index];

  /// <inheritdoc/>
  protected override void SetBatchCommand(int index, DbBatchCommand batchCommand) => commands[index] = (ZoneTreeSqlClientBatchCommand)batchCommand;

  internal List<ZoneTreeSqlClientBatchCommand> Items => commands;
}

/// <summary>
/// Several commands executed in order on one connection, in one round trip: every command's statements go to the
/// server in one request, as far as their results fit the response. The batch opens no transaction: in the
/// connection's transaction its commands commit with it, and outside one each commits on its own, unless
/// <see cref="Atomic"/> runs them as one transaction.
/// </summary>
public sealed class ZoneTreeSqlClientBatch : DbBatch
{
  readonly ZoneTreeSqlClientBatchCommandCollection commands = new();

  readonly List<ZoneTreeSqlClientStatement> statements = [];

  ClientExecution execution;

  int timeout = 30;

  int maxAttempts = 10;

  internal ZoneTreeSqlClientDataReader ActiveReader { get; set; }

  /// <summary>Creates a batch with no connection.</summary>
  public ZoneTreeSqlClientBatch()
  {
  }

  /// <summary>Creates a batch on a connection.</summary>
  public ZoneTreeSqlClientBatch(ZoneTreeSqlClientConnection connection) => Connection = connection;

  /// <summary>The commands, in the order they run.</summary>
  public new ZoneTreeSqlClientBatchCommandCollection BatchCommands => commands;

  /// <inheritdoc/>
  protected override DbBatchCommandCollection DbBatchCommands => commands;

  /// <summary>Seconds each step of a statement's work may take, as ZoneTreeSqlClientCommand.CommandTimeout; 0 sets no limit.</summary>
  public override int Timeout
  {
    get => timeout;
    set
    {
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      timeout = value;
    }
  }

  /// <summary>
  /// Runs every command's statements as one transaction, which the server runs again, with no round trip per
  /// attempt, when it conflicts with another, up to <see cref="MaxAttempts"/> times. A failing statement rolls the
  /// whole batch back. The connection must have no transaction open. False by default.
  /// </summary>
  public bool Atomic { get; set; }

  /// <summary>The attempts of an <see cref="Atomic"/> batch, the first included; 10 by default.</summary>
  public int MaxAttempts
  {
    get => maxAttempts;
    set
    {
      ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
      maxAttempts = value;
    }
  }

  /// <summary>The connection the batch runs on.</summary>
  public new ZoneTreeSqlClientConnection Connection { get; set; }

  /// <inheritdoc/>
  protected override DbConnection DbConnection
  {
    get => Connection;
    set => Connection = (ZoneTreeSqlClientConnection)value;
  }

  /// <summary>
  /// The transaction the batch belongs to, for code that sets it. Statements run in the
  /// connection's open transaction whether it is set or not.
  /// </summary>
  public new ZoneTreeSqlClientTransaction Transaction { get; set; }

  /// <inheritdoc/>
  protected override DbTransaction DbTransaction
  {
    get => Transaction;
    set => Transaction = (ZoneTreeSqlClientTransaction)value;
  }

  /// <summary>Sets the execution up with every command's statement, bound; an execution of the batch still open closes first.</summary>
  async ValueTask<ClientExecution> PrepareExecutionAsync()
  {
    if (ActiveReader != null)
      await ActiveReader.CloseAsync().ConfigureAwait(false);
    var connection = Connection;
    if (connection == null || connection.State != ConnectionState.Open)
      throw new InvalidOperationException("The batch needs an open connection.");
    if (commands.Count == 0)
      throw new InvalidOperationException("The batch has no commands.");
    var session = connection.Session;
    statements.Clear();
    foreach (var c in commands.Items)
    {
      c.recordsAffected = -1;
      statements.Add(c.Statement(session));
    }
    if (execution == null || !ReferenceEquals(execution.Session, session))
      execution = new ClientExecution(session);
    else if (execution.Active)
      await execution.CloseAsync().ConfigureAwait(false);
    execution.Set(statements, Atomic, maxAttempts, timeout == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(timeout));
    return execution;
  }

  /// <summary>
  /// Runs the commands in one round trip. Returns the rows their INSERT, UPDATE and DELETE statements changed,
  /// summed, and sets each command's <see cref="ZoneTreeSqlClientBatchCommand.RecordsAffected"/>.
  /// </summary>
  public override int ExecuteNonQuery() => RunNonQueryAsync(CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>
  /// Runs the commands as <see cref="ExecuteNonQuery"/> does, without holding the thread while the server works.
  /// A token cancelled before the call cancels the task; cancelled while the batch runs, it interrupts the
  /// statement, as <see cref="Cancel"/> does.
  /// </summary>
  public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken = default) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<int>(cancellationToken) : RunNonQueryAsync(cancellationToken);

  async Task<int> RunNonQueryAsync(CancellationToken cancellationToken)
  {
    var e = await PrepareExecutionAsync().ConfigureAwait(false);
    e.Discard = true;
    var token = Connection.Begin(cancellationToken, out var registration);
    try
    {
      await e.StartAsync(token).ConfigureAwait(false);
      var items = commands.Items;
      while (await e.NextResultAsync(token).ConfigureAwait(false))
      {
        if (e.IsDml)
        {
          var c = items[e.Item];
          c.recordsAffected = (int)Math.Min((c.recordsAffected < 0 ? 0 : c.recordsAffected) + e.Changes, int.MaxValue);
        }
      }
      var total = 0;
      foreach (var c in items)
      {
        if (c.recordsAffected > 0)
          total += c.recordsAffected;
      }
      return total;
    }
    catch (OperationCanceledException exception) when (token.IsCancellationRequested)
    {
      await e.CloseAsync().ConfigureAwait(false);
      throw ZoneTreeSqlClientConnection.Interrupted(exception);
    }
    finally
    {
      registration.Dispose();
    }
  }

  /// <summary>
  /// Runs the commands in one round trip. Returns the first command's result as
  /// <see cref="ZoneTreeSqlClientCommand.ExecuteScalar"/> gives it.
  /// </summary>
  public override object ExecuteScalar() => RunScalarAsync(CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>
  /// Runs the commands as <see cref="ExecuteScalar"/> does, without holding the thread while the server works
  /// (see <see cref="ExecuteNonQueryAsync"/>).
  /// </summary>
  public override Task<object> ExecuteScalarAsync(CancellationToken cancellationToken = default) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<object>(cancellationToken) : RunScalarAsync(cancellationToken);

  async Task<object> RunScalarAsync(CancellationToken cancellationToken)
  {
    var e = await PrepareExecutionAsync().ConfigureAwait(false);
    var token = Connection.Begin(cancellationToken, out var registration);
    try
    {
      await e.StartAsync(token).ConfigureAwait(false);
      return await ZoneTreeSqlClientCommand.ScalarAsync(e, 0, token).ConfigureAwait(false);
    }
    catch (OperationCanceledException exception) when (token.IsCancellationRequested)
    {
      await e.CloseAsync().ConfigureAwait(false);
      throw ZoneTreeSqlClientConnection.Interrupted(exception);
    }
    finally
    {
      registration.Dispose();
    }
  }

  /// <summary>One reader over every command's result sets, each bound by its own parameters, in one round trip.</summary>
  public new ZoneTreeSqlClientDataReader ExecuteReader(CommandBehavior behavior = CommandBehavior.Default) =>
      (ZoneTreeSqlClientDataReader)RunReaderAsync(behavior, CancellationToken.None).GetAwaiter().GetResult();

  /// <inheritdoc/>
  protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => ExecuteReader(behavior);

  /// <summary>
  /// Runs the commands as <see cref="ExecuteReader"/> does, up to the first result set, without holding the
  /// thread while the server works (see <see cref="ExecuteNonQueryAsync"/>).
  /// </summary>
  protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<DbDataReader>(cancellationToken) : RunReaderAsync(behavior, cancellationToken);

  async Task<DbDataReader> RunReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
  {
    var e = await PrepareExecutionAsync().ConfigureAwait(false);
    var reader = new ZoneTreeSqlClientDataReader(Connection, null, this, e, behavior);
    await reader.StartAsync(cancellationToken).ConfigureAwait(false);
    ActiveReader = reader;
    return reader;
  }

  /// <summary>Does nothing: the server prepares each command's text at its first use in the session.</summary>
  public override void Prepare()
  {
  }

  /// <summary>Does nothing; returns a completed task.</summary>
  public override Task PrepareAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>Cancels the request running on the connection, from any thread; the server interrupts its statement.</summary>
  public override void Cancel() => Connection?.CancelCurrent();

  /// <inheritdoc/>
  protected override DbBatchCommand CreateDbBatchCommand() => new ZoneTreeSqlClientBatchCommand();
}

/// <summary>A data source: hands out connections to one database of a server, for dependency injection.</summary>
public sealed class ZoneTreeSqlClientDataSource : DbDataSource
{
  readonly string connectionString;

  /// <summary>Creates a data source for a connection string.</summary>
  public ZoneTreeSqlClientDataSource(string connectionString)
  {
    this.connectionString = connectionString;
  }

  /// <inheritdoc/>
  public override string ConnectionString => connectionString;

  /// <summary>Creates a closed connection with the data source's connection string.</summary>
  public new ZoneTreeSqlClientConnection CreateConnection() => new(connectionString);

  /// <summary>Creates a connection with the data source's connection string and opens it.</summary>
  public new ZoneTreeSqlClientConnection OpenConnection()
  {
    var c = CreateConnection();
    c.Open();
    return c;
  }

  /// <summary>Creates a connection with the data source's connection string and opens it, without holding the thread while it opens.</summary>
  public new async ValueTask<ZoneTreeSqlClientConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
  {
    var c = CreateConnection();
    await c.OpenAsync(cancellationToken).ConfigureAwait(false);
    return c;
  }

  /// <inheritdoc/>
  protected override DbConnection CreateDbConnection() => CreateConnection();
}
