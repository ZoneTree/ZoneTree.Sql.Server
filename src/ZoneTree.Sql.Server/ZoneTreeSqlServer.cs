using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Reflection;
using PureGate.Socket.Handling;
using PureGate.Socket.Protocol;
using PureGate.Socket.Security;
using PureGate.Socket.Transport;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server;

/// <summary>
/// Serves ZoneTree.Sql databases to other processes over TCP or Unix sockets, through PureGate.Socket. Each
/// connection carries any number of sessions; each session is a <see cref="ZoneTreeSqlSession"/> of a database
/// the server serves.
/// </summary>
public sealed class ZoneTreeSqlServer : IAsyncDisposable
{
  /// <summary>
  /// The name of the server's meter (System.Diagnostics.Metrics): execute durations, statements, errors by code,
  /// rows sent, connections, sessions, open transactions and the oldest one's age. PureGate.Socket's meter,
  /// "PureGate.Socket", has the transport's.
  /// </summary>
  public const string MeterName = "ZoneTree.Sql.Server";

  readonly ServerCore core;
  readonly List<SocketListener> listeners;
  int disposed;

  ZoneTreeSqlServer(ServerCore core, List<SocketListener> listeners)
  {
    this.core = core;
    this.listeners = listeners;
  }

  internal ServerCore Core => core;

  /// <summary>The addresses the server listens on, with the ports the system chose for port 0.</summary>
  public IReadOnlyList<EndPoint> LocalEndPoints => listeners.Select(l => l.LocalEndPoint).ToList();

  /// <summary>The connections open now.</summary>
  public int ConnectionCount => core.Connections.Count;

  /// <summary>The sessions open now, over every connection.</summary>
  public int SessionCount => core.Sessions.Count;

  /// <summary>Starts a server: it listens on every endpoint of the options before this returns.</summary>
  public static async ValueTask<ZoneTreeSqlServer> StartAsync(ZoneTreeSqlServerOptions options, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(options);
    if (options.EndPoints.Count == 0 && options.ListenSockets.Count == 0)
      throw new ArgumentException("The server needs at least one endpoint or socket to listen on.", nameof(options));
    // A server whose host creates databases may start with none.
    if (options.Databases.IsEmpty && options.Administration == null)
      throw new ArgumentException("The server needs at least one database to serve.", nameof(options));
    ArgumentOutOfRangeException.ThrowIfNegative(options.LargeValueBytes, nameof(options.LargeValueBytes));
    foreach (var endpoint in options.EndPoints)
      CheckExposure(endpoint, options);
    foreach (var socket in options.ListenSockets)
      CheckExposure(socket.LocalEndPoint, options);
    var core = new ServerCore(options);
    var fabric = new SocketFabricOptions
    {
      NodeId = options.NodeId,
      Codec = SqlWireCodec.Instance,
      MaxConnections = options.MaxConnections,
      MaxConcurrentHandlers = Math.Max(1, options.MaxActiveSessionsPerConnection),
      // An execute request carries its parameters inline, up to this; a larger one is refused before it is sent.
      MaxDecompressedPayloadSizeBytes = WireProtocol.MaxMessageBytes,
      HandlerLanes = [new SocketHandlerLane(WireProtocol.ControlService, null, 16)],
      // A query may compute for minutes between two batches of its cursor, and a client may read slowly; the
      // session's own limits bound an idle cursor, and the heartbeat finds a dead connection.
      StreamIdleTimeout = Timeout.InfiniteTimeSpan,
      // Users authenticate in the handshake, so nothing but the handshake reaches the server before.
      Authenticator = options.Users != null ? new ScramServerAuthenticator(options.Users) : NoSocketAuthenticator.Shared,
    };
    // TLS on TCP endpoints; a Unix socket's permissions decide who connects, and its traffic stays on the machine.
    var tls = options.TlsCertificate == null ? fabric : WithTls(fabric, options.TlsCertificate);
    var handler = new ServerHandler(core);
    var listeners = new List<SocketListener>();
    try
    {
      foreach (var endpoint in options.EndPoints)
      {
        var listener = new SocketListener(endpoint is UnixDomainSocketEndPoint ? fabric : tls);
        listeners.Add(listener);
        await listener.StartAsync(endpoint, handler, cancellationToken).ConfigureAwait(false);
      }
      foreach (var socket in options.ListenSockets)
      {
        var listener = new SocketListener(socket.LocalEndPoint is UnixDomainSocketEndPoint ? fabric : tls);
        listeners.Add(listener);
        await listener.StartFromListenerAsync(socket, handler, cancellationToken).ConfigureAwait(false);
      }
    }
    catch
    {
      foreach (var listener in listeners)
        await listener.DisposeAsync().ConfigureAwait(false);
      throw;
    }
    return new ZoneTreeSqlServer(core, listeners);
  }

  /// <summary>Refuses an endpoint that would expose the server more than the options allow (secure by default).</summary>
  static void CheckExposure(EndPoint endpoint, ZoneTreeSqlServerOptions options)
  {
    var network = endpoint is IPEndPoint ip && !IPAddress.IsLoopback(ip.Address) || endpoint is DnsEndPoint;
    if (options.Users == null && !options.AllowUnauthenticatedNetworkAccess)
    {
      if (endpoint is DnsEndPoint)
        throw new ArgumentException("A server without users listens on an IP address or a Unix socket, not a host name.", nameof(options));
      if (network)
        throw new ArgumentException(
            $"The server has no users, so anyone who reaches {endpoint} would have full access. Set Users, listen on loopback or a Unix socket, or set AllowUnauthenticatedNetworkAccess.",
            nameof(options));
    }
    if (options.TlsCertificate == null && !options.AllowPlaintextNetworkAccess && network)
      throw new ArgumentException(
          $"The server would send statements and rows over {endpoint} unencrypted. Set TlsCertificate, listen on loopback or a Unix socket, or set AllowPlaintextNetworkAccess.",
          nameof(options));
  }

  static SocketFabricOptions WithTls(SocketFabricOptions fabric, X509Certificate2 certificate) => new()
  {
    NodeId = fabric.NodeId,
    Codec = fabric.Codec,
    MaxConnections = fabric.MaxConnections,
    MaxConcurrentHandlers = fabric.MaxConcurrentHandlers,
    MaxDecompressedPayloadSizeBytes = fabric.MaxDecompressedPayloadSizeBytes,
    HandlerLanes = fabric.HandlerLanes,
    StreamIdleTimeout = fabric.StreamIdleTimeout,
    Authenticator = fabric.Authenticator,
    StreamFilter = new TlsSocketStreamFilter(
        _ => throw new NotSupportedException("A server's TLS answers connections; it does not make them."),
        _ => new SslServerAuthenticationOptions
        {
          ServerCertificate = certificate,
          EnabledSslProtocols = SslProtocols.None,
          CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        }),
  };

  /// <summary>True once a drain started: the server opens no sessions.</summary>
  public bool IsDraining => core.IsDraining;

  /// <summary>Completes when a drain has finished, whether <see cref="DrainAsync"/> or an administrator started it.</summary>
  public Task Drained => core.Drained;

  /// <summary>
  /// Drains the server: it opens no more sessions; a session ends once nothing of it runs and it holds no
  /// transaction or cursor, and its next request learns that the server is shutting down. Sessions still busy
  /// after <paramref name="timeout"/> (null for <see cref="ZoneTreeSqlServerOptions.DrainTimeout"/>) are
  /// interrupted and roll back. Connections stay open until <see cref="DisposeAsync"/>; nothing new is served on
  /// them. Returns the sessions that were interrupted. A second call returns the first drain's result.
  /// </summary>
  public Task<int> DrainAsync(TimeSpan? timeout = null) => core.DrainAsync(timeout ?? core.Options.DrainTimeout);

  /// <summary>
  /// Stops listening and closes every connection; their sessions roll back what they had not committed. The
  /// databases stay open: the host owns them.
  /// </summary>
  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    core.Close();
    foreach (var listener in listeners)
      await listener.DisposeAsync().ConfigureAwait(false);
    core.Metrics.Dispose();
    foreach (var connection in core.Connections.Values)
    {
      await connection.Peer.DisposeAsync().ConfigureAwait(false);
      await connection.Peer.WaitForHandlersAsync().ConfigureAwait(false);
      await connection.CloseAsync().ConfigureAwait(false);
    }
    core.Connections.Clear();
  }
}

/// <summary>What every connection of a server shares.</summary>
sealed class ServerCore
{
  /// <summary>How often a drain looks for sessions that have finished.</summary>
  static readonly TimeSpan DrainPoll = TimeSpan.FromMilliseconds(20);

  readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
  readonly Lock drainSync = new();
  long nextSessionId;
  volatile bool draining;
  volatile bool closing;
  Task<int> drain;

  public ServerCore(ZoneTreeSqlServerOptions options)
  {
    Options = options;
    byRole = RolesOf(options);
    Admin = new ServerAdministration(this);
    Metrics = new ServerMetrics(this);
  }

  /// <summary>The server's metrics; nothing is measured until a listener subscribes.</summary>
  public ServerMetrics Metrics { get; }

  public ZoneTreeSqlServerOptions Options { get; }

  /// <summary>The administration operations.</summary>
  public ServerAdministration Admin { get; }

  public bool IsDraining => draining;

  public Task Drained => drained.Task;

  public ConcurrentDictionary<SocketPeer, ServerConnection> Connections { get; } = new();

  public ConcurrentDictionary<long, ServerSession> Sessions { get; } = new();

  public string ServerVersion { get; } =
      typeof(ZoneTreeSqlServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
      ?? typeof(ZoneTreeSqlServer).Assembly.GetName().Version?.ToString() ?? "unknown";

  public string EngineVersion { get; } =
      typeof(ZoneTreeSqlDatabase).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
      ?? typeof(ZoneTreeSqlDatabase).Assembly.GetName().Version?.ToString() ?? "unknown";

  public long NextSessionId() => Interlocked.Increment(ref nextSessionId);

  /// <summary>The database a session asks for: by name, or the default; null when there is none such.</summary>
  public ZoneTreeSqlDatabase FindDatabase(string name, out string databaseName)
  {
    var databases = Options.Databases;
    if (string.IsNullOrEmpty(name))
    {
      name = Options.DefaultDatabase;
      if (string.IsNullOrEmpty(name))
      {
        // The only database is the default; databases may come and go meanwhile.
        string onlyName = null;
        ZoneTreeSqlDatabase only = null;
        var count = 0;
        foreach (var (key, value) in databases)
        {
          onlyName = key;
          only = value;
          if (++count > 1)
            break;
        }
        databaseName = count == 1 ? onlyName : null;
        return count == 1 ? only : null;
      }
    }
    databaseName = name;
    return databases.TryGetValue(name, out var database) ? database : null;
  }

  /// <summary>
  /// Ends every session that matches, telling their clients why; returns how many. Each stays known to its
  /// connection until its client closes it.
  /// </summary>
  public async ValueTask<int> EndSessionsAsync(Func<ServerSession, bool> match, string reason)
  {
    var ended = 0;
    foreach (var (id, session) in Sessions)
    {
      if (match(session) && Sessions.TryRemove(id, out _))
      {
        ++ended;
        await session.EndAsync(reason).ConfigureAwait(false);
      }
    }
    return ended;
  }

  public Task<int> DrainAsync(TimeSpan timeout)
  {
    lock (drainSync)
      return drain ??= RunDrainAsync(timeout);
  }

  async Task<int> RunDrainAsync(TimeSpan timeout)
  {
    draining = true;
    // Sessions end as they become idle: an autocommit statement finishes, a transaction commits or rolls back, a
    // cursor is read to its end or closed. Polling keeps the sessions' own paths free of drain checks.
    var deadline = Environment.TickCount64 + (long)Math.Max(0, timeout.TotalMilliseconds);
    while (!closing)
    {
      foreach (var (id, session) in Sessions)
      {
        if (session.TryEndIfIdle(ServerSession.ShutdownReason))
          Sessions.TryRemove(id, out _);
      }
      if (Sessions.IsEmpty || Environment.TickCount64 >= deadline)
        break;
      await Task.Delay(DrainPoll).ConfigureAwait(false);
    }
    var interrupted = await EndSessionsAsync(static _ => true, ServerSession.ShutdownReason).ConfigureAwait(false);
    drained.TrySetResult();
    return interrupted;
  }

  /// <summary>The server is closing: a drain in progress stops waiting.</summary>
  public void Close() => closing = true;

  // The restrictions of each role, made once: sessions share them, and the session's SQL cannot change them.
  readonly ZoneTreeSqlRestrictions[] byRole;

  /// <summary>The restrictions of a session with full access: the caps only, or none.</summary>
  public ZoneTreeSqlRestrictions Unrestricted => byRole[0];

  public ZoneTreeSqlRestrictions RestrictionsOf(ZoneTreeSqlRole role, bool isAdmin) => byRole[isAdmin ? 0 : (int)role];

  /// <summary>By role, with full access (the caps only) at index 0.</summary>
  static ZoneTreeSqlRestrictions[] RolesOf(ZoneTreeSqlServerOptions options)
  {
    var memory = options.MaxQueryMemoryLimit;
    var threads = options.MaxDegreeOfParallelism;
    var roles = new ZoneTreeSqlRestrictions[4];
    roles[0] = memory > 0 || threads > 0
        ? new ZoneTreeSqlRestrictions { MaxQueryMemoryLimit = memory, MaxDegreeOfParallelism = threads }
        : null;
    roles[(int)ZoneTreeSqlRole.Read] = new ZoneTreeSqlRestrictions
    {
      ReadOnly = true,
      NoFileAccess = true,
      NoDatabaseSettings = true,
      MaxQueryMemoryLimit = memory,
      MaxDegreeOfParallelism = threads,
    };
    roles[(int)ZoneTreeSqlRole.Write] = new ZoneTreeSqlRestrictions
    {
      NoFileAccess = true,
      NoDatabaseSettings = true,
      MaxQueryMemoryLimit = memory,
      MaxDegreeOfParallelism = threads,
    };
    roles[(int)ZoneTreeSqlRole.Owner] = new ZoneTreeSqlRestrictions
    {
      NoFileAccess = true,
      MaxQueryMemoryLimit = memory,
      MaxDegreeOfParallelism = threads,
    };
    return roles;
  }

}

/// <summary>PureGate.Socket's callbacks, routed to the connection of each peer.</summary>
sealed class ServerHandler(ServerCore core) : ISocketPeerHandler
{
  public ValueTask OnConnectedAsync(SocketPeer peer, CancellationToken cancellationToken)
  {
    core.Connections[peer] = new ServerConnection(core, peer);
    return ValueTask.CompletedTask;
  }

  public ValueTask<SocketResponse> HandleRequestAsync(SocketPeer peer, SocketRequest request, CancellationToken cancellationToken)
  {
    if (!core.Connections.TryGetValue(peer, out var connection))
      return ValueTask.FromResult(SocketResponse.Failed(SocketProtocolError.ConnectionClosed, "The connection is closing."));
    return connection.HandleRequestAsync(request, cancellationToken);
  }

  public ValueTask<SocketStreamResponse> HandleStreamAsync(SocketPeer peer, SocketStreamRequest request, CancellationToken cancellationToken)
  {
    if (!core.Connections.TryGetValue(peer, out var connection))
      return ValueTask.FromResult(SocketStreamResponse.Failed(SocketProtocolError.ConnectionClosed, "The connection is closing."));
    return connection.HandleStreamAsync(request, cancellationToken);
  }

  // Requests still running see their tokens cancelled, which interrupts their statements; each session closes
  // once its running request has let go of it. (Waiting here for every handler would wait for this callback.)
  public ValueTask OnDisconnectedAsync(SocketPeer peer, Exception exception) =>
      core.Connections.TryRemove(peer, out var connection) ? connection.CloseAsync() : ValueTask.CompletedTask;
}
