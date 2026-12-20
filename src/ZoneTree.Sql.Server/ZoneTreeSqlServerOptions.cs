using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server;

/// <summary>How a <see cref="ZoneTreeSqlServer"/> listens and what it serves.</summary>
public sealed class ZoneTreeSqlServerOptions
{
  /// <summary>
  /// Where the server listens: an <see cref="IPEndPoint"/> for TCP (port 9663 by convention), or a
  /// <see cref="UnixDomainSocketEndPoint"/> for a Unix socket. At least one, here or in <see cref="ListenSockets"/>.
  /// </summary>
  public IList<EndPoint> EndPoints { get; } = new List<EndPoint>();

  /// <summary>
  /// TCP or Unix stream sockets that are listening already, such as a service manager hands a process (systemd's
  /// socket activation). The server accepts on them as on <see cref="EndPoints"/>, with TLS on TCP ones, and owns
  /// them once it started.
  /// </summary>
  public IList<Socket> ListenSockets { get; } = new List<Socket>();

  /// <summary>
  /// The databases the server serves, by name, compared case-insensitively. The server uses them as they are and
  /// does not dispose them: the host opened them, with its own functions and collations. The host may add and
  /// remove databases while the server runs; a session open on a removed one stays open until it closes (the
  /// administration's drop closes them first).
  /// </summary>
  public ConcurrentDictionary<string, ZoneTreeSqlDatabase> Databases { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>
  /// The names of the databases that are offline as the server starts, which the host has not opened: the server
  /// lists them as offline and opens no session on them until an administrator sets them online. Read once, at the
  /// start; the server then keeps the list itself.
  /// </summary>
  public ISet<string> OfflineDatabases { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

  /// <summary>
  /// What the host does for the administration operations that change databases and users; null when it
  /// manages neither, and those operations fail. Sessions, kill and drain need none: they are the server's own.
  /// </summary>
  public IZoneTreeSqlServerAdministration Administration { get; set; }

  /// <summary>
  /// How long a drain lets running statements and open transactions finish before it rolls back the rest, when
  /// the drain does not say; 30 seconds by default.
  /// </summary>
  public TimeSpan DrainTimeout { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>
  /// The database of a session that names none. When null and the server serves one database, that one.
  /// </summary>
  public string DefaultDatabase { get; set; }

  /// <summary>
  /// The users the server accepts, who authenticate with SCRAM-SHA-256 and get the roles of their user in each
  /// database. Null accepts every connection without authentication, with full access: only for a server that
  /// listens on loopback or on a Unix socket whose permissions decide who connects (see
  /// <see cref="AllowUnauthenticatedNetworkAccess"/>).
  /// </summary>
  public IZoneTreeSqlUserStore Users { get; set; }

  /// <summary>
  /// Peer logins on Unix sockets, as PostgreSQL's <c>peer</c> method (Linux or macOS, with <see cref="Users"/>): the kernel
  /// tells the server which operating system user runs the client, and a connection logs in only as the user of
  /// that name. A client without a password logs in by that alone; one with a password gives it too. Off by
  /// default; TCP endpoints are not affected.
  /// </summary>
  public bool UnixPeerLogins { get; set; }

  /// <summary>
  /// Lets a server without <see cref="Users"/> listen on a network address other than loopback. Off by default:
  /// anyone who reaches such an address would have full access.
  /// </summary>
  public bool AllowUnauthenticatedNetworkAccess { get; set; }

  /// <summary>
  /// The certificate of TLS on the server's TCP endpoints; null for none. Unix sockets carry no TLS: the socket's
  /// file permissions decide who connects, and the traffic stays on the machine.
  /// </summary>
  public X509Certificate2 TlsCertificate { get; set; }

  /// <summary>
  /// Whether TLS endpoints require a client certificate, and what it must name (mutual TLS);
  /// <see cref="ZoneTreeSqlClientCertificateMode.None"/> by default. It needs <see cref="TlsCertificate"/>, and
  /// <see cref="ZoneTreeSqlClientCertificateMode.VerifyFull"/> needs <see cref="Users"/>; either needs
  /// <see cref="TlsClientCertificateRoots"/>. A client without a certificate the roots trust fails in the TLS
  /// handshake, before anything else reaches the server. Unix sockets carry no TLS, so they ask for no certificate.
  /// </summary>
  public ZoneTreeSqlClientCertificateMode TlsClientCertificateMode { get; set; }

  /// <summary>
  /// The certificate authorities whose client certificates the server trusts, as its only trust anchors: a
  /// private authority's root, or several while one replaces another. Required with a client certificate mode:
  /// the system's store is not trusted for clients, as its public authorities sign names for whoever holds a
  /// domain. Read when the server starts; revocation is not checked (remove the user, or replace the authority).
  /// </summary>
  public X509Certificate2Collection TlsClientCertificateRoots { get; } = new();

  /// <summary>
  /// Lets the server listen without TLS on a network address other than loopback. Off by default: passwords never
  /// travel (SCRAM), but statements and rows would.
  /// </summary>
  public bool AllowPlaintextNetworkAccess { get; set; }

  /// <summary>
  /// The most memory a session's statement may hold before it spills (<see cref="ZoneTreeSqlSession.QueryMemoryLimit"/>),
  /// which a session cannot raise; 0 for no cap.
  /// </summary>
  public long MaxQueryMemoryLimit { get; set; }

  /// <summary>The most threads one session's query may use (<see cref="ZoneTreeSqlSession.MaxDegreeOfParallelism"/>); 0 for no cap.</summary>
  public int MaxDegreeOfParallelism { get; set; }

  /// <summary>
  /// A request that runs at least this long is reported to <see cref="SlowStatementLog"/>; zero, the default,
  /// reports none.
  /// </summary>
  public TimeSpan SlowStatementThreshold { get; set; }

  /// <summary>Receives slow statements; called on the request's thread after its response is ready.</summary>
  public Action<ZoneTreeSqlSlowStatement> SlowStatementLog { get; set; }

  /// <summary>The server's node id in PureGate.Socket's handshake.</summary>
  public string NodeId { get; set; } = "zonetree-sql-server";

  /// <summary>The connections the server holds at once; more are refused.</summary>
  public int MaxConnections { get; set; } = int.MaxValue;

  /// <summary>
  /// The requests of one connection that run at once: its sessions running statements. More wait in
  /// PureGate.Socket's queue, whose credits hold the client back.
  /// </summary>
  public int MaxActiveSessionsPerConnection { get; set; } = 256;

  /// <summary>The sessions one connection may hold open.</summary>
  public int MaxSessionsPerConnection { get; set; } = 4096;

  /// <summary>
  /// The bytes of rows a statement's response carries at most, when the request leaves it to the server. A
  /// query with more continues through a cursor stream.
  /// </summary>
  public int FirstBatchBytes { get; set; } = WireProtocol.DefaultFirstBatchBytes;

  /// <summary>The bytes of rows in each batch of a cursor stream, about.</summary>
  public int StreamBatchBytes { get; set; } = WireProtocol.DefaultStreamBatchBytes;

  /// <summary>
  /// The length in bytes past which a TEXT or BLOB value of a result is not sent with its row: the row carries a
  /// reference, and the client reads the value, or the part of it the application asks for, from the server while
  /// it stays on the row, as an embedded reader reads a value stored out of row. 1 MiB by default. Values up to it
  /// travel with their rows, and a response holds 128 MiB at most, so it must stay well below that. An atomic
  /// execution sends every value with its row, since its rows must be read inside its transaction.
  /// </summary>
  public int LargeValueBytes { get; set; } = WireProtocol.DefaultLargeValueBytes;
}

/// <summary>Whether a server's TLS endpoints require a client certificate, and what it must name.</summary>
public enum ZoneTreeSqlClientCertificateMode
{
  /// <summary>No client certificate is asked for.</summary>
  None,

  /// <summary>
  /// A client certificate that <see cref="ZoneTreeSqlServerOptions.TlsClientCertificateRoots"/> signed, unexpired,
  /// for client authentication; users log in as they would without it.
  /// </summary>
  VerifyCA,

  /// <summary>
  /// <see cref="VerifyCA"/>, and the certificate names the user the connection logs in as: one of its DNS subject
  /// alternative names is the user's name, or, when it has none, its subject's common name is, compared exactly.
  /// A user with a password then needs both; a certificate-only user
  /// (<see cref="ZoneTreeSqlServerUser.CreateForCertificate"/>) logs in with the certificate alone, and only here.
  /// </summary>
  VerifyFull,
}
