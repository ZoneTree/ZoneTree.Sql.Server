using System.Collections.Concurrent;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server;

/// <summary>What a user may do in a database.</summary>
public enum ZoneTreeSqlRole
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

/// <summary>
/// A user a server accepts: a SCRAM-SHA-256 credential (never the password), or none for a user who logs in with
/// a client certificate alone; and a role per database. Immutable: a change is a new user.
/// </summary>
public sealed class ZoneTreeSqlServerUser
{
  /// <summary>The database name that gives a role in every database.</summary>
  public const string EveryDatabase = "*";

  internal ZoneTreeSqlServerUser(string name, ScramCredential credential, bool isAdmin, IReadOnlyDictionary<string, ZoneTreeSqlRole> roles)
  {
    Name = name;
    Credential = credential;
    IsAdmin = isAdmin;
    Roles = roles;
  }

  /// <summary>The user's name, as the client gives it.</summary>
  public string Name { get; }

  /// <summary>An administrator administers the server and owns every database.</summary>
  public bool IsAdmin { get; }

  /// <summary>The user's role per database; <see cref="EveryDatabase"/> applies to every database.</summary>
  public IReadOnlyDictionary<string, ZoneTreeSqlRole> Roles { get; }

  /// <summary>The user's SCRAM-SHA-256 credential; null for a certificate-only user.</summary>
  internal ScramCredential Credential { get; }

  /// <summary>
  /// True for a user without a password, who logs in with a client certificate that names it, and only through a
  /// TLS endpoint whose <see cref="ZoneTreeSqlServerOptions.TlsClientCertificateMode"/> is
  /// <see cref="ZoneTreeSqlClientCertificateMode.VerifyFull"/>. The credential's members are empty then.
  /// </summary>
  public bool IsCertificateOnly => Credential == null;

  /// <summary>The salt of the user's credential.</summary>
  public ReadOnlyMemory<byte> Salt => Credential?.Salt;

  /// <summary>The PBKDF2 iterations of the user's credential.</summary>
  public int Iterations => Credential?.Iterations ?? 0;

  /// <summary>The credential's StoredKey (RFC 5802): it checks a proof but cannot make one.</summary>
  public ReadOnlyMemory<byte> StoredKey => Credential?.StoredKey;

  /// <summary>The credential's ServerKey (RFC 5802): it proves the server to the client.</summary>
  public ReadOnlyMemory<byte> ServerKey => Credential?.ServerKey;

  /// <summary>A user with a password, which is derived into a credential at once and not kept.</summary>
  public static ZoneTreeSqlServerUser Create(string name, string password, IReadOnlyDictionary<string, ZoneTreeSqlRole> roles, bool isAdmin = false, int iterations = Scram.DefaultIterations)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    ArgumentException.ThrowIfNullOrEmpty(password);
    ArgumentOutOfRangeException.ThrowIfLessThan(iterations, Scram.DefaultIterations);
    return new ZoneTreeSqlServerUser(name, Scram.Derive(password, Scram.NewSalt(), iterations), isAdmin, Copy(roles));
  }

  /// <summary>A user from a stored credential, such as a user database keeps.</summary>
  public static ZoneTreeSqlServerUser FromCredential(string name, ReadOnlySpan<byte> salt, int iterations, ReadOnlySpan<byte> storedKey, ReadOnlySpan<byte> serverKey,
      IReadOnlyDictionary<string, ZoneTreeSqlRole> roles, bool isAdmin = false)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    if (storedKey.Length != 32 || serverKey.Length != 32)
      throw new ArgumentException("SCRAM-SHA-256 keys are 32 bytes.");
    return new ZoneTreeSqlServerUser(name, new ScramCredential(salt.ToArray(), iterations, storedKey.ToArray(), serverKey.ToArray()), isAdmin, Copy(roles));
  }

  /// <summary>
  /// A user without a password, who logs in with a client certificate alone, as PostgreSQL's <c>cert</c> method:
  /// the certificate must name the user (<see cref="ZoneTreeSqlClientCertificateMode.VerifyFull"/>). Elsewhere, as
  /// on a Unix socket or a server that does not bind users to certificates, its login fails like a wrong password.
  /// </summary>
  public static ZoneTreeSqlServerUser CreateForCertificate(string name, IReadOnlyDictionary<string, ZoneTreeSqlRole> roles, bool isAdmin = false)
  {
    ArgumentException.ThrowIfNullOrEmpty(name);
    return new ZoneTreeSqlServerUser(name, null, isAdmin, Copy(roles));
  }

  /// <summary>The same user, with its credential or none, and other roles.</summary>
  public ZoneTreeSqlServerUser WithRoles(IReadOnlyDictionary<string, ZoneTreeSqlRole> roles, bool isAdmin) =>
      new(Name, Credential, isAdmin, Copy(roles));

  /// <summary>The user's role in a database: an administrator owns every one.</summary>
  public ZoneTreeSqlRole RoleIn(string database)
  {
    if (IsAdmin)
      return ZoneTreeSqlRole.Owner;
    if (database != null && Roles.TryGetValue(database, out var role))
      return role;
    return Roles.TryGetValue(EveryDatabase, out var every) ? every : ZoneTreeSqlRole.None;
  }

  static Dictionary<string, ZoneTreeSqlRole> Copy(IReadOnlyDictionary<string, ZoneTreeSqlRole> roles)
  {
    var copy = new Dictionary<string, ZoneTreeSqlRole>(StringComparer.OrdinalIgnoreCase);
    if (roles != null)
    {
      foreach (var (database, role) in roles)
        copy[database] = role;
    }
    return copy;
  }
}

/// <summary>Where a server finds its users.</summary>
public interface IZoneTreeSqlUserStore
{
  /// <summary>The user of a name, or null when there is none.</summary>
  ValueTask<ZoneTreeSqlServerUser> FindAsync(string name, CancellationToken cancellationToken);
}

/// <summary>Users in memory, for a host that knows its users.</summary>
public sealed class ZoneTreeSqlUserList : IZoneTreeSqlUserStore
{
  readonly ConcurrentDictionary<string, ZoneTreeSqlServerUser> users = new(StringComparer.Ordinal);

  /// <summary>Adds a user, or replaces the user of the same name.</summary>
  public void Set(ZoneTreeSqlServerUser user)
  {
    ArgumentNullException.ThrowIfNull(user);
    users[user.Name] = user;
  }

  /// <summary>Removes a user; existing connections of the user stay until they close.</summary>
  public bool Remove(string name) => users.TryRemove(name, out _);

  /// <inheritdoc/>
  public ValueTask<ZoneTreeSqlServerUser> FindAsync(string name, CancellationToken cancellationToken) =>
      ValueTask.FromResult(name != null && users.TryGetValue(name, out var user) ? user : null);
}
