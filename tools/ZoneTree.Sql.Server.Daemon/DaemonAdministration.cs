using System.Collections.Concurrent;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>
/// The daemon's side of the administration operations: databases are directories and files under the data root,
/// users are rows of <c>_system</c>. The server calls one change at a time.
/// </summary>
sealed class DaemonAdministration(DataRoot root, SystemDatabase system) : IZoneTreeSqlServerAdministration
{
  // Where each database the daemon opened lives, to close and delete it when it is dropped.
  readonly ConcurrentDictionary<ZoneTreeSqlDatabase, (string Name, string Path, bool SingleFile)> opened = new(ReferenceEqualityComparer.Instance);

  /// <summary>Opens a database of the data root, as the daemon does at start.</summary>
  public ZoneTreeSqlDatabase Open(string name, string path, bool singleFile)
  {
    var database = root.Open(path, singleFile);
    opened[database] = (name, path, singleFile);
    return database;
  }

  public ValueTask<ZoneTreeSqlDatabase> CreateDatabaseAsync(string name, bool singleFile, CancellationToken cancellationToken)
  {
    // A directory database named x.ztdb would read as the file database x.
    if (name.EndsWith(DataRoot.FileExtension, StringComparison.OrdinalIgnoreCase))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"A database name cannot end with {DataRoot.FileExtension}.");
    if (root.Takes(name))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The data root has a database named '{name}' on disk already, which the server does not serve.");
    var path = root.PathOf(name, singleFile);
    var database = Open(name, path, singleFile);
    Log.Info($"created database name={name} path={path}");
    return ValueTask.FromResult(database);
  }

  public ValueTask DropDatabaseAsync(string name, ZoneTreeSqlDatabase database, CancellationToken cancellationToken)
  {
    if (!opened.TryRemove(database, out var entry))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The daemon did not open the database '{name}'.");
    database.CancelMerges();
    database.Dispose();
    if (entry.SingleFile)
      File.Delete(entry.Path);
    else
      Directory.Delete(entry.Path, recursive: true);
    system.RemoveRolesOn(name);
    Log.Info($"dropped database name={name} path={entry.Path}");
    return ValueTask.CompletedTask;
  }

  public ValueTask<IReadOnlyList<ZoneTreeSqlServerUser>> ListUsersAsync(CancellationToken cancellationToken) =>
      ValueTask.FromResult(system.ListUsers());

  public ValueTask SetUserAsync(ZoneTreeSqlServerUser user, CancellationToken cancellationToken)
  {
    system.SetUser(user);
    var roles = string.Join(',', user.Roles.Select(r => $"{r.Key}:{r.Value.ToString().ToLowerInvariant()}"));
    Log.Info($"set user name={user.Name} admin={(user.IsAdmin ? "yes" : "no")} roles={(roles.Length == 0 ? "-" : roles)}");
    return ValueTask.CompletedTask;
  }

  public ValueTask<bool> RemoveUserAsync(string name, CancellationToken cancellationToken)
  {
    var removed = system.RemoveUser(name);
    if (removed)
      Log.Info($"removed user name={name}");
    return ValueTask.FromResult(removed);
  }

  /// <summary>Checkpoints and closes every database, as the daemon stops.</summary>
  public void CloseAll()
  {
    foreach (var (database, entry) in opened)
    {
      try
      {
        database.Checkpoint();
      }
      catch (Exception e) when (e is ZoneTreeSqlException or IOException)
      {
        Log.Warn($"checkpoint failed database={entry.Name}: {e.Message}");
      }
      database.Dispose();
      Log.Info($"closed database name={entry.Name}");
    }
    opened.Clear();
  }
}
