using System.Net;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server;

/// <summary>How a <see cref="ZoneTreeSqlServer"/> listens and what it serves.</summary>
public sealed class ZoneTreeSqlServerOptions
{
  /// <summary>
  /// Where the server listens: an <see cref="IPEndPoint"/> for TCP (port 9663 by convention), or a
  /// <see cref="System.Net.Sockets.UnixDomainSocketEndPoint"/> for a Unix socket. At least one.
  /// </summary>
  public IList<EndPoint> EndPoints { get; } = new List<EndPoint>();

  /// <summary>
  /// The databases the server serves, by name, compared case-insensitively. The server uses them as they are and
  /// does not dispose them: the host opened them, with its own functions and collations.
  /// </summary>
  public IDictionary<string, ZoneTreeSqlDatabase> Databases { get; } =
      new Dictionary<string, ZoneTreeSqlDatabase>(StringComparer.OrdinalIgnoreCase);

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
  /// Lets a server without <see cref="Users"/> listen on a network address other than loopback. Off by default:
  /// anyone who reaches such an address would have full access.
  /// </summary>
  public bool AllowUnauthenticatedNetworkAccess { get; set; }

  /// <summary>
  /// The certificate of TLS on the server's TCP endpoints; null for none. Unix sockets carry no TLS: the socket's
  /// file permissions decide who connects, and the traffic stays on the machine.
  /// </summary>
  public System.Security.Cryptography.X509Certificates.X509Certificate2 TlsCertificate { get; set; }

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
