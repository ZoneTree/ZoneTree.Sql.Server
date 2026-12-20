using System.Diagnostics;
using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server;

/// <summary>
/// The administration through SQL, for one session: ZoneTree.Sql runs a session's administration statements through
/// it (<see cref="ZoneTreeSqlSession.Administration"/>), and the <c>zt_</c> table functions find through it the
/// session that reads them. Each statement and each read is authorized as the protocol's operations are, then runs
/// the same method of <see cref="ServerAdministration"/>. A statement that would wait for its own session, which its
/// running request holds, is refused: dropping the session's own database, taking it offline, dropping the
/// connection's own user, and killing the session itself; SHUTDOWN leaves the session out of the drain, and ends it once its response is made.
/// </summary>
sealed class SqlAdministration(ServerSession session) : IZoneTreeSqlAdministration
{
  ServerCore Core => session.Connection.Core;

  ServerAdministration Admin => Core.Admin;

  ValueTask AuthorizeAsync(CancellationToken cancellationToken) => Admin.AuthorizeAsync(session.Connection, cancellationToken);

  public async ValueTask CreateDatabaseAsync(string name, bool ifNotExists, bool singleFile, CancellationToken cancellationToken)
  {
    await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
    await Admin.CreateDatabaseAsync(name, singleFile, ifNotExists, cancellationToken).ConfigureAwait(false);
  }

  public async ValueTask DropDatabaseAsync(string name, bool ifExists, CancellationToken cancellationToken)
  {
    await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
    await Admin.DropDatabaseAsync(name, ifExists, session, cancellationToken).ConfigureAwait(false);
  }

  public async ValueTask AlterDatabaseOfflineAsync(string name, bool isOffline, CancellationToken cancellationToken)
  {
    await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
    if (isOffline)
      await Admin.TakeDatabaseOfflineAsync(name, session, cancellationToken).ConfigureAwait(false);
    else
      await Admin.BringDatabaseOnlineAsync(name, cancellationToken).ConfigureAwait(false);
  }

  public async ValueTask<string> BackupDatabaseAsync(string name, string backup, bool? singleFile, CancellationToken cancellationToken)
  {
    await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
    return await Admin.BackupAsync(name, backup, singleFile, cancellationToken).ConfigureAwait(false);
  }

  public async ValueTask CreateUserAsync(string name, string password, bool isAdmin, CancellationToken cancellationToken)
  {
    await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
    await Admin.CreateUserAsync(name, Credential(password), isAdmin, cancellationToken).ConfigureAwait(false);
  }

  public async ValueTask AlterUserLoginAsync(string name, string password, CancellationToken cancellationToken)
  {
    await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
    await Admin.AlterUserLoginAsync(name, Credential(password), cancellationToken).ConfigureAwait(false);
  }

  public async ValueTask AlterUserAdminAsync(string name, bool isAdmin, CancellationToken cancellationToken)
  {
    await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
    await Admin.AlterUserAdminAsync(name, isAdmin, cancellationToken).ConfigureAwait(false);
  }

  public async ValueTask DropUserAsync(string name, bool ifExists, CancellationToken cancellationToken)
  {
    await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
    // Its sessions end before the drop returns, and this one's request holds this one.
    if (string.Equals(name, session.Connection.User, StringComparison.Ordinal))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"This connection is logged in as '{name}': drop the user from another user's connection.");
    await Admin.RemoveUserAsync(name, ifExists, cancellationToken).ConfigureAwait(false);
  }

  public async ValueTask GrantAsync(string user, string database, ZoneTreeSqlDatabaseRole role, CancellationToken cancellationToken)
  {
    await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
    await Admin.GrantAsync(user, database, (ZoneTreeSqlRole)role, cancellationToken).ConfigureAwait(false);
  }

  public async ValueTask RevokeAsync(string user, string database, CancellationToken cancellationToken)
  {
    await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
    await Admin.RevokeAsync(user, database, cancellationToken).ConfigureAwait(false);
  }

  public async ValueTask KillSessionAsync(long id, CancellationToken cancellationToken)
  {
    await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
    // Its end waits for its running request: this one.
    if (id == session.Id)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"Session {id} is this one: close it instead.");
    await Admin.KillSessionAsync(id, cancellationToken).ConfigureAwait(false);
  }

  public async ValueTask<long> ShutdownAsync(TimeSpan? timeout, CancellationToken cancellationToken)
  {
    await AuthorizeAsync(cancellationToken).ConfigureAwait(false);
    // The drain does not wait for this session, whose request is this statement's: the session ends once the
    // response is made, and its client learns at its next request.
    return await Core.DrainAsync(timeout ?? Core.Options.DrainTimeout, session).WaitAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The credential of a PASSWORD string, which must be a verifier; null for WITH CERTIFICATE.</summary>
  static ScramCredential Credential(string password)
  {
    if (password == null)
      return null;
    // The message does not repeat the text: it may be a password.
    if (!Scram.TryParseVerifier(password, out var credential))
    {
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error,
          "PASSWORD takes a SCRAM-SHA-256 verifier, never the password itself: SCRAM-SHA-256$<iterations>:<salt>$<StoredKey>:<ServerKey>, "
          + $"in base64 as PostgreSQL writes it, with {Scram.DefaultIterations} to 10,000,000 iterations and two 32-byte keys. "
          + "ZoneTreeSqlClientAdmin.CreatePasswordVerifier(password) makes one, and so does ztsql's .verifier.");
    }
    return credential;
  }

  // ───────────────────────────── zt_ table functions ─────────────────────────────

  /// <summary>Gives a database the <c>zt_</c> table functions: zt_databases(), zt_users(), zt_grants() and zt_sessions().</summary>
  public static void AddFunctions(ZoneTreeSqlDatabase database)
  {
    database.CreateTableFunction("zt_databases", 0, [("name", SqlType.Text), ("sessions", SqlType.Integer), ("state", SqlType.Text)], Databases);
    database.CreateTableFunction("zt_users", 0, [("name", SqlType.Text), ("admin", SqlType.Boolean), ("login", SqlType.Text)], Users);
    database.CreateTableFunction("zt_grants", 0, [("user", SqlType.Text), ("database", SqlType.Text), ("role", SqlType.Text)], Grants);
    database.CreateTableFunction("zt_sessions", 0,
    [
      ("id", SqlType.Integer), ("user", SqlType.Text), ("database", SqlType.Text), ("application", SqlType.Text), ("client", SqlType.Text),
      ("age_ms", SqlType.Integer), ("transaction_ms", SqlType.Integer), ("statement", SqlType.Text), ("statement_ms", SqlType.Integer),
      ("cursors", SqlType.Integer), ("in_transaction", SqlType.Boolean), ("read_only", SqlType.Boolean), ("running", SqlType.Boolean),
    ], Sessions);
  }

  /// <summary>
  /// The administration of the session reading a <c>zt_</c> function, once it is authorized. The functions run
  /// synchronously inside the query, so a user store that does not answer at once is waited for.
  /// </summary>
  static ServerAdministration Authorized(ZoneTreeSqlSession sql, string function)
  {
    if (sql?.Administration is not SqlAdministration administration)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"{function}() lists the server's state: only a session the server opened reads it.");
    Wait(administration.AuthorizeAsync(CancellationToken.None));
    return administration.Admin;
  }

  static void Wait(ValueTask task)
  {
    if (!task.IsCompletedSuccessfully)
      task.AsTask().GetAwaiter().GetResult();
  }

  static T Wait<T>(ValueTask<T> task) => task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult();

  static SqlValue Text(string text) => text == null ? SqlValue.NullOf(SqlType.Text) : SqlValue.Text(text);

  static void Databases(ZoneTreeSqlSession sql, ReadOnlySpan<SqlValue> arguments, ZoneTreeSqlTableRows rows)
  {
    foreach (var (name, sessions, offline) in Authorized(sql, "zt_databases").ListDatabases())
      rows.Add(SqlValue.Text(name), SqlValue.Integer(sessions), SqlValue.Text(offline ? "offline" : "online"));
  }

  static void Users(ZoneTreeSqlSession sql, ReadOnlySpan<SqlValue> arguments, ZoneTreeSqlTableRows rows)
  {
    foreach (var user in Wait(Authorized(sql, "zt_users").ListUsersAsync(CancellationToken.None)))
      rows.Add(SqlValue.Text(user.Name), SqlValue.Boolean(user.IsAdmin), SqlValue.Text(user.IsCertificateOnly ? "certificate" : "password"));
  }

  static void Grants(ZoneTreeSqlSession sql, ReadOnlySpan<SqlValue> arguments, ZoneTreeSqlTableRows rows)
  {
    foreach (var user in Wait(Authorized(sql, "zt_grants").ListUsersAsync(CancellationToken.None)))
    {
      var name = SqlValue.Text(user.Name);
      foreach (var (database, role) in ServerAdministration.SortedRoles(user))
        rows.Add(name, SqlValue.Text(database), SqlValue.Text(RoleName(role)));
    }
  }

  static string RoleName(ZoneTreeSqlRole role) => role switch
  {
    ZoneTreeSqlRole.Read => "read",
    ZoneTreeSqlRole.Write => "write",
    ZoneTreeSqlRole.Owner => "owner",
    _ => "none",
  };

  static void Sessions(ZoneTreeSqlSession sql, ReadOnlySpan<SqlValue> arguments, ZoneTreeSqlTableRows rows)
  {
    var sessions = Authorized(sql, "zt_sessions").ListSessions();
    var now = Stopwatch.GetTimestamp();
    foreach (var session in sessions)
    {
      var info = session.Info(now);
      rows.Add(
        SqlValue.Integer(info.Id), Text(info.User), Text(info.Database), Text(info.Application), Text(info.Client),
        SqlValue.Integer(info.AgeMs),
        info.InTransaction ? SqlValue.Integer(info.TransactionMs) : SqlValue.NullOf(SqlType.Integer),
        Text(info.Statement),
        info.Statement != null ? SqlValue.Integer(info.StatementMs) : SqlValue.NullOf(SqlType.Integer),
        SqlValue.Integer(info.Cursors), SqlValue.Boolean(info.InTransaction), SqlValue.Boolean(info.ReadOnly), SqlValue.Boolean(info.Statement != null));
    }
  }
}
