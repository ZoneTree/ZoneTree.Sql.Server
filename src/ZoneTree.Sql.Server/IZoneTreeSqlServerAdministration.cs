namespace ZoneTree.Sql.Server;

/// <summary>
/// What a host does for the server's administration operations that change databases and users
/// (<see cref="ZoneTreeSqlServerOptions.Administration"/>). The server knows neither files nor where users are kept,
/// so the host creates, drops and stores them; the server checks that an administrator asked, validates names, and
/// calls one of these methods at a time.
/// </summary>
public interface IZoneTreeSqlServerAdministration
{
  /// <summary>
  /// Creates a database and opens it; the server serves it under <paramref name="name"/> once this returns. The
  /// server has no database of that name (compared case-insensitively) when it calls this.
  /// </summary>
  /// <param name="name">Letters, digits, '_', '-' and '.', at most 128 characters, not starting with '.' or '-'.</param>
  /// <param name="singleFile">Keep the database in one file instead of a directory.</param>
  /// <param name="cancellationToken">Cancelled when the administrator's connection closes.</param>
  ValueTask<ZoneTreeSqlDatabase> CreateDatabaseAsync(string name, bool singleFile, CancellationToken cancellationToken);

  /// <summary>
  /// Closes a database and deletes it. The server has stopped serving it and closed its sessions, rolling back
  /// their transactions, before it calls this.
  /// </summary>
  /// <param name="name">The name the server served it by.</param>
  /// <param name="database">The database, which the host opened; null for one that is offline, which the host closed.</param>
  /// <param name="cancellationToken">Cancelled when the administrator's connection closes.</param>
  ValueTask DropDatabaseAsync(string name, ZoneTreeSqlDatabase database, CancellationToken cancellationToken);

  /// <summary>
  /// Whether the host can keep a database offline: <see cref="TakeDatabaseOfflineAsync"/> and
  /// <see cref="BringDatabaseOnlineAsync"/>. The server asks before it ends any session; false, as this default is,
  /// refuses both.
  /// </summary>
  bool KeepsDatabasesOffline => false;

  /// <summary>
  /// Closes a database, releasing its files, and keeps it offline until <see cref="BringDatabaseOnlineAsync"/>, also
  /// when the host starts again (<see cref="ZoneTreeSqlServerOptions.OfflineDatabases"/>). The server has stopped
  /// serving it and closed its sessions, rolling back their transactions, before it calls this. A host that fails
  /// leaves the database open: the server then serves it again.
  /// </summary>
  /// <param name="name">The name the server served it by.</param>
  /// <param name="database">The database, which the host opened.</param>
  /// <param name="cancellationToken">Not cancelled: the database is offline once this returns.</param>
  ValueTask TakeDatabaseOfflineAsync(string name, ZoneTreeSqlDatabase database, CancellationToken cancellationToken) =>
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "The server's host keeps no databases offline.");

  /// <summary>
  /// Opens a database that is offline; the server serves it once this returns. A host that fails leaves it offline,
  /// and one that no longer has its files fails rather than open an empty database in its place.
  /// </summary>
  /// <param name="name">The name the server served it by.</param>
  /// <param name="cancellationToken">Cancelled when the administrator's connection closes.</param>
  ValueTask<ZoneTreeSqlDatabase> BringDatabaseOnlineAsync(string name, CancellationToken cancellationToken) =>
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "The server's host keeps no databases offline.");

  /// <summary>The users, for the administrator's list; the server sends their names, roles and whether they administer, never their keys.</summary>
  ValueTask<IReadOnlyList<ZoneTreeSqlServerUser>> ListUsersAsync(CancellationToken cancellationToken);

  /// <summary>
  /// Adds a user, or replaces the user of the same name; <see cref="ZoneTreeSqlServerOptions.Users"/> finds the new
  /// one from now on. The credential was derived by the administrator's client: the password never reached the
  /// server. A certificate-only user (<see cref="ZoneTreeSqlServerUser.IsCertificateOnly"/>) has none: the host
  /// keeps that it has none. Sessions open already keep the role they opened with.
  /// </summary>
  ValueTask SetUserAsync(ZoneTreeSqlServerUser user, CancellationToken cancellationToken);

  /// <summary>
  /// Removes a user; false when there is none of that name. The server then ends the user's sessions; its
  /// connections stay, and can open no session.
  /// </summary>
  ValueTask<bool> RemoveUserAsync(string name, CancellationToken cancellationToken);

  /// <summary>
  /// Backs a database up while the server goes on serving it (<see cref="ZoneTreeSqlDatabase.BackupAsync"/>), into
  /// a backup the host places, as it places databases; returns where the backup is, for the administrator. The
  /// server does not drop the database meanwhile, and runs other administration operations alongside. A host
  /// that keeps no backups refuses them, as this default does.
  /// </summary>
  /// <param name="name">The name the server serves the database by.</param>
  /// <param name="database">The database, which the host opened.</param>
  /// <param name="backup">
  /// The backup's name, which the administrator gave, with the rules of a database name; null for one the host
  /// makes.
  /// </param>
  /// <param name="singleFile">True for one file, false for a directory, null for the database's own layout.</param>
  /// <param name="cancellationToken">
  /// Cancelled when the administrator's connection closes, or the server stops: the backup then leaves nothing.
  /// </param>
  ValueTask<string> BackupDatabaseAsync(string name, ZoneTreeSqlDatabase database, string backup, bool? singleFile, CancellationToken cancellationToken) =>
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "The server's host keeps no backups.");
}
