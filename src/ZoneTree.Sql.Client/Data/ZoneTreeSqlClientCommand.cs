using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace ZoneTree.Sql.Client;

/// <summary>
/// An ADO.NET command. Its text may hold several statements, which run in one round trip as far as their results
/// fit the response. It takes its statement from the session's statements for the text, so a command created per
/// call (as Dapper does) sends the statement's number and its parameters, not its text, and the server runs the
/// statement it prepared at the text's first use.
/// </summary>
public sealed class ZoneTreeSqlClientCommand : DbCommand
{
  string commandText = "";

  ZoneTreeSqlClientConnection connection;

  readonly ZoneTreeSqlClientParameterCollection parameters = new();

  ZoneTreeSqlClientStatement statement;

  int commandTimeout = 30;

  internal ZoneTreeSqlClientDataReader ActiveReader { get; set; }

  /// <summary>Creates a command with no text and no connection.</summary>
  public ZoneTreeSqlClientCommand()
  {
  }

  /// <summary>Creates a command with its SQL text and, optionally, its connection.</summary>
  public ZoneTreeSqlClientCommand(string commandText, ZoneTreeSqlClientConnection connection = null)
  {
    CommandText = commandText;
    Connection = connection;
  }

  /// <summary>The SQL text: one statement, or several separated by semicolons. Null sets the empty text.</summary>
  [AllowNull]
  public override string CommandText
  {
    get => commandText;
    set
    {
      if (value != commandText)
        ReturnStatement();
      commandText = value ?? "";
    }
  }

  /// <summary>
  /// Seconds each step of a statement's work may take on the server, 30 by default; 0 sets no limit (see
  /// <see cref="ZoneTreeSqlStatement.Timeout"/>). Work that runs longer fails with
  /// <see cref="ZoneTreeSqlErrorCode.Interrupt"/>.
  /// </summary>
  public override int CommandTimeout
  {
    get => commandTimeout;
    set
    {
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      commandTimeout = value;
    }
  }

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

  /// <inheritdoc/>
  public override bool DesignTimeVisible { get; set; }

  /// <inheritdoc/>
  public override UpdateRowSource UpdatedRowSource { get; set; }

  /// <summary>The connection the command runs on.</summary>
  public new ZoneTreeSqlClientConnection Connection
  {
    get => connection;
    set
    {
      if (value != connection)
        ReturnStatement();
      connection = value;
    }
  }

  /// <inheritdoc/>
  protected override DbConnection DbConnection
  {
    get => connection;
    set => Connection = (ZoneTreeSqlClientConnection)value;
  }

  /// <summary>The parameters, bound by name or, without one, by position.</summary>
  public new ZoneTreeSqlClientParameterCollection Parameters => parameters;

  /// <inheritdoc/>
  protected override DbParameterCollection DbParameterCollection => parameters;

  /// <summary>
  /// The transaction the command belongs to, for code that sets it. Statements run in the
  /// connection's open transaction whether it is set or not.
  /// </summary>
  public new ZoneTreeSqlClientTransaction Transaction { get; set; }

  /// <inheritdoc/>
  protected override DbTransaction DbTransaction
  {
    get => Transaction;
    set => Transaction = (ZoneTreeSqlClientTransaction)value;
  }

  /// <summary>Creates a parameter.</summary>
  public new ZoneTreeSqlClientParameter CreateParameter() => new();

  /// <inheritdoc/>
  protected override DbParameter CreateDbParameter() => CreateParameter();

  /// <summary>
  /// Cancels the request running on the connection, from any thread: the server interrupts its statement, which
  /// fails with <see cref="ZoneTreeSqlErrorCode.Interrupt"/>. With nothing running, it does nothing. The async
  /// methods' cancellation tokens cancel the same way.
  /// </summary>
  public override void Cancel() => connection?.CancelCurrent();

  /// <summary>
  /// Takes the session's statement for the text. Nothing goes to the server: the server prepares the text at its
  /// first use in the session. The connection must be open.
  /// </summary>
  public override void Prepare() => Statement();

  /// <summary>The command's statement in the connection's session, bound with its parameters.</summary>
  ZoneTreeSqlClientStatement Statement()
  {
    if (connection == null || connection.State != ConnectionState.Open)
      throw new InvalidOperationException("The command needs an open connection.");
    var session = connection.Session;
    var s = statement;
    if (s == null || !ReferenceEquals(s.Session, session) || !string.Equals(s.Sql, commandText, StringComparison.Ordinal))
    {
      ReturnStatement();
      statement = s = session.RentStatement(commandText);
    }
    s.Timeout = commandTimeout == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(commandTimeout);
    return s;
  }

  ZoneTreeSqlClientStatement Bound()
  {
    var s = Statement();
    parameters.BindTo(s);
    return s;
  }

  void ReturnStatement()
  {
    var s = statement;
    if (s == null)
      return;
    ActiveReader?.Close();
    statement = null;
    // Only to the session it came from while this command's connection holds it: a session back in the pool
    // belongs to the connection that took it next.
    if (connection?.Session is { } session && ReferenceEquals(session, s.Session))
      session.ReturnStatement(s);
  }

  /// <summary>
  /// Runs every statement of the text. Returns the rows its INSERT, UPDATE and DELETE statements
  /// changed, summed, or -1 when it has none.
  /// </summary>
  public override int ExecuteNonQuery() => RunNonQueryAsync(CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>
  /// Runs every statement of the text as <see cref="ExecuteNonQuery"/> does, without holding the thread while
  /// the server works. A token cancelled before the call cancels the task; cancelled while it runs, it
  /// interrupts the statement, as <see cref="Cancel"/> does.
  /// </summary>
  public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<int>(cancellationToken) : RunNonQueryAsync(cancellationToken);

  async Task<int> RunNonQueryAsync(CancellationToken cancellationToken)
  {
    var s = Bound();
    var execution = s.Execution;
    var token = connection.Begin(cancellationToken, out var registration);
    try
    {
      if (execution.Active)
        await execution.CloseAsync().ConfigureAwait(false);
      execution.Set(s, s.Timeout);
      execution.Discard = true;
      await execution.StartAsync(token).ConfigureAwait(false);
      long changes = -1;
      // The server runs every statement to its end and sends no rows.
      while (await execution.NextResultAsync(token).ConfigureAwait(false))
      {
        if (execution.IsDml)
          changes = (changes < 0 ? 0 : changes) + execution.Changes;
      }
      return (int)Math.Min(changes, int.MaxValue);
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

  /// <summary>
  /// Runs every statement of the text. Returns the first column of the first row a statement
  /// returns, <see cref="DBNull"/> for a NULL, or null when none returns a row.
  /// </summary>
  public override object ExecuteScalar() => RunScalarAsync(CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>
  /// Runs every statement of the text as <see cref="ExecuteScalar"/> does, without holding the thread while the
  /// server works (see <see cref="ExecuteNonQueryAsync"/>).
  /// </summary>
  public override Task<object> ExecuteScalarAsync(CancellationToken cancellationToken) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<object>(cancellationToken) : RunScalarAsync(cancellationToken);

  async Task<object> RunScalarAsync(CancellationToken cancellationToken)
  {
    var s = Bound();
    var execution = s.Execution;
    var token = connection.Begin(cancellationToken, out var registration);
    try
    {
      if (execution.Active)
        await execution.CloseAsync().ConfigureAwait(false);
      execution.Set(s, s.Timeout);
      await execution.StartAsync(token).ConfigureAwait(false);
      return await ScalarAsync(execution, 0, token).ConfigureAwait(false);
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

  /// <summary>
  /// Reads every result of an execution: the first column of the first row a statement of item
  /// <paramref name="item"/> returns, <see cref="DBNull"/> for a NULL, or null; the other results are skipped.
  /// </summary>
  internal static async Task<object> ScalarAsync(ClientExecution execution, int item, CancellationToken token)
  {
    object result = null;
    var found = false;
    while (await execution.NextResultAsync(token).ConfigureAwait(false))
    {
      if (!found && execution.Item == item && execution.Columns.Length > 0 && await execution.ReadAsync(token).ConfigureAwait(false))
      {
        result = execution.GetValue(0).ToObject();
        found = true;
      }
    }
    return result;
  }

  /// <summary>Runs the text and returns a reader over its result sets.</summary>
  public new ZoneTreeSqlClientDataReader ExecuteReader() => ExecuteReader(CommandBehavior.Default);

  /// <summary>
  /// Runs the text and returns a reader over its result sets. A reader of this command that is
  /// still open closes first.
  /// </summary>
  public new ZoneTreeSqlClientDataReader ExecuteReader(CommandBehavior behavior) =>
      (ZoneTreeSqlClientDataReader)RunReaderAsync(behavior, CancellationToken.None,
          synchronous: !Thread.CurrentThread.IsThreadPoolThread).GetAwaiter().GetResult();

  /// <inheritdoc/>
  protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => ExecuteReader(behavior);

  /// <summary>
  /// Runs the text as <see cref="ExecuteReader(CommandBehavior)"/> does, up to the first result set, without
  /// holding the thread while the server works (see <see cref="ExecuteNonQueryAsync"/>).
  /// </summary>
  protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<DbDataReader>(cancellationToken) : RunReaderAsync(behavior, cancellationToken);

  async Task<DbDataReader> RunReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken, bool synchronous = false)
  {
    if (ActiveReader != null)
      await ActiveReader.CloseAsync().ConfigureAwait(false);
    var s = Bound();
    var execution = s.Execution;
    if (execution.Active)
      await execution.CloseAsync().ConfigureAwait(false);
    execution.Set(s, s.Timeout);
    var reader = new ZoneTreeSqlClientDataReader(connection, this, null, execution, behavior);
    await reader.StartAsync(cancellationToken, synchronous).ConfigureAwait(false);
    ActiveReader = reader;
    return reader;
  }

  /// <inheritdoc/>
  protected override void Dispose(bool disposing)
  {
    if (disposing)
      ReturnStatement();
    base.Dispose(disposing);
  }
}
