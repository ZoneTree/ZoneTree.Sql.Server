namespace ZoneTree.Sql.Client;

/// <summary>
/// Statements that run in one round trip, in order. Statements of the same text share one prepared statement on
/// the server, and their parameter names travel once, so a batch of many inserts sends little more than the
/// values. When <see cref="Atomic"/> is set, the statements run as one transaction, which the server runs again
/// when it conflicts with another, up to <see cref="MaxAttempts"/> times, with no round trip per attempt.
/// </summary>
public sealed class ZoneTreeSqlClientStatementBatch
{
  readonly List<ZoneTreeSqlClientStatement> statements = [];
  ClientExecution execution;

  internal ZoneTreeSqlClientStatementBatch(ZoneTreeSqlClientSession session) => Session = session;

  /// <summary>The session the batch runs in.</summary>
  public ZoneTreeSqlClientSession Session { get; }

  /// <summary>Run the statements as one transaction, retried by the server on conflicts.</summary>
  public bool Atomic { get; set; }

  /// <summary>The attempts of an atomic batch, the first included.</summary>
  public int MaxAttempts { get; set; } = 10;

  /// <summary>Limits each step of each statement's work on the server; zero for none.</summary>
  public TimeSpan Timeout { get; set; }

  /// <summary>The statements, in the order they run.</summary>
  public IReadOnlyList<ZoneTreeSqlClientStatement> Statements => statements;

  /// <summary>Adds a statement to bind; returns it.</summary>
  public ZoneTreeSqlClientStatement Add(string sql)
  {
    var statement = Session.Prepare(sql);
    statements.Add(statement);
    return statement;
  }

  /// <summary>Adds a statement with positional parameters.</summary>
  public ZoneTreeSqlClientStatement Add(string sql, params object[] parameters)
  {
    var statement = Add(sql);
    for (var i = 0; i < parameters.Length; ++i)
      statement.Bind(i + 1, parameters[i]);
    return statement;
  }

  /// <summary>Adds a statement of the session's.</summary>
  public void Add(ZoneTreeSqlClientStatement statement)
  {
    ArgumentNullException.ThrowIfNull(statement);
    if (!ReferenceEquals(statement.Session, Session))
      throw new ArgumentException("The statement belongs to another session.", nameof(statement));
    statements.Add(statement);
  }

  /// <summary>Removes every statement.</summary>
  public void Clear() => statements.Clear();

  /// <summary>
  /// Runs the statements, each to its end; returns the rows their INSERT, UPDATE and DELETE statements changed,
  /// summed. Rows they return are not sent. A failing statement throws; in an atomic batch nothing it did stays.
  /// </summary>
  public async ValueTask<long> ExecuteAsync(CancellationToken cancellationToken = default)
  {
    var e = await StartAsync(cancellationToken, discard: true).ConfigureAwait(false);
    long changes = 0;
    while (await e.NextResultAsync(cancellationToken).ConfigureAwait(false))
    {
      if (e.IsDml)
        changes += e.Changes;
    }
    return changes;
  }

  /// <summary>Starts the batch; the caller reads its results through the execution.</summary>
  internal async ValueTask<ClientExecution> StartAsync(CancellationToken cancellationToken, bool discard = false)
  {
    if (statements.Count == 0)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "The batch has no statements.");
    execution ??= new ClientExecution(Session);
    if (execution.Active)
      await execution.CloseAsync().ConfigureAwait(false);
    execution.Set(statements, Atomic, MaxAttempts, Timeout);
    execution.Discard = discard;
    await execution.StartAsync(cancellationToken).ConfigureAwait(false);
    return execution;
  }
}
