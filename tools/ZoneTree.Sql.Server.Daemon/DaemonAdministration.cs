using System.Collections.Concurrent;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>
/// The daemon's side of the administration operations: databases are directories and files under the data root,
/// users are rows of <c>_system</c>. The server calls one change at a time.
/// </summary>
sealed class DaemonAdministration(DataRoot root, SystemDatabase system, StorageSettings storage) : IZoneTreeSqlServerAdministration
{
  // Where each database the daemon opened lives, to close and delete it when it is dropped.
  readonly ConcurrentDictionary<ZoneTreeSqlDatabase, (string Name, string Path, bool SingleFile)> opened = new(ReferenceEqualityComparer.Instance);

  /// <summary>Opens a database of the data root, as the daemon does at start, with its storage settings.</summary>
  public ZoneTreeSqlDatabase Open(string name, string path, bool singleFile)
  {
    var database = root.Open(path, singleFile, options => storage.Apply(name, options));
    opened[database] = (name, path, singleFile);
    return database;
  }

  public ValueTask<ZoneTreeSqlDatabase> CreateDatabaseAsync(string name, bool singleFile, CancellationToken cancellationToken)
  {
    // A directory database named x.ztdb would read as the file database x.
    if (name.EndsWith(DataRoot.FileExtension, StringComparison.OrdinalIgnoreCase))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"A database name cannot end with {DataRoot.FileExtension}.");
    if (OperatingSystem.IsWindows() && DataRoot.ReservedWindowsName(name))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"'{name}' is not a valid database name on Windows.");
    if (root.Takes(name))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The data root has a database named '{name}' on disk already, which the server does not serve.");
    var path = root.PathOf(name, singleFile);
    var database = Open(name, path, singleFile);
    Log.Info($"created database name={name} path={path}");
    return ValueTask.FromResult(database);
  }

  public ValueTask DropDatabaseAsync(string name, ZoneTreeSqlDatabase database, CancellationToken cancellationToken)
  {
    if (database == null)
      return DropOfflineAsync(name);
    if (!opened.TryRemove(database, out var entry))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The daemon did not open the database '{name}'.");
    database.Maintenance.TryCancelBackgroundThreads();
    database.Dispose();
    Delete(entry.Path, entry.SingleFile);
    system.RemoveRolesOn(name);
    Log.Info($"dropped database name={name} path={entry.Path}");
    return ValueTask.CompletedTask;
  }

  /// <summary>Drops a database that is offline: its files, unless they were moved away, its roles, and the record of it.</summary>
  ValueTask DropOfflineAsync(string name)
  {
    var (path, singleFile) = root.Find(name);
    if (path != null)
      Delete(path, singleFile);
    system.RemoveRolesOn(name);
    // Last: until then the files left by a failure do not open as a database at the next start.
    system.SetOffline(name, false);
    Log.Info($"dropped offline database name={name} path={path ?? "-"}");
    return ValueTask.CompletedTask;
  }

  static void Delete(string path, bool singleFile)
  {
    if (singleFile)
      File.Delete(path);
    else
      Directory.Delete(path, recursive: true);
  }

  public bool KeepsDatabasesOffline => true;

  public ValueTask TakeDatabaseOfflineAsync(string name, ZoneTreeSqlDatabase database, CancellationToken cancellationToken)
  {
    if (!opened.TryGetValue(database, out var entry))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The daemon did not open the database '{name}'.");
    // First: a failure leaves the database open, and a crash after it leaves the database offline.
    system.SetOffline(name, true);
    opened.TryRemove(database, out _);
    Close(database, name);
    Log.Info($"took database offline name={name} path={entry.Path}");
    return ValueTask.CompletedTask;
  }

  public ValueTask<ZoneTreeSqlDatabase> BringDatabaseOnlineAsync(string name, CancellationToken cancellationToken)
  {
    var (path, singleFile) = root.Find(name);
    if (path == null)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, $"The database '{name}' has no files in {root.Databases}: put them back to bring it online, or drop it.");
    var database = Open(name, path, singleFile);
    try
    {
      system.SetOffline(name, false);
    }
    catch
    {
      opened.TryRemove(database, out _);
      database.Dispose();
      throw;
    }
    Log.Info($"brought database online name={name} path={path}");
    return ValueTask.FromResult(database);
  }

  /// <summary>
  /// Backs a database up under the data root's backups/: a directory, or a .ztdb file, as a database is kept. A
  /// backup without a name is named after its database and the UTC time.
  /// </summary>
  public async ValueTask<string> BackupDatabaseAsync(string name, ZoneTreeSqlDatabase database, string backup, bool? singleFile,
      CancellationToken cancellationToken)
  {
    if (!opened.TryGetValue(database, out var entry))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"The daemon did not open the database '{name}'.");
    if (backup != null && backup.EndsWith(DataRoot.FileExtension, StringComparison.OrdinalIgnoreCase))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"A backup name cannot end with {DataRoot.FileExtension}.");
    backup ??= $"{name}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
    if (OperatingSystem.IsWindows() && DataRoot.ReservedWindowsName(backup))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"'{backup}' is not a valid backup name on Windows.");
    var layout = singleFile ?? entry.SingleFile;
    var path = Path.Combine(root.Backups, layout ? backup + DataRoot.FileExtension : backup);
    if (File.Exists(path) || Directory.Exists(path))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"A backup named '{backup}' exists already.");
    Directory.CreateDirectory(root.Backups);
    var watch = System.Diagnostics.Stopwatch.StartNew();
    Log.Info($"backing up database name={name} path={path}");
    try
    {
      await database.BackupAsync(path, layout, cancellationToken).ConfigureAwait(false);
    }
    catch (Exception e)
    {
      Log.Warn($"backup failed database={name} path={path}: {e.Message}");
      throw;
    }
    Log.Info($"backed up database name={name} path={path} ms={watch.ElapsedMilliseconds}");
    return path;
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
      Close(database, entry.Name);
      if (Log.Terminal is { } ui)
        ui.Row("Closed", entry.Name);
      else
        Log.Info($"closed database name={entry.Name}");
    }
    opened.Clear();
  }

  static void Close(ZoneTreeSqlDatabase database, string name)
  {
    try
    {
      database.Checkpoint();
    }
    catch (Exception e) when (e is ZoneTreeSqlException or IOException)
    {
      Log.Warn($"checkpoint failed database={name}: {e.Message}");
    }
    database.Dispose();
  }
}
