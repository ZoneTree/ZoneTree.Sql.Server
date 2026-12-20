using System.Diagnostics;
using System.Runtime.CompilerServices;
using PureGate.Socket.Protocol;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server;

/// <summary>
/// The server's administration, with two front ends over the same methods: the operations <c>admin.*</c> on the
/// control service (docs/protocol.md), and the administration statements and <c>zt_</c> table functions of SQL
/// (<see cref="SqlAdministration"/>). Only an administrator may use them; with no users configured every
/// connection is trusted, as for sessions. Databases and users are the host's
/// (<see cref="IZoneTreeSqlServerAdministration"/>); sessions, kill and drain are the server's own. Not a hot path:
/// each response is a buffer of its own.
/// </summary>
/// <remarks>
/// A statement runs inside its session's request, which holds the session's gate. What would wait for that gate
/// is refused (dropping the session's own database or user, taking that database offline, killing the session
/// itself), or leaves the session out (a drain). Where a statement waits for other sessions to end, it waits with its own token: two sessions
/// that end each other each interrupt the other's wait, and the end goes on without the waiter.
/// </remarks>
sealed class ServerAdministration(ServerCore core)
{
  const int MaxNameLength = 128;

  // The operations that change databases or users run one at a time.
  readonly SemaphoreSlim changes = new(1, 1);

  // The backups running, per database: a backup runs for as long as its database's size takes, beside the other
  // operations, and the database is not dropped or taken offline meanwhile. Counted under backupsSync, and begun under changes.
  readonly Dictionary<ZoneTreeSqlDatabase, int> backups = new(ReferenceEqualityComparer.Instance);
  readonly Lock backupsSync = new();

  // The databases that have the zt_ table functions.
  readonly ConditionalWeakTable<ZoneTreeSqlDatabase, object> withFunctions = new();

  static readonly object HasFunctions = new();

  static readonly ConditionalWeakTable<ZoneTreeSqlDatabase, object>.CreateValueCallback addFunctions = static database =>
  {
    SqlAdministration.AddFunctions(database);
    return HasFunctions;
  };

  public async ValueTask<SocketResponse> HandleAsync(ServerConnection connection, string operation, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
  {
    var output = new WireBuffer(256);
    output.WriteByte((byte)WireStatus.Ok);
    try
    {
      await AuthorizeAsync(connection, cancellationToken).ConfigureAwait(false);
      switch (operation)
      {
        case WireProtocol.ListDatabases:
          WriteDatabases(output);
          break;
        case WireProtocol.CreateDatabase:
          {
            var (name, flags) = ReadNameAndFlags(payload.Span);
            await CreateDatabaseAsync(name, (flags & (int)CreateDatabaseFlags.SingleFile) != 0, ifNotExists: false, cancellationToken).ConfigureAwait(false);
            break;
          }
        case WireProtocol.DropDatabase:
          await DropDatabaseAsync(ReadName(payload.Span), ifExists: false, caller: null, cancellationToken).ConfigureAwait(false);
          break;
        case WireProtocol.SetDatabaseState:
          {
            var (name, flags) = ReadNameAndFlags(payload.Span);
            if ((flags & (int)DatabaseStateFlags.Offline) != 0)
              await TakeDatabaseOfflineAsync(name, caller: null, cancellationToken).ConfigureAwait(false);
            else
              await BringDatabaseOnlineAsync(name, cancellationToken).ConfigureAwait(false);
            break;
          }
        case WireProtocol.ListUsers:
          await WriteUsersAsync(output, cancellationToken).ConfigureAwait(false);
          break;
        case WireProtocol.SetUser:
          await SetUserAsync(ReadUser(payload.Span), cancellationToken).ConfigureAwait(false);
          break;
        case WireProtocol.RemoveUser:
          await RemoveUserAsync(ReadName(payload.Span), ifExists: false, cancellationToken).ConfigureAwait(false);
          break;
        case WireProtocol.ListSessions:
          WriteSessions(output);
          break;
        case WireProtocol.KillSession:
          await KillSessionAsync(ReadNumber(payload.Span), CancellationToken.None).ConfigureAwait(false);
          break;
        case WireProtocol.Drain:
          {
            // The server is drained once this answer is made, so that ztsqld, which exits then, sends it first.
            var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
              output.WriteVarint((ulong)await DrainAsync(payload, answered.Task).ConfigureAwait(false));
            }
            finally
            {
              answered.TrySetResult();
            }
            break;
          }
        case WireProtocol.Backup:
          {
            var (name, backup, singleFile) = ReadBackup(payload.Span);
            output.WriteString(await BackupAsync(name, backup, singleFile, cancellationToken).ConfigureAwait(false));
            break;
          }
        default:
          return SocketResponse.Failed(SocketProtocolError.UnsupportedOperation, $"Unknown operation {WireProtocol.ControlService}.{operation}.");
      }
    }
    catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
    {
      output.Truncate(0);
      output.WriteByte((byte)WireStatus.Error);
      WireError.Write(output, e);
    }
    return SocketResponse.Success(SqlWireCodec.Instance, output);
  }

  /// <summary>
  /// Refuses a connection whose user is not an administrator. Asked of the user store at each operation and
  /// statement, so a user who stops being an administrator stops at once.
  /// </summary>
  public async ValueTask AuthorizeAsync(ServerConnection connection, CancellationToken cancellationToken)
  {
    var users = core.Options.Users;
    if (users == null)
      return;
    var user = await users.FindAsync(connection.User, cancellationToken).ConfigureAwait(false);
    if (user is not { IsAdmin: true })
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Auth, $"user '{connection.User}' is not an administrator");
  }

  IZoneTreeSqlServerAdministration Host() => core.Options.Administration
      ?? throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "The server manages no databases or users: its host gave it no administration.");

  /// <summary>
  /// Gives a database the <c>zt_</c> table functions, once: a session opening on it calls this, so a database the
  /// host added while the server runs has them too. They are in place when it returns, also for a session opening
  /// at the same moment as the first (two that race may both add them, which replaces them with the same).
  /// </summary>
  public void AddFunctions(ZoneTreeSqlDatabase database) => withFunctions.GetValue(database, addFunctions);

  // ───────────────────────────── Databases ─────────────────────────────

  /// <summary>The databases the server serves, with the sessions open on each, and those that are offline, by name.</summary>
  public (string Name, int Sessions, bool Offline)[] ListDatabases()
  {
    var sessions = new Dictionary<ZoneTreeSqlDatabase, int>(ReferenceEqualityComparer.Instance);
    foreach (var session in core.Sessions.Values)
      sessions[session.Sql.Database] = sessions.GetValueOrDefault(session.Sql.Database) + 1;
    var list = new List<(string Name, int Sessions, bool Offline)>();
    lock (core.DatabaseStates)
    {
      foreach (var (name, database) in core.Options.Databases)
        list.Add((name, sessions.GetValueOrDefault(database), false));
      foreach (var name in core.OfflineDatabases.Values)
        list.Add((name, 0, true));
    }
    list.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
    return [.. list];
  }

  void WriteDatabases(WireBuffer output)
  {
    var databases = ListDatabases();
    output.WriteVarint((ulong)databases.Length);
    foreach (var (name, sessions, offline) in databases)
    {
      output.WriteString(name);
      output.WriteVarint((ulong)sessions);
      output.WriteByte((byte)(offline ? DatabaseStateFlags.Offline : DatabaseStateFlags.None));
    }
  }

  /// <summary>Creates a database through the host and serves it.</summary>
  /// <param name="name">The database's name: <see cref="CheckDatabaseName"/>.</param>
  /// <param name="singleFile">One file instead of a directory.</param>
  /// <param name="ifNotExists">A database of the name is no error, and nothing is done.</param>
  /// <param name="cancellationToken">The request's or the statement's.</param>
  public async ValueTask CreateDatabaseAsync(string name, bool singleFile, bool ifNotExists, CancellationToken cancellationToken)
  {
    CheckDatabaseName(name);
    var host = Host();
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      if (core.IsDraining)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Connection, "The server is shutting down: it creates no databases.");
      if (core.Options.Databases.ContainsKey(name))
      {
        if (ifNotExists)
          return;
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The server has a database named '{name}' already.");
      }
      if (core.OfflineDatabases.ContainsKey(name))
      {
        if (ifNotExists)
          return;
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The server has a database named '{name}' already, which is offline.");
      }
      var database = await host.CreateDatabaseAsync(name, singleFile, cancellationToken).ConfigureAwait(false)
          ?? throw new InvalidOperationException("The host created no database.");
      core.Options.Databases[name] = database;
    }
    finally
    {
      changes.Release();
    }
  }

  /// <summary>
  /// Stops serving a database, ends its sessions, rolling back their transactions, and has the host close and
  /// delete it; an offline one only has to be deleted. Once the server stops serving it, the drop goes on to its
  /// end: a caller whose token is cancelled stops waiting for it, and nothing more.
  /// </summary>
  /// <param name="name">The database's name, compared without regard to case.</param>
  /// <param name="ifExists">No database of the name is no error, and nothing is done.</param>
  /// <param name="caller">The session whose statement drops it, which must not be open on it; null for the protocol.</param>
  /// <param name="cancellationToken">The request's or the statement's.</param>
  public async ValueTask DropDatabaseAsync(string name, bool ifExists, ServerSession caller, CancellationToken cancellationToken)
  {
    var host = Host();
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    Task drop;
    try
    {
      // By the name it is served by, which may differ in case from the request's.
      var (served, database) = Served(name);
      if (database == null && core.OfflineDatabases.TryGetValue(name, out var offline))
      {
        // No session is open on it, and it stays offline when the host fails.
        await host.DropDatabaseAsync(offline, null, cancellationToken).ConfigureAwait(false);
        core.OfflineDatabases.TryRemove(offline, out _);
        changes.Release();
        return;
      }
      if (database != null)
        CheckCanClose(served, database, caller, "drop it");
      if (database == null || !core.Options.Databases.TryRemove(served, out _))
      {
        if (ifExists)
        {
          changes.Release();
          return;
        }
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, $"The server has no database named '{name}'.");
      }
      drop = FinishDropAsync(served, database, host);
    }
    catch
    {
      changes.Release();
      throw;
    }
    await drop.WaitAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The rest of a drop, once the server stopped serving the database; releases <see cref="changes"/>. No caller's
  /// token stops it: a drop cut short would leave a database the server no longer serves, its files in place.
  /// </summary>
  async Task FinishDropAsync(string served, ZoneTreeSqlDatabase database, IZoneTreeSqlServerAdministration host)
  {
    try
    {
      // No session opens on it from now on (an opening one checks again once registered); those open end, and
      // their transactions roll back, before the host closes and deletes it.
      await core.EndSessionsAsync(s => ReferenceEquals(s.Sql.Database, database), $"its database '{served}' was dropped").ConfigureAwait(false);
      await host.DropDatabaseAsync(served, database, CancellationToken.None).ConfigureAwait(false);
    }
    finally
    {
      changes.Release();
    }
  }

  /// <summary>Refuses to close a database that a backup reads, or that the session asking for it is open on.</summary>
  void CheckCanClose(string served, ZoneTreeSqlDatabase database, ServerSession caller, string action)
  {
    lock (backupsSync)
    {
      if (backups.ContainsKey(database))
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Busy, $"A backup of the database '{served}' is running: {action} once the backup is done.");
    }
    // Its sessions end before it closes, and this one's request holds it.
    if (ReferenceEquals(caller?.Sql.Database, database))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"This session is open on the database '{served}': {action} from a session on another database.");
  }

  /// <summary>The host, when it can keep databases offline.</summary>
  IZoneTreeSqlServerAdministration OfflineHost()
  {
    var host = Host();
    return host.KeepsDatabasesOffline ? host
        : throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "The server's host keeps no databases offline.");
  }

  /// <summary>
  /// Stops serving a database, ends its sessions, rolling back their transactions, and has the host close it and
  /// keep it offline. Nothing is done when it is offline already. Once the server stops serving it, this goes on to
  /// its end: a caller whose token is cancelled stops waiting for it, and nothing more.
  /// </summary>
  /// <param name="name">The database's name, compared without regard to case.</param>
  /// <param name="caller">The session whose statement asks, which must not be open on it; null for the protocol.</param>
  /// <param name="cancellationToken">The request's or the statement's.</param>
  public async ValueTask TakeDatabaseOfflineAsync(string name, ServerSession caller, CancellationToken cancellationToken)
  {
    var host = OfflineHost();
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    Task close;
    try
    {
      var (served, database) = Served(name);
      if (database == null)
      {
        if (!core.OfflineDatabases.ContainsKey(name))
          throw core.NoDatabase(name);
        changes.Release();
        return;
      }
      CheckCanClose(served, database, caller, "take it offline");
      core.SetOffline(served);
      close = FinishOfflineAsync(served, database, host);
    }
    catch
    {
      changes.Release();
      throw;
    }
    await close.WaitAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The rest of taking a database offline, once the server stopped serving it; releases <see cref="changes"/>. The
  /// server serves the database again when the host did not close it.
  /// </summary>
  async Task FinishOfflineAsync(string served, ZoneTreeSqlDatabase database, IZoneTreeSqlServerAdministration host)
  {
    try
    {
      await core.EndSessionsAsync(s => ReferenceEquals(s.Sql.Database, database), $"its database '{served}' was taken offline").ConfigureAwait(false);
      await host.TakeDatabaseOfflineAsync(served, database, CancellationToken.None).ConfigureAwait(false);
    }
    catch
    {
      core.SetOnline(served, database);
      throw;
    }
    finally
    {
      changes.Release();
    }
  }

  /// <summary>Has the host open a database that is offline, and serves it. Nothing is done when it is served already.</summary>
  /// <param name="name">The database's name, compared without regard to case.</param>
  /// <param name="cancellationToken">The request's or the statement's.</param>
  public async ValueTask BringDatabaseOnlineAsync(string name, CancellationToken cancellationToken)
  {
    var host = OfflineHost();
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      if (!core.OfflineDatabases.TryGetValue(name, out var served))
      {
        if (Served(name).Database == null)
          throw core.NoDatabase(name);
        return;
      }
      if (core.IsDraining)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Connection, "The server is shutting down: it opens no databases.");
      var database = await host.BringDatabaseOnlineAsync(served, cancellationToken).ConfigureAwait(false)
          ?? throw new InvalidOperationException("The host opened no database.");
      core.SetOnline(served, database);
    }
    finally
    {
      changes.Release();
    }
  }

  /// <summary>The database a name finds, and the name it is served by; (null, null) for none.</summary>
  (string Served, ZoneTreeSqlDatabase Database) Served(string name)
  {
    var (served, database) = core.Options.Databases.FirstOrDefault(d => StringComparer.OrdinalIgnoreCase.Equals(d.Key, name));
    return (served, database);
  }

  /// <summary>Backs a database up through the host; returns where the backup is.</summary>
  /// <param name="name">The database's name, compared without regard to case.</param>
  /// <param name="backup">The backup's name, with the rules of a database name; null for one the host makes.</param>
  /// <param name="singleFile">True for one file, false for a directory, null for the database's own layout.</param>
  /// <param name="cancellationToken">Stops the backup, which then leaves nothing.</param>
  public async ValueTask<string> BackupAsync(string name, string backup, bool? singleFile, CancellationToken cancellationToken)
  {
    if (backup != null)
      CheckDatabaseName(backup);
    var host = Host();
    string served;
    ZoneTreeSqlDatabase database;
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      if (core.IsDraining)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Connection, "The server is shutting down: it starts no backups.");
      (served, database) = Served(name);
      if (database == null)
        throw core.NoDatabase(name);
      lock (backupsSync)
        backups[database] = backups.GetValueOrDefault(database) + 1;
    }
    finally
    {
      changes.Release();
    }
    try
    {
      return await host.BackupDatabaseAsync(served, database, backup, singleFile, cancellationToken).ConfigureAwait(false)
          ?? throw new InvalidOperationException("The host said nothing of where the backup is.");
    }
    finally
    {
      lock (backupsSync)
      {
        var running = backups[database] - 1;
        if (running == 0)
          backups.Remove(database);
        else
          backups[database] = running;
      }
    }
  }

  // ───────────────────────────── Users ─────────────────────────────

  /// <summary>The users, by name; never their keys.</summary>
  public async ValueTask<ZoneTreeSqlServerUser[]> ListUsersAsync(CancellationToken cancellationToken)
  {
    var users = (await Host().ListUsersAsync(cancellationToken).ConfigureAwait(false)).ToArray();
    Array.Sort(users, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
    return users;
  }

  /// <summary>A user's roles by database, in the order the lists show them.</summary>
  public static KeyValuePair<string, ZoneTreeSqlRole>[] SortedRoles(ZoneTreeSqlServerUser user)
  {
    var roles = user.Roles.ToArray();
    Array.Sort(roles, static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key));
    return roles;
  }

  async ValueTask WriteUsersAsync(WireBuffer output, CancellationToken cancellationToken)
  {
    var users = await ListUsersAsync(cancellationToken).ConfigureAwait(false);
    output.WriteVarint((ulong)users.Length);
    foreach (var user in users)
    {
      output.WriteString(user.Name);
      output.WriteByte((byte)((user.IsAdmin ? UserInfoFlags.Admin : UserInfoFlags.None) | (user.IsCertificateOnly ? UserInfoFlags.CertificateOnly : UserInfoFlags.None)));
      var roles = SortedRoles(user);
      output.WriteVarint((ulong)roles.Length);
      foreach (var (database, role) in roles)
      {
        output.WriteString(database);
        output.WriteByte((byte)role);
      }
    }
  }

  /// <summary>admin.user.set: adds a user, or replaces the user of the same name, roles and all.</summary>
  async ValueTask SetUserAsync(UserRequest request, CancellationToken cancellationToken)
  {
    var host = Host();
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      ZoneTreeSqlServerUser user;
      if (request.Credential != null)
        user = PasswordUser(request.Name, request.Credential, request.Roles, request.IsAdmin);
      else if (request.CertificateOnly)
        user = CertificateUser(request.Name, request.Roles, request.IsAdmin);
      else
      {
        // The user keeps the credential it has, or its lack of one: roles change without the password.
        var existing = await FindUserAsync(request.Name, cancellationToken).ConfigureAwait(false)
            ?? throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The server has no user named '{request.Name}': a new user needs a password, or a client certificate.");
        user = existing.WithRoles(request.Roles, request.IsAdmin);
      }
      await host.SetUserAsync(user, cancellationToken).ConfigureAwait(false);
    }
    finally
    {
      changes.Release();
    }
  }

  /// <summary>CREATE USER: a new user, with a credential or a client certificate, and no roles.</summary>
  /// <param name="name">The user's name: <see cref="CheckUserName"/>.</param>
  /// <param name="credential">The user's SCRAM-SHA-256 credential; null for a certificate-only user.</param>
  /// <param name="isAdmin">The user administers the server.</param>
  /// <param name="cancellationToken">The statement's.</param>
  public ValueTask CreateUserAsync(string name, ScramCredential credential, bool isAdmin, CancellationToken cancellationToken)
  {
    CheckUserName(name);
    return ChangeUserAsync(name, existing =>
    {
      if (existing != null)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The server has a user named '{name}' already: ALTER USER changes it.");
      return credential != null ? PasswordUser(name, credential, null, isAdmin) : CertificateUser(name, null, isAdmin);
    }, cancellationToken);
  }

  /// <summary>ALTER USER ... PASSWORD or WITH CERTIFICATE: the user's login changes; its roles stay.</summary>
  public ValueTask AlterUserLoginAsync(string name, ScramCredential credential, CancellationToken cancellationToken) =>
      ChangeUserAsync(name, existing =>
      {
        var user = Existing(name, existing);
        return credential != null ? PasswordUser(name, credential, user.Roles, user.IsAdmin) : CertificateUser(name, user.Roles, user.IsAdmin);
      }, cancellationToken);

  /// <summary>ALTER USER ... ADMIN or NOADMIN.</summary>
  public ValueTask AlterUserAdminAsync(string name, bool isAdmin, CancellationToken cancellationToken) =>
      ChangeUserAsync(name, existing => Existing(name, existing).WithRoles(existing.Roles, isAdmin), cancellationToken);

  /// <summary>GRANT: the user's role in a database the server serves or keeps offline, by the name it is served by, or in every one.</summary>
  /// <param name="name">The user's name.</param>
  /// <param name="database">The database's name; null for every database.</param>
  /// <param name="role">Read, write or owner.</param>
  /// <param name="cancellationToken">The statement's.</param>
  public ValueTask GrantAsync(string name, string database, ZoneTreeSqlRole role, CancellationToken cancellationToken) =>
      ChangeUserAsync(name, existing =>
      {
        var user = Existing(name, existing);
        // A grant on a database the server does not serve would be a mistake that shows only later. Checked under
        // the lock a drop holds, so no grant outlives its database.
        var key = database == null ? ZoneTreeSqlServerUser.EveryDatabase
            : Served(database).Served ?? core.OfflineDatabases.GetValueOrDefault(database) ?? throw core.NoDatabase(database);
        var roles = new Dictionary<string, ZoneTreeSqlRole>(user.Roles, StringComparer.OrdinalIgnoreCase);
        roles.Remove(key);
        roles[key] = role;
        return user.WithRoles(roles, user.IsAdmin);
      }, cancellationToken);

  /// <summary>REVOKE: removes the user's role in a database, or its role in every database; nothing when it has none.</summary>
  /// <param name="name">The user's name.</param>
  /// <param name="database">The database's name; null for every database.</param>
  /// <param name="cancellationToken">The statement's.</param>
  public ValueTask RevokeAsync(string name, string database, CancellationToken cancellationToken) =>
      ChangeUserAsync(name, existing =>
      {
        var user = Existing(name, existing);
        var key = database ?? ZoneTreeSqlServerUser.EveryDatabase;
        if (!user.Roles.ContainsKey(key))
          return null;
        var roles = new Dictionary<string, ZoneTreeSqlRole>(user.Roles, StringComparer.OrdinalIgnoreCase);
        roles.Remove(key);
        return user.WithRoles(roles, user.IsAdmin);
      }, cancellationToken);

  /// <summary>
  /// Changes a user under <see cref="changes"/>: <paramref name="change"/> makes the new user from the user of the
  /// name, or null, and the host keeps it; a null new user changes nothing.
  /// </summary>
  async ValueTask ChangeUserAsync(string name, Func<ZoneTreeSqlServerUser, ZoneTreeSqlServerUser> change, CancellationToken cancellationToken)
  {
    var host = Host();
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      var user = change(await FindUserAsync(name, cancellationToken).ConfigureAwait(false));
      if (user != null)
        await host.SetUserAsync(user, cancellationToken).ConfigureAwait(false);
    }
    finally
    {
      changes.Release();
    }
  }

  ValueTask<ZoneTreeSqlServerUser> FindUserAsync(string name, CancellationToken cancellationToken) =>
      core.Options.Users?.FindAsync(name, cancellationToken) ?? ValueTask.FromResult<ZoneTreeSqlServerUser>(null);

  static ZoneTreeSqlServerUser Existing(string name, ZoneTreeSqlServerUser user) =>
      user ?? throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The server has no user named '{name}'.");

  static ZoneTreeSqlServerUser PasswordUser(string name, ScramCredential credential, IReadOnlyDictionary<string, ZoneTreeSqlRole> roles, bool isAdmin) =>
      ZoneTreeSqlServerUser.FromCredential(name, credential.Salt, credential.Iterations, credential.StoredKey, credential.ServerKey, roles, isAdmin);

  /// <summary>A user who logs in with a client certificate alone; refused where none could log in.</summary>
  ZoneTreeSqlServerUser CertificateUser(string name, IReadOnlyDictionary<string, ZoneTreeSqlRole> roles, bool isAdmin)
  {
    // Such a user could log in nowhere: refused, so the mistake shows now.
    if (core.Options.TlsClientCertificateMode != ZoneTreeSqlClientCertificateMode.VerifyFull)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error,
          "The server does not bind users to client certificates (TlsClientCertificateMode VerifyFull), so a certificate-only user could not log in.");
    return ZoneTreeSqlServerUser.CreateForCertificate(name, roles, isAdmin);
  }

  /// <summary>
  /// Removes a user through the host and ends its sessions; their connections stay, and can open no session. Once
  /// the user is removed, ending its sessions goes on to its end: a caller whose token is cancelled stops waiting.
  /// </summary>
  /// <param name="name">The user's name.</param>
  /// <param name="ifExists">No user of the name is no error, and nothing is done.</param>
  /// <param name="cancellationToken">The request's or the statement's.</param>
  public async ValueTask RemoveUserAsync(string name, bool ifExists, CancellationToken cancellationToken)
  {
    var host = Host();
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    Task end;
    try
    {
      if (!await host.RemoveUserAsync(name, cancellationToken).ConfigureAwait(false))
      {
        if (ifExists)
        {
          changes.Release();
          return;
        }
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The server has no user named '{name}'.");
      }
      end = EndUserSessionsAsync(name);
    }
    catch
    {
      changes.Release();
      throw;
    }
    await end.WaitAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Ends the sessions of a user who was removed; releases <see cref="changes"/>.</summary>
  async Task EndUserSessionsAsync(string name)
  {
    try
    {
      await core.EndSessionsAsync(s => string.Equals(s.Connection.User, name, StringComparison.Ordinal), ServerSession.UserRemovedReason)
          .ConfigureAwait(false);
    }
    finally
    {
      changes.Release();
    }
  }

  // ───────────────────────────── Sessions and drain ─────────────────────────────

  /// <summary>The sessions open on the server, by id: a moment's view of each.</summary>
  public ServerSession[] ListSessions()
  {
    var sessions = core.Sessions.Values.ToArray();
    Array.Sort(sessions, static (a, b) => a.Id.CompareTo(b.Id));
    return sessions;
  }

  void WriteSessions(WireBuffer output)
  {
    var sessions = ListSessions();
    var now = Stopwatch.GetTimestamp();
    output.WriteVarint((ulong)sessions.Length);
    foreach (var session in sessions)
      session.WriteInfo(output, now);
  }

  /// <summary>
  /// Ends a session: its running statement is interrupted and its transaction rolls back. Once it is ending, that
  /// goes on to its end: a caller whose token is cancelled stops waiting.
  /// </summary>
  public async ValueTask KillSessionAsync(long id, CancellationToken cancellationToken)
  {
    if (!core.Sessions.TryGetValue(id, out var session))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The server has no session {id}.");
    await session.EndAsync(ServerSession.KilledReason).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
  }

  Task<int> DrainAsync(ReadOnlyMemory<byte> payload, Task answered)
  {
    var timeoutMs = ReadNumber(payload.Span);
    if ((ulong)timeoutMs > WireProtocol.MaxTimeoutMs)
      throw new WireFormatException("A timeout is out of range.");
    return core.DrainAsync(timeoutMs > 0 ? TimeSpan.FromMilliseconds(timeoutMs) : core.Options.DrainTimeout, answered: answered);
  }

  // ───────────────────────────── Requests ─────────────────────────────

  static string ReadName(ReadOnlySpan<byte> payload)
  {
    var reader = new WireReader(payload);
    return reader.ReadString() ?? string.Empty;
  }

  static (string Name, int Flags) ReadNameAndFlags(ReadOnlySpan<byte> payload)
  {
    var reader = new WireReader(payload);
    return (reader.ReadString() ?? string.Empty, reader.ReadCount());
  }

  static long ReadNumber(ReadOnlySpan<byte> payload)
  {
    var reader = new WireReader(payload);
    var value = reader.ReadVarint();
    if (value > long.MaxValue)
      throw new WireFormatException("A number is out of range.");
    return (long)value;
  }

  static (string Name, string Backup, bool? SingleFile) ReadBackup(ReadOnlySpan<byte> payload)
  {
    var reader = new WireReader(payload);
    var name = reader.ReadString() ?? string.Empty;
    var backup = reader.ReadString();
    var flags = (BackupFlags)reader.ReadCount();
    if (flags == (BackupFlags.SingleFile | BackupFlags.Directory))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "A backup is one file or a directory, not both.");
    return (name, backup, (flags & BackupFlags.SingleFile) != 0 ? true : (flags & BackupFlags.Directory) != 0 ? false : null);
  }

  sealed record UserRequest(string Name, bool IsAdmin, bool CertificateOnly, ScramCredential Credential, Dictionary<string, ZoneTreeSqlRole> Roles);

  static UserRequest ReadUser(ReadOnlySpan<byte> payload)
  {
    var reader = new WireReader(payload);
    var name = reader.ReadString() ?? string.Empty;
    CheckUserName(name);
    var flags = (SetUserFlags)reader.ReadCount();
    if ((flags & SetUserFlags.HasCredential) != 0 && (flags & SetUserFlags.CertificateOnly) != 0)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "A user has a password credential or logs in by certificate alone, not both.");
    ScramCredential credential = null;
    if ((flags & SetUserFlags.HasCredential) != 0)
    {
      var salt = reader.ReadLengthPrefixed().ToArray();
      var iterations = reader.ReadCount();
      var storedKey = reader.ReadLengthPrefixed().ToArray();
      var serverKey = reader.ReadLengthPrefixed().ToArray();
      if (salt.Length is 0 or > Scram.MaxSaltBytes || storedKey.Length != 32 || serverKey.Length != 32)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "The credential is not a SCRAM-SHA-256 one: a salt and two 32-byte keys.");
      if (iterations < Scram.DefaultIterations || iterations > Scram.MaxIterations)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The credential's iterations must be from {Scram.DefaultIterations} to 10,000,000.");
      credential = new ScramCredential(salt, iterations, storedKey, serverKey);
    }
    var count = reader.ReadCount();
    var roles = new Dictionary<string, ZoneTreeSqlRole>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < count; ++i)
    {
      var database = reader.ReadString() ?? string.Empty;
      var role = (ZoneTreeSqlRole)reader.ReadByte();
      if (database != ZoneTreeSqlServerUser.EveryDatabase)
        CheckDatabaseName(database);
      if (role is not (ZoneTreeSqlRole.Read or ZoneTreeSqlRole.Write or ZoneTreeSqlRole.Owner))
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"Role {(int)role} is not read, write or owner.");
      roles[database] = role;
    }
    return new UserRequest(name, (flags & SetUserFlags.Admin) != 0, (flags & SetUserFlags.CertificateOnly) != 0, credential, roles);
  }

  /// <summary>
  /// A database name: letters, digits, '_', '-' and '.', at most 128 characters, not starting with '.' or '-'. The
  /// host may use it in a path, so nothing else passes.
  /// </summary>
  internal static void CheckDatabaseName(string name)
  {
    var valid = name.Length is > 0 and <= MaxNameLength && name[0] is not ('.' or '-');
    foreach (var c in name)
      valid &= char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.';
    if (!valid)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error,
          $"'{name}' is not a database name: letters, digits, '_', '-' and '.', at most {MaxNameLength} characters, not starting with '.' or '-'.");
  }

  internal static void CheckUserName(string name)
  {
    var valid = name.Length is > 0 and <= MaxNameLength;
    foreach (var c in name)
      valid &= !char.IsControl(c);
    if (!valid)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"A user name has 1 to {MaxNameLength} characters, none of them a control character.");
  }
}
