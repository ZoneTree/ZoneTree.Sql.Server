using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Reflection;
using PureGate.Socket.Handling;
using PureGate.Socket.Linux;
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
    CheckClientCertificates(options);
    if (options.UnixPeerLogins && options.Users == null)
      throw new ArgumentException("UnixPeerLogins log users in by their operating system user's name: set Users.", nameof(options));
    if (options.UnixPeerLogins && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      throw new PlatformNotSupportedException("UnixPeerLogins need Linux or macOS.");
    foreach (var endpoint in options.EndPoints)
      CheckExposure(endpoint, options);
    foreach (var socket in options.ListenSockets)
      CheckExposure(socket.LocalEndPoint, options);
    var core = new ServerCore(options);
    // Users authenticate in the handshake, so nothing but the handshake reaches the server before.
    var scram = options.Users != null ? new ScramServerAuthenticator(options.Users) : null;
    var fabric = Fabric(options, (ISocketAuthenticator)scram ?? NoSocketAuthenticator.Shared, NoSocketStreamFilter.Shared);
    // TLS on TCP endpoints; a Unix socket's permissions decide who connects, and its traffic stays on the machine.
    // Certificate-only users log in only where the TLS filter checks that the client's certificate names them.
    var tls = options.TlsCertificate == null
        ? fabric
        : Fabric(options,
            options.TlsClientCertificateMode == ZoneTreeSqlClientCertificateMode.VerifyFull ? scram.WithCertificateLogins() : fabric.Authenticator,
            TlsFilter(options));
    // Unix sockets: with peer logins, every connection logs in as its process's operating system user.
    var unix = options.UnixPeerLogins
        ? Fabric(options, scram.WithPeerLogins(), OperatingSystem.IsMacOS() ? MacOSPeerLogins.Instance : NoSocketStreamFilter.Shared)
        : fabric;
    var peers = options.UnixPeerLogins && OperatingSystem.IsLinux() ? PeerLogins : null;
    var handler = new ServerHandler(core);
    var listeners = new List<SocketListener>();
    try
    {
      foreach (var endpoint in options.EndPoints)
      {
        var listener = endpoint is UnixDomainSocketEndPoint ? new SocketListener(unix, peers) : new SocketListener(tls);
        listeners.Add(listener);
        await listener.StartAsync(endpoint, handler, cancellationToken).ConfigureAwait(false);
      }
      foreach (var socket in options.ListenSockets)
      {
        var listener = socket.LocalEndPoint is UnixDomainSocketEndPoint ? new SocketListener(unix, peers) : new SocketListener(tls);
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
    await core.ListeningAsync(listeners).ConfigureAwait(false);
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

  /// <summary>A Unix socket's client logs in only as the user named as its process's operating system user.</summary>
  static readonly UnixPeerAuthentication PeerLogins = new()
  {
    AuthorizePeerAsync = static (credentials, user, _) =>
        ValueTask.FromResult(UnixUsers.NameOf(credentials.UserId) is { } name && string.Equals(name, user, StringComparison.Ordinal)),
  };

  /// <summary>Refuses client certificate settings that could not hold (secure by default).</summary>
  static void CheckClientCertificates(ZoneTreeSqlServerOptions options)
  {
    var mode = options.TlsClientCertificateMode;
    if (mode is < ZoneTreeSqlClientCertificateMode.None or > ZoneTreeSqlClientCertificateMode.VerifyFull)
      throw new ArgumentOutOfRangeException(nameof(options), mode, "TlsClientCertificateMode is None, VerifyCA or VerifyFull.");
    if (mode == ZoneTreeSqlClientCertificateMode.None)
    {
      if (options.TlsClientCertificateRoots.Count > 0)
        throw new ArgumentException("TlsClientCertificateRoots are given, but TlsClientCertificateMode is None: the server would ask for no client certificate.", nameof(options));
      return;
    }
    if (options.TlsCertificate == null)
      throw new ArgumentException($"TlsClientCertificateMode {mode} needs TLS: set TlsCertificate.", nameof(options));
    // The system's store holds public authorities, which sign a certificate for whoever holds a domain name.
    if (options.TlsClientCertificateRoots.Count == 0)
      throw new ArgumentException(
          $"TlsClientCertificateMode {mode} needs TlsClientCertificateRoots: the authorities whose client certificates the server trusts.",
          nameof(options));
    if (mode == ZoneTreeSqlClientCertificateMode.VerifyFull && options.Users == null)
      throw new ArgumentException("TlsClientCertificateMode VerifyFull binds users to certificates: set Users.", nameof(options));
  }

  static SocketFabricOptions Fabric(ZoneTreeSqlServerOptions options, ISocketAuthenticator authenticator, ISocketStreamFilter filter) => new()
  {
    NodeId = options.NodeId,
    Codec = SqlWireCodec.Instance,
    OptimizeLocalRequests = true,
    MaxConnections = options.MaxConnections,
    MaxConcurrentHandlers = Math.Max(1, options.MaxActiveSessionsPerConnection),
    // An execute request carries its parameters inline, up to this; a larger one is refused before it is sent.
    MaxDecompressedPayloadSizeBytes = WireProtocol.MaxMessageBytes,
    HandlerLanes = [new SocketHandlerLane(WireProtocol.ControlService, null, 16)],
    // A query may compute for minutes between two batches of its cursor, and a client may read slowly; the
    // session's own limits bound an idle cursor, and the heartbeat finds a dead connection.
    StreamIdleTimeout = Timeout.InfiniteTimeSpan,
    Authenticator = authenticator,
    StreamFilter = filter,
  };

  /// <summary>
  /// The TLS of TCP endpoints: the server's certificate, and the client's when the options require one: trusted
  /// by the roots alone, for client authentication, unexpired. With VerifyFull, PureGate.Socket checks after the
  /// handshake's proof, before ready, that it names the user.
  /// </summary>
  static TlsSocketStreamFilter TlsFilter(ZoneTreeSqlServerOptions options)
  {
    var certificate = options.TlsCertificate;
    var mode = options.TlsClientCertificateMode;
    X509ChainPolicy roots = null;
    if (mode != ZoneTreeSqlClientCertificateMode.None)
    {
      roots = new X509ChainPolicy
      {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        RevocationMode = X509RevocationMode.NoCheck,
      };
      roots.CustomTrustStore.AddRange(options.TlsClientCertificateRoots);
      roots.ApplicationPolicy.Add(new Oid(ClientAuthentication));
    }
    return new TlsSocketStreamFilter(
        _ => throw new NotSupportedException("A server's TLS answers connections; it does not make them."),
        _ => new SslServerAuthenticationOptions
        {
          ServerCertificate = certificate,
          EnabledSslProtocols = SslProtocols.None,
          CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
          ClientCertificateRequired = mode != ZoneTreeSqlClientCertificateMode.None,
          // A connection's chain may add to the policy's stores: each gets a copy.
          CertificateChainPolicy = roots?.Clone(),
        })
    {
      RemoteNodeValidation = mode == ZoneTreeSqlClientCertificateMode.VerifyFull ? CertificateNamesUser : null,
    };
  }

  /// <summary>The extended key usage of a certificate for TLS client authentication.</summary>
  const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";

  /// <summary>
  /// True when a client's certificate names a user: one of its DNS subject alternative names is the user's name,
  /// or, when it has none, its subject's common name is. Compared exactly, as user names are: not as host names,
  /// which match without regard to case.
  /// </summary>
  internal static bool CertificateNamesUser(X509Certificate2 certificate, string user)
  {
    if (certificate == null || string.IsNullOrEmpty(user))
      return false;
    try
    {
      var hasDnsNames = false;
      foreach (var extension in certificate.Extensions)
      {
        if (extension.Oid?.Value != SubjectAlternativeName)
          continue;
        var names = extension as X509SubjectAlternativeNameExtension ?? new X509SubjectAlternativeNameExtension(extension.RawData, extension.Critical);
        foreach (var name in names.EnumerateDnsNames())
        {
          if (string.Equals(name, user, StringComparison.Ordinal))
            return true;
          hasDnsNames = true;
        }
      }
      if (hasDnsNames)
        return false;
      foreach (var name in certificate.SubjectName.EnumerateRelativeDistinguishedNames())
      {
        if (!name.HasMultipleElements && name.GetSingleElementType().Value == CommonName
            && string.Equals(name.GetSingleElementValue(), user, StringComparison.Ordinal))
        {
          return true;
        }
      }
      return false;
    }
    catch (CryptographicException)
    {
      return false;
    }
  }

  const string SubjectAlternativeName = "2.5.29.17";
  const string CommonName = "2.5.4.3";

  /// <summary>True once a drain started: the server opens no sessions.</summary>
  public bool IsDraining => core.IsDraining;

  /// <summary>Completes when a drain has finished, whether <see cref="DrainAsync"/> or an administrator started it.</summary>
  public Task Drained => core.Drained;

  /// <summary>
  /// Drains the server: its listening sockets close, so new connections are refused at once, and it opens no
  /// more sessions; a session ends once nothing of it runs and it holds no transaction or cursor, and its next
  /// request learns that the server is shutting down. Sessions still busy after <paramref name="timeout"/> (null for <see cref="ZoneTreeSqlServerOptions.DrainTimeout"/>) are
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
    foreach (var name in options.OfflineDatabases)
    {
      if (!options.Databases.ContainsKey(name))
        OfflineDatabases[name] = name;
    }
    byRole = RolesOf(options);
    Admin = new ServerAdministration(this);
    Metrics = new ServerMetrics(this);
  }

  /// <summary>The server's metrics; nothing is measured until a listener subscribes.</summary>
  public ServerMetrics Metrics { get; }

  public ZoneTreeSqlServerOptions Options { get; }

  /// <summary>The databases an administrator took offline, by name: the name each was served by.</summary>
  public ConcurrentDictionary<string, string> OfflineDatabases { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>Held while a database goes from served to offline or back, and to see every database in one of them.</summary>
  public Lock DatabaseStates { get; } = new();

  /// <summary>Serves a database that was offline.</summary>
  public void SetOnline(string name, ZoneTreeSqlDatabase database)
  {
    lock (DatabaseStates)
    {
      Options.Databases[name] = database;
      OfflineDatabases.TryRemove(name, out _);
    }
  }

  /// <summary>Stops serving a database. It is offline before it goes, so a session opening meanwhile learns why.</summary>
  public void SetOffline(string name)
  {
    lock (DatabaseStates)
    {
      OfflineDatabases[name] = name;
      Options.Databases.TryRemove(name, out _);
    }
  }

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

  /// <summary>
  /// The database a session asks for: by name, or the default; null when there is none such, or it is offline
  /// (<see cref="NoDatabase"/>).
  /// </summary>
  public ZoneTreeSqlDatabase FindDatabase(string name, out string databaseName)
  {
    var databases = Options.Databases;
    if (string.IsNullOrEmpty(name))
    {
      name = Options.DefaultDatabase;
      if (string.IsNullOrEmpty(name))
      {
        // The only database is the default; databases may come and go meanwhile. One that is offline still counts:
        // a session that names none must not land in another database because of it.
        lock (DatabaseStates)
        {
          databaseName = null;
          if (databases.Count + OfflineDatabases.Count != 1)
            return null;
          foreach (var (key, value) in databases)
          {
            databaseName = key;
            return value;
          }
          databaseName = OfflineDatabases.Values.FirstOrDefault();
          return null;
        }
      }
    }
    databaseName = name;
    return databases.TryGetValue(name, out var database) ? database : null;
  }

  /// <summary>The error for a database the server does not serve: it is offline, or there is none such.</summary>
  /// <param name="name">The database's name; null or empty when a session named none and there is no default.</param>
  public ZoneTreeSqlException NoDatabase(string name) => new(ZoneTreeSqlErrorCode.CantOpen,
      string.IsNullOrEmpty(name) ? "The server has no default database."
      : OfflineDatabases.TryGetValue(name, out var offline) ? $"The database '{offline}' is offline."
      : $"The server has no database named '{name}'.");

  /// <summary>
  /// Ends every session that matches, telling their clients why; returns how many. None of them runs or holds
  /// anything once this returns, one that was ending already included. Each stays known to its connection until its
  /// client closes it.
  /// </summary>
  public async ValueTask<int> EndSessionsAsync(Func<ServerSession, bool> match, string reason)
  {
    var ended = 0;
    foreach (var session in Sessions.Values)
    {
      if (!match(session))
        continue;
      if (!session.IsEnding)
        ++ended;
      await session.EndAsync(reason).ConfigureAwait(false);
    }
    return ended;
  }

  /// <summary>
  /// Drains the server (<see cref="ZoneTreeSqlServer.DrainAsync"/>); a second call returns the first drain's result.
  /// </summary>
  /// <param name="timeout">How long running work may take before it is interrupted.</param>
  /// <param name="caller">
  /// The session whose SHUTDOWN started the drain, which waits for the drain inside the session's own request:
  /// the drain does not wait for it, nor counts it, and ends it once that request lets go. Null for none.
  /// </param>
  /// <param name="answered">
  /// Completes once the admin.drain request that started the drain has its answer: the server is drained only then,
  /// so that a host closing the server on <see cref="Drained"/>, as ztsqld does, sends that answer first. Null for none.
  /// </param>
  public Task<int> DrainAsync(TimeSpan timeout, ServerSession caller = null, Task answered = null)
  {
    lock (drainSync)
    {
      if (drain != null)
        return drain;
      draining = true;
      return drain = RunDrainAsync(timeout, listeners, caller, answered);
    }
  }

  // The server's listeners, once they all listen: a drain stops them taking connections.
  IReadOnlyList<SocketListener> listeners = [];

  /// <summary>
  /// The server listens on every endpoint. A drain an administrator started meanwhile, on a listener that was
  /// already up, could not stop the others: they stop now.
  /// </summary>
  public ValueTask ListeningAsync(IReadOnlyList<SocketListener> all)
  {
    bool drained;
    lock (drainSync)
    {
      listeners = all;
      drained = draining;
    }
    return drained ? StopAcceptingAsync(all) : ValueTask.CompletedTask;
  }

  /// <summary>Closes the listening sockets: new connections are refused at once, so clients go elsewhere.</summary>
  static async ValueTask StopAcceptingAsync(IReadOnlyList<SocketListener> all)
  {
    foreach (var listener in all)
      await listener.StopAcceptingAsync().ConfigureAwait(false);
  }

  async Task<int> RunDrainAsync(TimeSpan timeout, IReadOnlyList<SocketListener> all, ServerSession caller, Task answered)
  {
    await StopAcceptingAsync(all).ConfigureAwait(false);
    // Sessions end as they become idle: an autocommit statement finishes, a transaction commits or rolls back, a
    // cursor is read to its end or closed. Polling keeps the sessions' own paths free of drain checks.
    var deadline = Environment.TickCount64 + (long)Math.Max(0, timeout.TotalMilliseconds);
    while (!closing)
    {
      var busy = false;
      foreach (var session in Sessions.Values)
        busy |= session != caller && !session.TryEndIfIdle(ServerSession.ShutdownReason);
      if (!busy || Environment.TickCount64 >= deadline)
        break;
      await Task.Delay(DrainPoll).ConfigureAwait(false);
    }
    var interrupted = await EndSessionsAsync(s => s != caller, ServerSession.ShutdownReason).ConfigureAwait(false);
    // The caller's request is the SHUTDOWN waiting for this drain: the session ends once the request lets go, which
    // it does as it sends its response, and only then is the server drained, so that a host closing the server on
    // Drained, as ztsqld does, sends that response first.
    if (caller != null && Sessions.ContainsKey(caller.Id))
      _ = DrainedAfterAsync(caller.EndOnceIdleAsync(ServerSession.ShutdownReason));
    else if (answered != null)
      _ = DrainedAfterAsync(answered);
    else
      drained.TrySetResult();
    return interrupted;
  }

  /// <summary>Sets <see cref="Drained"/> once the request that started the drain has its answer.</summary>
  async Task DrainedAfterAsync(Task answered)
  {
    try
    {
      await answered.ConfigureAwait(false);
    }
    finally
    {
      drained.TrySetResult();
    }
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
  // Execute copies bound values before returning. No cursor retains its request or token.
  public IReadOnlyList<(string Service, string Operation)> ScopedRequests { get; } =
      [(WireProtocol.Service, WireProtocol.Execute)];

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
