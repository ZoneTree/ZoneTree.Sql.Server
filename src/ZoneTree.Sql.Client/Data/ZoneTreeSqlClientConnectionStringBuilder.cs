using System.Security.Cryptography.X509Certificates;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Client;

/// <summary>
/// Connection string keys: Server (also Host, Data Source), Port, Unix Socket, Database (also Initial Catalog),
/// User (also User Id, Username), Password (also Pwd), Command Timeout, Application Name, Read Only, Fetch Size, Connect Timeout (also Timeout), Pooling
/// and Max Sessions. Keys match without regard to case and spaces; an unknown key or a value of the wrong type
/// throws <see cref="ArgumentException"/>. The builder writes each key under its canonical name.
/// </summary>
public sealed class ZoneTreeSqlClientConnectionStringBuilder : DbConnectionStringBuilder
{
  enum Kind
  {
    Text,
    Integer,
    Flag,
  }

  // Keys by their name without spaces, in lower case: the canonical name and the value's kind.
  static readonly Dictionary<string, (string Name, Kind Kind)> KnownKeys = new(StringComparer.Ordinal)
  {
    ["server"] = ("Server", Kind.Text),
    ["host"] = ("Server", Kind.Text),
    ["datasource"] = ("Server", Kind.Text),
    ["port"] = ("Port", Kind.Integer),
    ["unixsocket"] = ("Unix Socket", Kind.Text),
    ["database"] = ("Database", Kind.Text),
    ["initialcatalog"] = ("Database", Kind.Text),
    ["user"] = ("User", Kind.Text),
    ["userid"] = ("User", Kind.Text),
    ["username"] = ("User", Kind.Text),
    ["password"] = ("Password", Kind.Text),
    ["pwd"] = ("Password", Kind.Text),
    ["commandtimeout"] = ("Command Timeout", Kind.Integer),
    ["tls"] = ("Tls", Kind.Text),
    ["sslmode"] = ("Tls", Kind.Text),
    ["tlsrootcertificate"] = ("Tls Root Certificate", Kind.Text),
    ["applicationname"] = ("Application Name", Kind.Text),
    ["readonly"] = ("Read Only", Kind.Flag),
    ["fetchsize"] = ("Fetch Size", Kind.Integer),
    ["connecttimeout"] = ("Connect Timeout", Kind.Integer),
    ["timeout"] = ("Connect Timeout", Kind.Integer),
    ["pooling"] = ("Pooling", Kind.Flag),
    ["maxsessions"] = ("Max Sessions", Kind.Integer),
  };

  /// <summary>Creates a builder with an empty connection string.</summary>
  public ZoneTreeSqlClientConnectionStringBuilder()
  {
  }

  /// <summary>Creates a builder from a connection string.</summary>
  public ZoneTreeSqlClientConnectionStringBuilder(string connectionString)
  {
    ConnectionString = connectionString ?? string.Empty;
  }

  static (string Name, Kind Kind) Key(string keyword)
  {
    ArgumentNullException.ThrowIfNull(keyword);
    if (KnownKeys.TryGetValue(keyword.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant(), out var key))
      return key;
    throw new ArgumentException($"Unknown connection string key '{keyword}'.", nameof(keyword));
  }

  /// <summary>
  /// A key's value, by any of its names: a string, an int or a bool as the key takes. Setting null removes the
  /// key; setting text converts it, and text that does not convert throws <see cref="ArgumentException"/>.
  /// </summary>
  [AllowNull]
  public override object this[string keyword]
  {
    get => base[Key(keyword).Name];
    set
    {
      var (name, kind) = Key(keyword);
      if (value == null)
      {
        base.Remove(name);
        return;
      }
      try
      {
        // The base class keeps values as text: an int or a bool is checked here, and kept in its invariant form.
        base[name] = kind switch
        {
          Kind.Integer => Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
          Kind.Flag => Convert.ToBoolean(value, CultureInfo.InvariantCulture) ? "True" : "False",
          _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };
      }
      catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
      {
        throw new ArgumentException($"The connection string key '{name}' takes {(kind == Kind.Flag ? "true or false" : "an integer")}, not '{value}'.", nameof(keyword), e);
      }
    }
  }

  /// <summary>True when the builder has the key, by any of its names.</summary>
  public override bool ContainsKey(string keyword) => KnownKeys.ContainsKey(Normalize(keyword)) && base.ContainsKey(Key(keyword).Name);

  /// <summary>Removes a key, by any of its names; false when the builder does not have it.</summary>
  public override bool Remove(string keyword) => KnownKeys.ContainsKey(Normalize(keyword)) && base.Remove(Key(keyword).Name);

  /// <summary>A key's value, by any of its names; false when the builder does not have it.</summary>
  public override bool TryGetValue(string keyword, [NotNullWhen(true)] out object value)
  {
    if (KnownKeys.ContainsKey(Normalize(keyword)))
      return base.TryGetValue(Key(keyword).Name, out value);
    value = null;
    return false;
  }

  static string Normalize(string keyword) =>
      (keyword ?? throw new ArgumentNullException(nameof(keyword))).Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

  string Get(string name) => base.TryGetValue(name, out var value) ? (string)value : null;

  int Get(string name, int otherwise) => Get(name) is { } value ? int.Parse(value, CultureInfo.InvariantCulture) : otherwise;

  bool Get(string name, bool otherwise) => Get(name) is { } value ? bool.Parse(value) : otherwise;

  /// <summary>
  /// Server: the server's host name or address, <c>localhost</c> by default. <c>host:port</c> sets the port too,
  /// unless <see cref="Port"/> is set; a path that starts with <c>/</c> is a Unix socket.
  /// </summary>
  public string Server
  {
    get => Get("Server");
    set => this["Server"] = value;
  }

  /// <summary>Port: the server's TCP port, 9663 by default.</summary>
  public int Port
  {
    get => Get("Port", WireProtocol.DefaultPort);
    set => this["Port"] = value;
  }

  /// <summary>Unix Socket: the path of the server's Unix socket, for a server on this machine; TCP is not used then.</summary>
  public string UnixSocket
  {
    get => Get("Unix Socket");
    set => this["Unix Socket"] = value;
  }

  /// <summary>Database: the database sessions open; unset, the server's default database.</summary>
  public string Database
  {
    get => Get("Database");
    set => this["Database"] = value;
  }

  /// <summary>User: the user the connection authenticates as.</summary>
  public string User
  {
    get => Get("User");
    set => this["User"] = value;
  }

  /// <summary>Password: the user's password, for SCRAM-SHA-256; it never travels.</summary>
  public string Password
  {
    get => Get("Password");
    set => this["Password"] = value;
  }

  /// <summary>Command Timeout: the seconds each step of a command's work may take; 30 by default, 0 for no limit.</summary>
  public int CommandTimeout
  {
    get => Get("Command Timeout", 30);
    set => this["Command Timeout"] = value;
  }

  /// <summary>Tls: Auto (the default), Disable, Require, VerifyCA or VerifyFull (<see cref="ZoneTreeSqlTlsMode"/>).</summary>
  public string Tls
  {
    get => Get("Tls");
    set => this["Tls"] = value;
  }

  /// <summary>Tls Root Certificate: the path of a certificate file (PEM or DER) the client trusts as a root, besides the system's.</summary>
  public string TlsRootCertificate
  {
    get => Get("Tls Root Certificate");
    set => this["Tls Root Certificate"] = value;
  }

  /// <summary>Application Name: a name the server shows for the connection's sessions.</summary>
  public string ApplicationName
  {
    get => Get("Application Name");
    set => this["Application Name"] = value;
  }

  /// <summary>Read Only: sessions open read-only, as <see cref="ZoneTreeSqlSession.ReadOnly"/>. False by default.</summary>
  public bool ReadOnly
  {
    get => Get("Read Only", false);
    set => this["Read Only"] = value;
  }

  /// <summary>Fetch Size: the bytes of rows a statement's response carries at most; 0, the default, leaves it to the server.</summary>
  public int FetchSize
  {
    get => Get("Fetch Size", 0);
    set => this["Fetch Size"] = value;
  }

  /// <summary>
  /// Connect Timeout: seconds connecting may take, 15 by default; also how long an open waits for a pooled
  /// session when <see cref="MaxSessions"/> are in use.
  /// </summary>
  public int ConnectTimeout
  {
    get => Get("Connect Timeout", 15);
    set => this["Connect Timeout"] = value;
  }

  /// <summary>
  /// Pooling: a closed connection's session goes back to a pool for the next open with the same connection
  /// string, which resets it on the server with its next request. True by default; false closes the session.
  /// </summary>
  public bool Pooling
  {
    get => Get("Pooling", true);
    set => this["Pooling"] = value;
  }

  /// <summary>
  /// Max Sessions: the sessions the pool of a connection string holds at most, in use and idle, 100 by default.
  /// An open past them waits for a session to come back, up to <see cref="ConnectTimeout"/>.
  /// </summary>
  public int MaxSessions
  {
    get => Get("Max Sessions", 100);
    set => this["Max Sessions"] = value;
  }

  /// <summary>The options of a <see cref="ZoneTreeSqlClient"/> these keys describe; Pooling and Max Sessions are the pool's.</summary>
  public ZoneTreeSqlClientOptions ToOptions()
  {
    var options = new ZoneTreeSqlClientOptions
    {
      Database = Database,
      User = User,
      Password = Password,
      CommandTimeout = CommandTimeout,
      Tls = string.IsNullOrEmpty(Tls) ? ZoneTreeSqlTlsMode.Auto : Enum.Parse<ZoneTreeSqlTlsMode>(Tls.Replace("-", string.Empty, StringComparison.Ordinal), ignoreCase: true),
      TlsRootCertificate = string.IsNullOrEmpty(TlsRootCertificate) ? null : X509CertificateLoader.LoadCertificateFromFile(TlsRootCertificate),
      ApplicationName = ApplicationName,
      ReadOnly = ReadOnly,
      FetchBytes = FetchSize,
      ConnectTimeout = TimeSpan.FromSeconds(ConnectTimeout),
    };
    SetServer(options, Server);
    if (base.ContainsKey("Port"))
      options.Port = Port;
    if (UnixSocket is { Length: > 0 } socket)
      options.UnixSocket = socket;
    return options;
  }

  static void SetServer(ZoneTreeSqlClientOptions options, string value)
  {
    if (string.IsNullOrEmpty(value))
      return;
    if (value[0] == '/')
    {
      options.UnixSocket = value;
      return;
    }
    var colon = value.LastIndexOf(':');
    if (colon > 0 && value.IndexOf(']', StringComparison.Ordinal) < colon && int.TryParse(value.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port))
    {
      options.Host = value[..colon].Trim('[', ']');
      options.Port = port;
    }
    else
      options.Host = value.Trim('[', ']');
  }
}
