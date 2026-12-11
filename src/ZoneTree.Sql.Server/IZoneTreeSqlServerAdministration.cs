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
  /// <param name="database">The database, which the host opened.</param>
  /// <param name="cancellationToken">Cancelled when the administrator's connection closes.</param>
  ValueTask DropDatabaseAsync(string name, ZoneTreeSqlDatabase database, CancellationToken cancellationToken);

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
}
