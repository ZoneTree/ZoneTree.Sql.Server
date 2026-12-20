using System.Collections.Concurrent;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>
/// The <c>_system</c> database of a data root: the users, with their SCRAM-SHA-256 credentials (never a password)
/// or none for a user who logs in with a client certificate alone, their roles per database, and the databases taken
/// offline. The server finds users in memory; a change is written in one transaction, synced to disk, before memory
/// follows it, so users and roles change without a restart and survive a crash. Its directory is the daemon's user's alone (0700).
/// </summary>
sealed class SystemDatabase : IZoneTreeSqlUserStore, IDisposable
{
  const string Format = "1";

  // A user's credential columns are all NULL for a certificate-only user, or none is.
  const string Schema = """
      CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
      CREATE TABLE users (
        name TEXT PRIMARY KEY,
        salt BLOB,
        iterations INTEGER,
        stored_key BLOB,
        server_key BLOB,
        admin BOOLEAN NOT NULL
      );
      CREATE TABLE roles (
        user_name TEXT NOT NULL,
        database_name TEXT NOT NULL,
        role TEXT NOT NULL,
        PRIMARY KEY (user_name, database_name)
      );
      """;

  // Made as the database opens: a data root of an earlier ztsqld has none.
  const string OfflineSchema = "CREATE TABLE IF NOT EXISTS offline_databases (name TEXT COLLATE NOCASE PRIMARY KEY)";

  readonly ZoneTreeSqlDatabase database;
  readonly Lock writes = new();
  readonly ConcurrentDictionary<string, ZoneTreeSqlServerUser> users = new(StringComparer.Ordinal);

  SystemDatabase(ZoneTreeSqlDatabase database) => this.database = database;

  /// <summary>Creates the database with its first user, an administrator.</summary>
  public static SystemDatabase Create(string path, ZoneTreeSqlServerUser administrator)
  {
    if (Directory.Exists(path))
      throw new IOException($"'{path}' exists already.");
    if (OperatingSystem.IsWindows())
      WindowsPaths.CreateCredentials(path);
    else
      Directory.CreateDirectory(path, OwnerOnly);
    var system = new SystemDatabase(ZoneTreeSqlDatabase.Open(path));
    try
    {
      using (var session = system.OpenSession())
      {
        session.Execute(s =>
        {
          s.Execute(Schema);
          s.Execute("INSERT INTO meta VALUES ('format', ?1)", Format);
        });
      }
      system.SetUser(administrator);
      return system;
    }
    catch
    {
      system.Dispose();
      throw;
    }
  }

  /// <summary>Opens the database and reads its users.</summary>
  public static SystemDatabase Open(string path)
  {
    // The users' keys are the daemon's user's alone, even in a data root copied or restored with looser modes.
    if (!OperatingSystem.IsWindows() && Directory.Exists(path) && (File.GetUnixFileMode(path) & ~OwnerOnly) != 0)
      File.SetUnixFileMode(path, OwnerOnly);
    var system = new SystemDatabase(ZoneTreeSqlDatabase.Open(path));
    try
    {
      system.Load();
      return system;
    }
    catch
    {
      system.Dispose();
      throw;
    }
  }

  ZoneTreeSqlSession OpenSession()
  {
    var session = database.OpenSession();
    // A change of users is rare and must survive a power loss.
    session.Synchronous = SynchronousMode.Full;
    return session;
  }

  /// <summary>The directory's mode: the users' keys are for the daemon's user alone.</summary>
  internal const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

  void Load()
  {
    using var session = OpenSession();
    if (session.ExecuteScalar("SELECT value FROM meta WHERE key = 'format'") is not string format || format != Format)
      throw new InvalidDataException($"The _system database has a format this ztsqld does not know.");
    session.Execute(OfflineSchema);
    var roles = new Dictionary<string, Dictionary<string, ZoneTreeSqlRole>>(StringComparer.Ordinal);
    using (var query = session.Prepare("SELECT user_name, database_name, role FROM roles"))
    {
      while (query.Step())
      {
        var user = query.GetString(0);
        if (!roles.TryGetValue(user, out var of))
          roles[user] = of = new Dictionary<string, ZoneTreeSqlRole>(StringComparer.OrdinalIgnoreCase);
        of[query.GetString(1)] = ParseRole(query.GetString(2));
      }
    }
    using (var query = session.Prepare("SELECT name, salt, iterations, stored_key, server_key, admin FROM users"))
    {
      while (query.Step())
      {
        var name = query.GetString(0);
        var nulls = 0;
        for (var c = 1; c <= 4; ++c)
          nulls += query.IsNull(c) ? 1 : 0;
        if (nulls is not (0 or 4))
          throw new InvalidDataException($"The _system database's user '{name}' has part of a credential.");
        users[name] = nulls == 4
            ? ZoneTreeSqlServerUser.CreateForCertificate(name, roles.GetValueOrDefault(name), query.GetBoolean(5))
            : ZoneTreeSqlServerUser.FromCredential(name, query.GetBlob(1), (int)query.GetInt64(2), query.GetBlob(3), query.GetBlob(4),
                roles.GetValueOrDefault(name), query.GetBoolean(5));
      }
    }
  }

  /// <summary>The databases an administrator took offline, whether or not their files are there.</summary>
  public List<string> ListOfflineDatabases()
  {
    using var session = OpenSession();
    var names = new List<string>();
    using var query = session.Prepare("SELECT name FROM offline_databases ORDER BY name");
    while (query.Step())
      names.Add(query.GetString(0));
    return names;
  }

  /// <summary>Keeps that a database is offline, or that it no longer is.</summary>
  public void SetOffline(string databaseName, bool offline)
  {
    lock (writes)
    {
      using var session = OpenSession();
      session.Execute(offline ? "INSERT OR IGNORE INTO offline_databases VALUES (?1)" : "DELETE FROM offline_databases WHERE name = ?1", databaseName);
    }
  }

  /// <summary>The users, as the server's user list shows them.</summary>
  public int Count => users.Count;

  public ValueTask<ZoneTreeSqlServerUser> FindAsync(string name, CancellationToken cancellationToken) =>
      ValueTask.FromResult(name != null && users.TryGetValue(name, out var user) ? user : null);

  public IReadOnlyList<ZoneTreeSqlServerUser> ListUsers() => [.. users.Values];

  /// <summary>Adds or replaces a user; the server keeps at least one administrator.</summary>
  public void SetUser(ZoneTreeSqlServerUser user)
  {
    lock (writes)
    {
      if (!user.IsAdmin && users.TryGetValue(user.Name, out var existing) && existing.IsAdmin && !OtherAdministrator(user.Name))
        throw LastAdministrator();
      using var session = OpenSession();
      session.Execute(s =>
      {
        s.Execute("DELETE FROM users WHERE name = ?1", user.Name);
        s.Execute("DELETE FROM roles WHERE user_name = ?1", user.Name);
        // A certificate-only user's credential is NULL.
        var password = !user.IsCertificateOnly;
        s.Execute("INSERT INTO users VALUES (?1, ?2, ?3, ?4, ?5, ?6)", user.Name, password ? user.Salt.ToArray() : null,
            password ? user.Iterations : null, password ? user.StoredKey.ToArray() : null, password ? user.ServerKey.ToArray() : null, user.IsAdmin);
        foreach (var (name, role) in user.Roles)
          s.Execute("INSERT INTO roles VALUES (?1, ?2, ?3)", user.Name, name, RoleName(role));
      });
      users[user.Name] = user;
    }
  }

  /// <summary>Removes a user; false when there is none. The server keeps at least one administrator.</summary>
  public bool RemoveUser(string name)
  {
    lock (writes)
    {
      if (!users.TryGetValue(name, out var existing))
        return false;
      if (existing.IsAdmin && !OtherAdministrator(name))
        throw LastAdministrator();
      using var session = OpenSession();
      session.Execute(s =>
      {
        s.Execute("DELETE FROM users WHERE name = ?1", name);
        s.Execute("DELETE FROM roles WHERE user_name = ?1", name);
      });
      users.TryRemove(name, out _);
      return true;
    }
  }

  /// <summary>Removes every role on a database, which was dropped: a new database of the name grants nothing.</summary>
  public void RemoveRolesOn(string databaseName)
  {
    lock (writes)
    {
      var affected = users.Values.Where(u => u.Roles.ContainsKey(databaseName)).ToList();
      if (affected.Count == 0)
        return;
      using var session = OpenSession();
      session.Execute(s =>
      {
        foreach (var user in affected)
        {
          foreach (var database in user.Roles.Keys.Where(d => string.Equals(d, databaseName, StringComparison.OrdinalIgnoreCase)))
            s.Execute("DELETE FROM roles WHERE user_name = ?1 AND database_name = ?2", user.Name, database);
        }
      });
      foreach (var user in affected)
      {
        var roles = user.Roles.Where(r => !string.Equals(r.Key, databaseName, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(r => r.Key, r => r.Value, StringComparer.OrdinalIgnoreCase);
        users[user.Name] = user.WithRoles(roles, user.IsAdmin);
      }
    }
  }

  bool OtherAdministrator(string name) => users.Values.Any(u => u.IsAdmin && u.Name != name);

  static ZoneTreeSqlException LastAdministrator() =>
      new(ZoneTreeSqlErrorCode.Error, "The server keeps at least one administrator: make another one first.");

  static string RoleName(ZoneTreeSqlRole role) => role switch
  {
    ZoneTreeSqlRole.Read => "read",
    ZoneTreeSqlRole.Write => "write",
    ZoneTreeSqlRole.Owner => "owner",
    _ => throw new ArgumentOutOfRangeException(nameof(role), role, "A stored role is read, write or owner."),
  };

  static ZoneTreeSqlRole ParseRole(string role) => role switch
  {
    "read" => ZoneTreeSqlRole.Read,
    "write" => ZoneTreeSqlRole.Write,
    "owner" => ZoneTreeSqlRole.Owner,
    _ => throw new InvalidDataException($"The _system database has a role '{role}' this ztsqld does not know."),
  };

  public void Dispose() => database.Dispose();
}
