using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using PureGate.Socket.Fabric;
using PureGate.Socket.Protocol;
using PureGate.Socket.Transport;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Client;

/// <summary>
/// A connection to a ZoneTree.Sql server. One connection carries any number of sessions, each a
/// <see cref="ZoneTreeSqlSession"/> on the server. Safe to use from many threads; each session belongs to one
/// caller at a time.
/// </summary>
public sealed class ZoneTreeSqlClient : IAsyncDisposable
{
  readonly SocketClient socket;
  int disposed;

  ZoneTreeSqlClient(ZoneTreeSqlClientOptions options, SocketClient socket)
  {
    Options = options;
    this.socket = socket;
  }

  /// <summary>The options the client connected with.</summary>
  public ZoneTreeSqlClientOptions Options { get; }

  /// <summary>The server's version.</summary>
  public string ServerVersion { get; private set; }

  /// <summary>The version of ZoneTree.Sql the server runs.</summary>
  public string EngineVersion { get; private set; }

  /// <summary>The protocol version the client and the server speak.</summary>
  public int ProtocolVersion { get; private set; }

  /// <summary>Connects to a server, described by a connection string (see <see cref="ZoneTreeSqlClientOptions.Parse"/>).</summary>
  public static ValueTask<ZoneTreeSqlClient> ConnectAsync(string connectionString, CancellationToken cancellationToken = default) =>
      ConnectAsync(ZoneTreeSqlClientOptions.Parse(connectionString), cancellationToken);

  /// <summary>Connects to a server and agrees on the protocol with it.</summary>
  public static async ValueTask<ZoneTreeSqlClient> ConnectAsync(ZoneTreeSqlClientOptions options, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(options);
    EndPoint endpoint = !string.IsNullOrEmpty(options.UnixSocket)
        ? new UnixDomainSocketEndPoint(options.UnixSocket)
        : IPAddress.TryParse(options.Host, out var address) ? new IPEndPoint(address, options.Port) : new DnsEndPoint(options.Host, options.Port);
    var fabric = new SocketFabricOptions
    {
      NodeId = string.IsNullOrEmpty(options.User) ? "client" : options.User,
      Codec = SqlWireCodec.Instance,
      // A statement may run as long as it needs: statement timeouts travel in the protocol, cancellation
      // through the token, and the heartbeat finds a dead connection.
      RequestTimeout = Timeout.InfiniteTimeSpan,
      HandshakeTimeout = options.ConnectTimeout,
      Authenticator = string.IsNullOrEmpty(options.Password)
          ? PureGate.Socket.Security.NoSocketAuthenticator.Shared
          : new ScramClientAuthenticator(options.User ?? string.Empty, options.Password),
    };
    var socket = new SocketClient(endpoint, handler: null, fabric);
    var client = new ZoneTreeSqlClient(options, socket);
    try
    {
      await client.HelloAsync(cancellationToken).ConfigureAwait(false);
    }
    catch
    {
      await socket.DisposeAsync().ConfigureAwait(false);
      throw;
    }
    return client;
  }

  async ValueTask HelloAsync(CancellationToken cancellationToken)
  {
    var peer = await PeerAsync(cancellationToken).ConfigureAwait(false);
    var request = new WireBuffer(64);
    request.WriteVarint((ulong)WireProtocol.Version);
    request.WriteString(Options.ApplicationName);
    var result = await RequestAsync(peer, WireProtocol.Service, WireProtocol.Hello, request, cancellationToken).ConfigureAwait(false);
    var reader = OpenResponse(result.Payload.Span);
    ProtocolVersion = reader.ReadCount();
    ServerVersion = reader.ReadString();
    EngineVersion = reader.ReadString();
  }

  /// <summary>Opens a session on the database of the options.</summary>
  public ValueTask<ZoneTreeSqlClientSession> OpenSessionAsync(CancellationToken cancellationToken = default) =>
      OpenSessionAsync(Options.Database, Options.ReadOnly, cancellationToken);

  /// <summary>Opens a session on a database the server serves; null names the server's default database.</summary>
  public async ValueTask<ZoneTreeSqlClientSession> OpenSessionAsync(string database, bool readOnly = false, CancellationToken cancellationToken = default)
  {
    ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
    var peer = await PeerAsync(cancellationToken).ConfigureAwait(false);
    var request = new WireBuffer(64);
    request.WriteString(database);
    request.WriteVarint((ulong)(readOnly ? OpenFlags.ReadOnly : OpenFlags.None));
    var result = await RequestAsync(peer, WireProtocol.Service, WireProtocol.OpenSession, request, cancellationToken).ConfigureAwait(false);
    var reader = OpenResponse(result.Payload.Span);
    var id = (long)reader.ReadVarint();
    return new ZoneTreeSqlClientSession(this, peer, id);
  }

  /// <summary>The connection, made again if the last one closed. Sessions of a closed connection are gone.</summary>
  internal async ValueTask<SocketPeer> PeerAsync(CancellationToken cancellationToken)
  {
    try
    {
      return await socket.GetPeerAsync(cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception e)
    {
      var where = string.IsNullOrEmpty(Options.UnixSocket) ? $"{Options.Host}:{Options.Port}" : Options.UnixSocket;
      // The server refused the credentials, or the client refused the server's proof: not a transient failure.
      if (e is SocketProtocolException { ErrorCode: SocketProtocolError.Unauthorized })
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Perm, $"authentication failed for user '{Options.User}' at {where}: {e.Message}", e);
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Connection, $"cannot connect to {where}: {e.Message}", e);
    }
  }

  /// <summary>
  /// Sends a request and returns its result, whose payload is the client's own (PureGate.Socket allocates it
  /// for the response), so values may reference it. Failures of the connection become ZoneTreeSqlExceptions.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  internal static async ValueTask<SocketRequestResult> RequestAsync(SocketPeer peer, string service, string operation, WireBuffer request, CancellationToken cancellationToken)
  {
    SocketRequestResult result;
    try
    {
      result = await peer.RequestAsync(service, operation, request, cancellationToken).ConfigureAwait(false);
    }
    catch (Exception e) when (e is not OperationCanceledException and not ZoneTreeSqlException)
    {
      throw Lost(e.Message, e);
    }
    if (!result.Succeeded)
      throw Transport(result.ErrorCode, result.ErrorMessage, cancellationToken);
    return result;
  }

  internal static ZoneTreeSqlException Lost(string message, Exception inner = null) =>
      new(ZoneTreeSqlErrorCode.Connection, $"the connection to the server was lost: {message}", inner);

  /// <summary>The exception of a request PureGate.Socket could not complete.</summary>
  internal static Exception Transport(string code, string message, CancellationToken cancellationToken)
  {
    switch (code)
    {
      case SocketProtocolError.Cancelled:
        cancellationToken.ThrowIfCancellationRequested();
        return new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Interrupt, "interrupted");
      case SocketProtocolError.Timeout:
        return new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Interrupt, $"timed out: {message}");
      case SocketProtocolError.ConnectionClosed:
        return Lost(message);
      case SocketProtocolError.Overloaded:
        return new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Busy, $"the server is busy: {message}");
      case SocketProtocolError.Unauthorized:
        return new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Auth, message);
      default:
        return new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, $"{code}: {message}");
    }
  }

  /// <summary>Reads a response's status; an error response throws its exception.</summary>
  internal static WireReader OpenResponse(ReadOnlySpan<byte> payload)
  {
    var reader = new WireReader(payload);
    try
    {
      if ((WireStatus)reader.ReadByte() == WireStatus.Error)
        throw WireError.Read(ref reader);
    }
    catch (WireFormatException e)
    {
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, e.Message, e);
    }
    return reader;
  }

  /// <summary>Closes the connection; its sessions end, and the server rolls back what they had not committed.</summary>
  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    await socket.DisposeAsync().ConfigureAwait(false);
  }
}
