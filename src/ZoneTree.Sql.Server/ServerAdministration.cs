using System.Diagnostics;
using PureGate.Socket.Protocol;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server;

/// <summary>
/// The administration operations (<c>admin.*</c> on the control service, docs/protocol.md). Only an administrator
/// may run them; with no users configured every connection is trusted, as for sessions. Databases and users are the
/// host's (<see cref="IZoneTreeSqlServerAdministration"/>); sessions, kill and drain are the server's own. Not a hot
/// path: each response is a buffer of its own.
/// </summary>
sealed class ServerAdministration(ServerCore core)
{
  const int MaxNameLength = 128;

  // The operations that change databases or users run one at a time.
  readonly SemaphoreSlim changes = new(1, 1);

  // The backups running, per database: a backup runs for as long as its database's size takes, beside the other
  // operations, and the database is not dropped meanwhile. Counted under backupsSync, and begun under changes.
  readonly Dictionary<ZoneTreeSqlDatabase, int> backups = new(ReferenceEqualityComparer.Instance);
  readonly Lock backupsSync = new();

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
          ListDatabases(output);
          break;
        case WireProtocol.CreateDatabase:
          await CreateDatabaseAsync(payload, cancellationToken).ConfigureAwait(false);
          break;
        case WireProtocol.DropDatabase:
          await DropDatabaseAsync(payload, cancellationToken).ConfigureAwait(false);
          break;
        case WireProtocol.ListUsers:
          await ListUsersAsync(output, cancellationToken).ConfigureAwait(false);
          break;
        case WireProtocol.SetUser:
          await SetUserAsync(payload, cancellationToken).ConfigureAwait(false);
          break;
        case WireProtocol.RemoveUser:
          await RemoveUserAsync(payload, cancellationToken).ConfigureAwait(false);
          break;
        case WireProtocol.ListSessions:
          ListSessions(output);
          break;
        case WireProtocol.KillSession:
          await KillSessionAsync(payload).ConfigureAwait(false);
          break;
        case WireProtocol.Drain:
          output.WriteVarint((ulong)await DrainAsync(payload).ConfigureAwait(false));
          break;
        case WireProtocol.Backup:
          output.WriteString(await BackupAsync(payload, cancellationToken).ConfigureAwait(false));
          break;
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

  /// <summary>Asked of the user store at each operation, so a user who stops being an administrator stops at once.</summary>
  async ValueTask AuthorizeAsync(ServerConnection connection, CancellationToken cancellationToken)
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

  // ───────────────────────────── Databases ─────────────────────────────

  void ListDatabases(WireBuffer output)
  {
    var sessions = new Dictionary<ZoneTreeSqlDatabase, int>(ReferenceEqualityComparer.Instance);
    foreach (var session in core.Sessions.Values)
      sessions[session.Sql.Database] = sessions.GetValueOrDefault(session.Sql.Database) + 1;
    var databases = core.Options.Databases.ToArray();
    Array.Sort(databases, static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key));
    output.WriteVarint((ulong)databases.Length);
    foreach (var (name, database) in databases)
    {
      output.WriteString(name);
      output.WriteVarint((ulong)sessions.GetValueOrDefault(database));
    }
  }

  async ValueTask CreateDatabaseAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
  {
    var (name, flags) = ReadNameAndFlags(payload.Span);
    CheckDatabaseName(name);
    var host = Host();
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      if (core.IsDraining)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Connection, "The server is shutting down: it creates no databases.");
      if (core.Options.Databases.ContainsKey(name))
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The server has a database named '{name}' already.");
      var database = await host.CreateDatabaseAsync(name, (flags & (int)CreateDatabaseFlags.SingleFile) != 0, cancellationToken).ConfigureAwait(false)
          ?? throw new InvalidOperationException("The host created no database.");
      core.Options.Databases[name] = database;
    }
    finally
    {
      changes.Release();
    }
  }

  async ValueTask DropDatabaseAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
  {
    var name = ReadName(payload.Span);
    var host = Host();
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      // By the name it is served by, which may differ in case from the request's.
      var (served, database) = core.Options.Databases.FirstOrDefault(d => StringComparer.OrdinalIgnoreCase.Equals(d.Key, name));
      if (database != null)
      {
        lock (backupsSync)
        {
          if (backups.ContainsKey(database))
            throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Busy, $"A backup of the database '{served}' is running: drop it once the backup is done.");
        }
      }
      if (database == null || !core.Options.Databases.TryRemove(served, out _))
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, $"The server has no database named '{name}'.");
      // No session opens on it from now on (an opening one checks again once registered); those open end, and
      // their transactions roll back, before the host closes and deletes it.
      await core.EndSessionsAsync(s => ReferenceEquals(s.Sql.Database, database), $"its database '{served}' was dropped").ConfigureAwait(false);
      await host.DropDatabaseAsync(served, database, cancellationToken).ConfigureAwait(false);
    }
    finally
    {
      changes.Release();
    }
  }

  /// <summary>Backs a database up through the host; returns where the backup is.</summary>
  async ValueTask<string> BackupAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
  {
    var reader = new WireReader(payload.Span);
    var name = reader.ReadString() ?? string.Empty;
    var backup = reader.ReadString();
    var flags = (BackupFlags)reader.ReadCount();
    if (flags == (BackupFlags.SingleFile | BackupFlags.Directory))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "A backup is one file or a directory, not both.");
    if (backup != null)
      CheckDatabaseName(backup);
    bool? singleFile = (flags & BackupFlags.SingleFile) != 0 ? true : (flags & BackupFlags.Directory) != 0 ? false : null;
    var host = Host();
    string served;
    ZoneTreeSqlDatabase database;
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      if (core.IsDraining)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Connection, "The server is shutting down: it starts no backups.");
      (served, database) = core.Options.Databases.FirstOrDefault(d => StringComparer.OrdinalIgnoreCase.Equals(d.Key, name));
      if (database == null)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, $"The server has no database named '{name}'.");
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

  async ValueTask ListUsersAsync(WireBuffer output, CancellationToken cancellationToken)
  {
    var users = (await Host().ListUsersAsync(cancellationToken).ConfigureAwait(false)).ToArray();
    Array.Sort(users, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
    output.WriteVarint((ulong)users.Length);
    foreach (var user in users)
    {
      output.WriteString(user.Name);
      output.WriteByte((byte)((user.IsAdmin ? UserInfoFlags.Admin : UserInfoFlags.None) | (user.IsCertificateOnly ? UserInfoFlags.CertificateOnly : UserInfoFlags.None)));
      var roles = user.Roles.ToArray();
      Array.Sort(roles, static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key));
      output.WriteVarint((ulong)roles.Length);
      foreach (var (database, role) in roles)
      {
        output.WriteString(database);
        output.WriteByte((byte)role);
      }
    }
  }

  async ValueTask SetUserAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
  {
    var request = ReadUser(payload.Span);
    var host = Host();
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      ZoneTreeSqlServerUser user;
      if (request.Salt != null)
      {
        user = ZoneTreeSqlServerUser.FromCredential(request.Name, request.Salt, request.Iterations, request.StoredKey, request.ServerKey,
            request.Roles, request.IsAdmin);
      }
      else if (request.CertificateOnly)
      {
        // Such a user could log in nowhere: refused, so the mistake shows now.
        if (core.Options.TlsClientCertificateMode != ZoneTreeSqlClientCertificateMode.VerifyFull)
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error,
              "The server does not bind users to client certificates (TlsClientCertificateMode VerifyFull), so a certificate-only user could not log in.");
        user = ZoneTreeSqlServerUser.CreateForCertificate(request.Name, request.Roles, request.IsAdmin);
      }
      else
      {
        // The user keeps the credential it has, or its lack of one: roles change without the password.
        var users = core.Options.Users;
        var existing = users == null ? null : await users.FindAsync(request.Name, cancellationToken).ConfigureAwait(false);
        if (existing == null)
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The server has no user named '{request.Name}': a new user needs a password, or a client certificate.");
        user = existing.WithRoles(request.Roles, request.IsAdmin);
      }
      await host.SetUserAsync(user, cancellationToken).ConfigureAwait(false);
    }
    finally
    {
      changes.Release();
    }
  }

  async ValueTask RemoveUserAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
  {
    var name = ReadName(payload.Span);
    var host = Host();
    await changes.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      if (!await host.RemoveUserAsync(name, cancellationToken).ConfigureAwait(false))
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The server has no user named '{name}'.");
      await core.EndSessionsAsync(s => string.Equals(s.Connection.User, name, StringComparison.Ordinal), ServerSession.UserRemovedReason)
          .ConfigureAwait(false);
    }
    finally
    {
      changes.Release();
    }
  }

  // ───────────────────────────── Sessions and drain ─────────────────────────────

  void ListSessions(WireBuffer output)
  {
    var sessions = core.Sessions.Values.ToArray();
    Array.Sort(sessions, static (a, b) => a.Id.CompareTo(b.Id));
    var now = Stopwatch.GetTimestamp();
    output.WriteVarint((ulong)sessions.Length);
    foreach (var session in sessions)
      session.WriteInfo(output, now);
  }

  async ValueTask KillSessionAsync(ReadOnlyMemory<byte> payload)
  {
    var id = ReadNumber(payload.Span);
    if (!core.Sessions.TryRemove(id, out var session))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The server has no session {id}.");
    await session.EndAsync(ServerSession.KilledReason).ConfigureAwait(false);
  }

  Task<int> DrainAsync(ReadOnlyMemory<byte> payload)
  {
    var timeoutMs = ReadNumber(payload.Span);
    if ((ulong)timeoutMs > WireProtocol.MaxTimeoutMs)
      throw new WireFormatException("A timeout is out of range.");
    return core.DrainAsync(timeoutMs > 0 ? TimeSpan.FromMilliseconds(timeoutMs) : core.Options.DrainTimeout);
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

  sealed record UserRequest(string Name, bool IsAdmin, bool CertificateOnly, byte[] Salt, int Iterations, byte[] StoredKey, byte[] ServerKey,
      Dictionary<string, ZoneTreeSqlRole> Roles);

  static UserRequest ReadUser(ReadOnlySpan<byte> payload)
  {
    var reader = new WireReader(payload);
    var name = reader.ReadString() ?? string.Empty;
    CheckUserName(name);
    var flags = (SetUserFlags)reader.ReadCount();
    if ((flags & SetUserFlags.HasCredential) != 0 && (flags & SetUserFlags.CertificateOnly) != 0)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "A user has a password credential or logs in by certificate alone, not both.");
    byte[] salt = null, storedKey = null, serverKey = null;
    var iterations = 0;
    if ((flags & SetUserFlags.HasCredential) != 0)
    {
      salt = reader.ReadLengthPrefixed().ToArray();
      iterations = reader.ReadCount();
      storedKey = reader.ReadLengthPrefixed().ToArray();
      serverKey = reader.ReadLengthPrefixed().ToArray();
      if (salt.Length is 0 or > 1024 || storedKey.Length != 32 || serverKey.Length != 32)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "The credential is not a SCRAM-SHA-256 one: a salt and two 32-byte keys.");
      if (iterations < Scram.DefaultIterations || iterations > 10_000_000)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The credential's iterations must be from {Scram.DefaultIterations} to 10,000,000.");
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
    return new UserRequest(name, (flags & SetUserFlags.Admin) != 0, (flags & SetUserFlags.CertificateOnly) != 0, salt, iterations, storedKey, serverKey, roles);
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

  static void CheckUserName(string name)
  {
    var valid = name.Length is > 0 and <= MaxNameLength;
    foreach (var c in name)
      valid &= !char.IsControl(c);
    if (!valid)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"A user name has 1 to {MaxNameLength} characters, none of them a control character.");
  }
}
