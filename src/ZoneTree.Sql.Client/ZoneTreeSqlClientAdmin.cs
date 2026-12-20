using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Client;

/// <summary>
/// The server's administration, through a client's connection (<see cref="ZoneTreeSqlClient.Admin"/>): databases,
/// users and their roles, sessions, and drain. Only an administrator may use it; anyone else gets a
/// <see cref="ZoneTreeSqlException"/> with <see cref="ZoneTreeSqlErrorCode.Auth"/>. These operations run on the server's
/// control lane, so they are served while SQL holds every general handler.
/// </summary>
public sealed class ZoneTreeSqlClientAdmin
{
  readonly ZoneTreeSqlClient client;

  internal ZoneTreeSqlClientAdmin(ZoneTreeSqlClient client) => this.client = client;

  /// <summary>The server's databases, by name, with the sessions open on each, and those that are offline.</summary>
  public async ValueTask<IReadOnlyList<ZoneTreeSqlClientDatabaseInfo>> ListDatabasesAsync(CancellationToken cancellationToken = default)
  {
    var result = await RequestAsync(WireProtocol.ListDatabases, new WireBuffer(1), cancellationToken).ConfigureAwait(false);
    return Read(result.Span, static (ref WireReader reader) =>
    {
      var databases = new ZoneTreeSqlClientDatabaseInfo[reader.ReadCount()];
      for (var i = 0; i < databases.Length; ++i)
        databases[i] = new ZoneTreeSqlClientDatabaseInfo(reader.ReadString(), reader.ReadCount(), ((DatabaseStateFlags)reader.ReadByte() & DatabaseStateFlags.Offline) != 0);
      return databases;
    });
  }

  /// <summary>Creates a database, which the server serves at once; in one file instead of a directory with <paramref name="singleFile"/>.</summary>
  /// <param name="name">Letters, digits, '_', '-' and '.', at most 128 characters, not starting with '.' or '-'.</param>
  /// <param name="singleFile">Keep the database in one file.</param>
  /// <param name="cancellationToken">Stops waiting for the server.</param>
  public async ValueTask CreateDatabaseAsync(string name, bool singleFile = false, CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    var request = new WireBuffer(64);
    request.WriteString(name);
    request.WriteVarint((ulong)(singleFile ? CreateDatabaseFlags.SingleFile : CreateDatabaseFlags.None));
    await RequestAsync(WireProtocol.CreateDatabase, request, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Drops a database: the server ends its sessions, rolling back their transactions, then closes and deletes it.
  /// </summary>
  public async ValueTask DropDatabaseAsync(string name, CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    var request = new WireBuffer(64);
    request.WriteString(name);
    await RequestAsync(WireProtocol.DropDatabase, request, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Takes a database offline: the server ends its sessions, rolling back their transactions, then closes it and
  /// releases its files, which can then be copied or moved. It stays offline, also when the server starts again,
  /// until <see cref="BringDatabaseOnlineAsync"/>; until then no one opens it, administrators included. Nothing is
  /// done when it is offline already.
  /// </summary>
  /// <param name="name">The database.</param>
  /// <param name="cancellationToken">Stops waiting for the server.</param>
  public ValueTask TakeDatabaseOfflineAsync(string name, CancellationToken cancellationToken = default) =>
      SetDatabaseStateAsync(name, DatabaseStateFlags.Offline, cancellationToken);

  /// <summary>Opens a database that is offline, and serves it again. Nothing is done when it is online already.</summary>
  /// <param name="name">The database.</param>
  /// <param name="cancellationToken">Stops waiting for the server.</param>
  public ValueTask BringDatabaseOnlineAsync(string name, CancellationToken cancellationToken = default) =>
      SetDatabaseStateAsync(name, DatabaseStateFlags.None, cancellationToken);

  async ValueTask SetDatabaseStateAsync(string name, DatabaseStateFlags flags, CancellationToken cancellationToken)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    var request = new WireBuffer(64);
    request.WriteString(name);
    request.WriteVarint((ulong)flags);
    await RequestAsync(WireProtocol.SetDatabaseState, request, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Backs a database up while the server goes on serving it: the copy holds the database at one commit, and
  /// opens as any database. The server's host places it (ztsqld under its data root's <c>backups/</c>); returns
  /// where it is. Cancelling stops the backup, which then leaves nothing behind.
  /// </summary>
  /// <param name="database">The database to back up.</param>
  /// <param name="backup">The backup's name, with the rules of a database name; null for one the host makes.</param>
  /// <param name="singleFile">True for one file, false for a directory, null for the database's own layout.</param>
  /// <param name="cancellationToken">Stops the backup.</param>
  public async ValueTask<string> BackupDatabaseAsync(string database, string backup = null, bool? singleFile = null,
      CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(database);
    var request = new WireBuffer(64);
    request.WriteString(database);
    request.WriteString(backup);
    request.WriteVarint((ulong)(singleFile switch { true => BackupFlags.SingleFile, false => BackupFlags.Directory, null => BackupFlags.None }));
    var result = await RequestAsync(WireProtocol.Backup, request, cancellationToken).ConfigureAwait(false);
    return Read(result.Span, static (ref WireReader reader) => reader.ReadString());
  }

  /// <summary>
  /// Adds a user, or replaces the user of the same name. The client derives the SCRAM-SHA-256 credential (salt,
  /// StoredKey and ServerKey) from the password, so the password never travels; with a null password the user keeps
  /// the credential it has, or its lack of one (<see cref="SetCertificateUserAsync"/>), and only its roles and
  /// administration change. Sessions open already keep their role.
  /// </summary>
  /// <param name="name">The user's name.</param>
  /// <param name="password">The user's password; null to keep the user's credential.</param>
  /// <param name="isAdmin">An administrator administers the server and owns every database.</param>
  /// <param name="roles">The user's role per database; <c>*</c> applies to every database.</param>
  /// <param name="cancellationToken">Stops waiting for the server.</param>
  public async ValueTask SetUserAsync(string name, string password, bool isAdmin, IReadOnlyDictionary<string, ZoneTreeSqlClientRole> roles,
      CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    if (password != null && password.Length == 0)
      throw new ArgumentException("A password cannot be empty; pass null to keep the user's credential.", nameof(password));
    var request = new WireBuffer(256);
    request.WriteString(name);
    var flags = isAdmin ? SetUserFlags.Admin : SetUserFlags.None;
    if (password != null)
      flags |= SetUserFlags.HasCredential;
    request.WriteVarint((ulong)flags);
    if (password != null)
    {
      var credential = Scram.Derive(password, Scram.NewSalt(), Scram.DefaultIterations);
      request.WriteLengthPrefixed(credential.Salt);
      request.WriteVarint((ulong)credential.Iterations);
      request.WriteLengthPrefixed(credential.StoredKey);
      request.WriteLengthPrefixed(credential.ServerKey);
    }
    WriteRoles(request, roles);
    await RequestAsync(WireProtocol.SetUser, request, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Adds a user without a password, or replaces the user of the same name with one: it logs in with a client
  /// certificate that names it, through a TLS endpoint that binds users to certificates, and nowhere else. A
  /// server that binds no users to certificates refuses it. Sessions open already keep their role.
  /// </summary>
  /// <param name="name">The user's name, as its certificate names it.</param>
  /// <param name="isAdmin">An administrator administers the server and owns every database.</param>
  /// <param name="roles">The user's role per database; <c>*</c> applies to every database.</param>
  /// <param name="cancellationToken">Stops waiting for the server.</param>
  public async ValueTask SetCertificateUserAsync(string name, bool isAdmin, IReadOnlyDictionary<string, ZoneTreeSqlClientRole> roles,
      CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    var request = new WireBuffer(256);
    request.WriteString(name);
    request.WriteVarint((ulong)((isAdmin ? SetUserFlags.Admin : SetUserFlags.None) | SetUserFlags.CertificateOnly));
    WriteRoles(request, roles);
    await RequestAsync(WireProtocol.SetUser, request, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Makes the SCRAM-SHA-256 verifier of a password, for SQL's <c>CREATE USER name PASSWORD '...'</c> and
  /// <c>ALTER USER name PASSWORD '...'</c>, which take no password: what the server keeps of it, with a new random
  /// salt, in PostgreSQL's format (<c>SCRAM-SHA-256$&lt;iterations&gt;:&lt;salt&gt;$&lt;StoredKey&gt;:&lt;ServerKey&gt;</c>).
  /// It is made here, so the password never leaves the client. A verifier cannot log in as the user, but whoever
  /// reads it can test guesses of the password against it: keep it as you would a password's hash.
  /// </summary>
  /// <param name="password">The password.</param>
  /// <param name="iterations">The PBKDF2 iterations a login computes, from 4096 to 10,000,000.</param>
  public static string CreatePasswordVerifier(string password, int iterations = Scram.DefaultIterations)
  {
    ArgumentException.ThrowIfNullOrEmpty(password);
    ArgumentOutOfRangeException.ThrowIfLessThan(iterations, Scram.DefaultIterations);
    ArgumentOutOfRangeException.ThrowIfGreaterThan(iterations, Scram.MaxIterations);
    return Scram.FormatVerifier(Scram.Derive(password, Scram.NewSalt(), iterations));
  }

  static void WriteRoles(WireBuffer request, IReadOnlyDictionary<string, ZoneTreeSqlClientRole> roles)
  {
    request.WriteVarint((ulong)(roles?.Count ?? 0));
    if (roles == null)
      return;
    foreach (var (database, role) in roles)
    {
      if (role is not (ZoneTreeSqlClientRole.Read or ZoneTreeSqlClientRole.Write or ZoneTreeSqlClientRole.Owner))
        throw new ArgumentException($"The role of database '{database}' is not Read, Write or Owner.", nameof(roles));
      request.WriteString(database);
      request.WriteByte((byte)role);
    }
  }

  /// <summary>Removes a user; the server ends the user's sessions.</summary>
  public async ValueTask RemoveUserAsync(string name, CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    var request = new WireBuffer(64);
    request.WriteString(name);
    await RequestAsync(WireProtocol.RemoveUser, request, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The users: names, roles and whether they administer; never their keys.</summary>
  public async ValueTask<IReadOnlyList<ZoneTreeSqlClientUserInfo>> ListUsersAsync(CancellationToken cancellationToken = default)
  {
    var result = await RequestAsync(WireProtocol.ListUsers, new WireBuffer(1), cancellationToken).ConfigureAwait(false);
    return Read(result.Span, static (ref WireReader reader) =>
    {
      var users = new ZoneTreeSqlClientUserInfo[reader.ReadCount()];
      for (var i = 0; i < users.Length; ++i)
      {
        var name = reader.ReadString();
        var flags = (UserInfoFlags)reader.ReadByte();
        var count = reader.ReadCount();
        var roles = new Dictionary<string, ZoneTreeSqlClientRole>(StringComparer.OrdinalIgnoreCase);
        for (var r = 0; r < count; ++r)
        {
          var database = reader.ReadString() ?? string.Empty;
          roles[database] = (ZoneTreeSqlClientRole)reader.ReadByte();
        }
        users[i] = new ZoneTreeSqlClientUserInfo(name, (flags & UserInfoFlags.Admin) != 0, roles, (flags & UserInfoFlags.CertificateOnly) != 0);
      }
      return users;
    });
  }

  /// <summary>The sessions open on the server, over every connection, by id.</summary>
  public async ValueTask<IReadOnlyList<ZoneTreeSqlClientSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken = default)
  {
    var result = await RequestAsync(WireProtocol.ListSessions, new WireBuffer(1), cancellationToken).ConfigureAwait(false);
    return Read(result.Span, static (ref WireReader reader) =>
    {
      var sessions = new ZoneTreeSqlClientSessionInfo[reader.ReadCount()];
      for (var i = 0; i < sessions.Length; ++i)
      {
        var id = (long)reader.ReadVarint();
        var user = reader.ReadString();
        var database = reader.ReadString();
        var application = reader.ReadString();
        var address = reader.ReadString();
        var flags = (SessionInfoFlags)reader.ReadByte();
        var age = TimeSpan.FromMilliseconds(reader.ReadVarint());
        var transaction = TimeSpan.FromMilliseconds(reader.ReadVarint());
        var statement = reader.ReadString();
        var running = TimeSpan.FromMilliseconds(reader.ReadVarint());
        var cursors = reader.ReadCount();
        sessions[i] = new ZoneTreeSqlClientSessionInfo(id, user, database, application, address,
            (flags & SessionInfoFlags.InTransaction) != 0, (flags & SessionInfoFlags.ReadOnly) != 0, age,
            (flags & SessionInfoFlags.InTransaction) != 0 ? transaction : null,
            statement, (flags & SessionInfoFlags.Running) != 0 ? running : null, cursors);
      }
      return sessions;
    });
  }

  /// <summary>
  /// Ends a session: its running statement is interrupted and its transaction rolls back. Its client learns it at
  /// its next request, as a <see cref="ZoneTreeSqlErrorCode.Connection"/> error, and does not use the session again.
  /// </summary>
  public async ValueTask KillSessionAsync(long id, CancellationToken cancellationToken = default)
  {
    var request = new WireBuffer(16);
    request.WriteVarint((ulong)id);
    await RequestAsync(WireProtocol.KillSession, request, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Drains the server: it opens no more sessions, lets running statements, transactions and cursors finish within
  /// <paramref name="timeout"/> (zero for the server's own), then rolls back the rest and ends every session. A host
  /// such as ztsqld then closes its databases and exits, which can close this connection before the answer arrives.
  /// Returns the sessions the drain interrupted, or null when the server closed the connection before its answer:
  /// either way the drain is complete when this returns.
  /// </summary>
  public async ValueTask<int?> DrainAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
  {
    var request = new WireBuffer(16);
    request.WriteVarint(timeout <= TimeSpan.Zero ? 0UL : (ulong)Math.Max(1, (long)timeout.TotalMilliseconds));
    try
    {
      var result = await RequestAsync(WireProtocol.Drain, request, cancellationToken).ConfigureAwait(false);
      return Read(result.Span, static (ref WireReader reader) => (int?)reader.ReadCount());
    }
    catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Connection && e.InnerException == null)
    {
      // The connection closed after the request went out (a connection that could not take the request fails
      // with the transport's exception inside): the server finished the drain and closed it before its answer.
      return null;
    }
  }

  async ValueTask<ReadOnlyMemory<byte>> RequestAsync(string operation, WireBuffer request, CancellationToken cancellationToken)
  {
    var peer = await client.PeerAsync(cancellationToken).ConfigureAwait(false);
    var result = await ZoneTreeSqlClient.RequestAsync(peer, WireProtocol.ControlService, operation, request, cancellationToken).ConfigureAwait(false);
    // Throws the server's error.
    ZoneTreeSqlClient.OpenResponse(result.Payload.Span);
    return result.Payload;
  }

  delegate T Reader<out T>(ref WireReader reader);

  static T Read<T>(ReadOnlySpan<byte> payload, Reader<T> read)
  {
    var reader = ZoneTreeSqlClient.OpenResponse(payload);
    try
    {
      return read(ref reader);
    }
    catch (WireFormatException e)
    {
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, e.Message, e);
    }
  }
}

/// <summary>What a user may do in a database, as the server's administration sets it.</summary>
public enum ZoneTreeSqlClientRole
{
  /// <summary>No access.</summary>
  None = 0,

  /// <summary>Queries only: the session is read-only.</summary>
  Read = 1,

  /// <summary>Queries, DML and DDL, without settings of the whole database or access to the server's files.</summary>
  Write = 2,

  /// <summary>Write, and the settings of the whole database.</summary>
  Owner = 3,
}

/// <summary>A database of the server.</summary>
/// <param name="Name">The name sessions open it by.</param>
/// <param name="Sessions">The sessions open on it now.</param>
/// <param name="IsOffline">An administrator took it offline: no session opens on it until it is brought online.</param>
public sealed record ZoneTreeSqlClientDatabaseInfo(string Name, int Sessions, bool IsOffline = false);

/// <summary>A user of the server; never its keys.</summary>
/// <param name="Name">The user's name.</param>
/// <param name="IsAdmin">An administrator administers the server and owns every database.</param>
/// <param name="Roles">The user's role per database; <c>*</c> applies to every database.</param>
/// <param name="IsCertificateOnly">The user has no password: it logs in with a client certificate that names it.</param>
public sealed record ZoneTreeSqlClientUserInfo(string Name, bool IsAdmin, IReadOnlyDictionary<string, ZoneTreeSqlClientRole> Roles, bool IsCertificateOnly);

/// <summary>A session open on the server, at the moment the list was made.</summary>
/// <param name="Id">The session's id, unique across the server (<see cref="ZoneTreeSqlClientSession.Id"/>).</param>
/// <param name="User">The user its connection authenticated as.</param>
/// <param name="Database">The database it opened.</param>
/// <param name="ApplicationName">The application name its client gave, or null.</param>
/// <param name="ClientAddress">The client's address, as <c>host:port</c> over TCP; null over a Unix socket.</param>
/// <param name="InTransaction">An explicit transaction is open.</param>
/// <param name="ReadOnly">The session is read-only.</param>
/// <param name="Age">How long the session has been open.</param>
/// <param name="TransactionAge">How long its explicit transaction has been open; null when none is.</param>
/// <param name="Statement">The SQL text the session runs now; null when it runs nothing.</param>
/// <param name="StatementDuration">How long the request running the statement has run; null when it runs nothing.</param>
/// <param name="OpenCursors">Results whose rows the client has not read to the end.</param>
public sealed record ZoneTreeSqlClientSessionInfo(long Id, string User, string Database, string ApplicationName, string ClientAddress,
    bool InTransaction, bool ReadOnly, TimeSpan Age, TimeSpan? TransactionAge, string Statement, TimeSpan? StatementDuration, int OpenCursors);
