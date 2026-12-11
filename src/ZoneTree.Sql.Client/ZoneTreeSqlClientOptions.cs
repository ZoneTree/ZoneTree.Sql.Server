using System.Security.Cryptography.X509Certificates;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Client;

/// <summary>Where a <see cref="ZoneTreeSqlClient"/> connects, and the defaults of its sessions.</summary>
public sealed class ZoneTreeSqlClientOptions
{
  /// <summary>The server's host name or address, for TCP. Ignored when <see cref="UnixSocket"/> is set.</summary>
  public string Host { get; set; } = "localhost";

  /// <summary>The server's TCP port; 9663 by default.</summary>
  public int Port { get; set; } = WireProtocol.DefaultPort;

  /// <summary>The path of the server's Unix socket, for a server on this machine; when set, TCP is not used.</summary>
  public string UnixSocket { get; set; }

  /// <summary>The database a session opens; null for the server's default database.</summary>
  public string Database { get; set; }

  /// <summary>The user the connection authenticates as.</summary>
  public string User { get; set; }

  /// <summary>
  /// The user's password. With one, the connection authenticates with SCRAM-SHA-256: the password never travels,
  /// and the client refuses a server that cannot prove it holds the user's credential. Without one, a
  /// certificate-only user logs in with <see cref="TlsClientCertificate"/> alone.
  /// </summary>
  public string Password { get; set; }

  /// <summary>Whether and how the connection uses TLS; <see cref="ZoneTreeSqlTlsMode.Auto"/> by default.</summary>
  public ZoneTreeSqlTlsMode Tls { get; set; } = ZoneTreeSqlTlsMode.Auto;

  /// <summary>
  /// A root certificate the client trusts for the server's certificate, besides the system's, as a private
  /// certificate authority's or a self-signed server's.
  /// </summary>
  public X509Certificate2 TlsRootCertificate { get; set; }

  /// <summary>
  /// The client's certificate, with its private key, for a server that requires one (mutual TLS). It goes with
  /// TLS only: <see cref="ZoneTreeSqlTlsMode.Auto"/> then uses TLS on loopback too, and a Unix socket carries no
  /// certificate. A server that binds users to certificates checks that it names <see cref="User"/>.
  /// </summary>
  public X509Certificate2 TlsClientCertificate { get; set; }

  /// <summary>The seconds each step of a command's work may take on the server, for ADO.NET commands; 0 for no limit.</summary>
  public int CommandTimeout { get; set; } = 30;

  /// <summary>A name the server shows for the connection's sessions.</summary>
  public string ApplicationName { get; set; }

  /// <summary>Sessions open read-only, as <see cref="ZoneTreeSqlSession.ReadOnly"/>.</summary>
  public bool ReadOnly { get; set; }

  /// <summary>The bytes of rows a statement's response carries at most; 0 leaves it to the server.</summary>
  public int FetchBytes { get; set; }

  /// <summary>How long connecting may take.</summary>
  public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);

  /// <summary>
  /// Reads a connection string, as <see cref="ZoneTreeSqlClientConnectionStringBuilder"/> lists its keys:
  /// <c>Server</c> (or <c>Host</c>, <c>Data Source</c>), <c>Port</c>, <c>Unix Socket</c>, <c>Database</c>,
  /// <c>User</c>, <c>Password</c>, <c>Tls</c>, <c>Tls Root Certificate</c>, <c>Tls Client Certificate</c>,
  /// <c>Tls Client Key</c>, <c>Tls Client Certificate Password</c>, <c>Command Timeout</c>, <c>Application Name</c>,
  /// <c>Read Only</c>, <c>Fetch Size</c> (bytes) and <c>Connect Timeout</c> (seconds); <c>Pooling</c> and <c>Max Sessions</c> are the ADO.NET pool's, and ignored here. A server of the
  /// form <c>host:port</c> sets the port too; a server that starts with <c>/</c> is a Unix socket path. An unknown
  /// key throws <see cref="ArgumentException"/>.
  /// </summary>
  public static ZoneTreeSqlClientOptions Parse(string connectionString) =>
      new ZoneTreeSqlClientConnectionStringBuilder(connectionString).ToOptions();
}

/// <summary>Whether a connection uses TLS, and what it checks of the server's certificate.</summary>
public enum ZoneTreeSqlTlsMode
{
  /// <summary>
  /// No TLS on loopback and Unix sockets; <see cref="VerifyFull"/> on every other address, as a server requires TLS
  /// there unless it allows plaintext, and on loopback too when the client has a certificate.
  /// </summary>
  Auto,

  /// <summary>No TLS.</summary>
  Disable,

  /// <summary>TLS, without checking the server's certificate: encryption only.</summary>
  Require,

  /// <summary>TLS, with a certificate a trusted authority signed, for any name.</summary>
  VerifyCA,

  /// <summary>TLS, with a certificate a trusted authority signed for the host the client connects to.</summary>
  VerifyFull,
}
