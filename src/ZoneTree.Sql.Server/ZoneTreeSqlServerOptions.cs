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
}
