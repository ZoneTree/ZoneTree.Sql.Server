using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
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
  internal InsertUploads Uploads { get; }
  int disposed;

  ZoneTreeSqlClient(ZoneTreeSqlClientOptions options, SocketClient socket, InsertUploads uploads)
  {
    Uploads = uploads;
    Options = options;
    this.socket = socket;
    Admin = new ZoneTreeSqlClientAdmin(this);
  }

  /// <summary>The options the client connected with.</summary>
  public ZoneTreeSqlClientOptions Options { get; }

  /// <summary>The server's version.</summary>
  public string ServerVersion { get; private set; }

  /// <summary>The version of ZoneTree.Sql the server runs.</summary>
  public string EngineVersion { get; private set; }

  /// <summary>The protocol version the client and the server speak: the lower of their newest.</summary>
  public int ProtocolVersion { get; private set; }

  /// <summary>The features the client and the server both understand, which the connection may use.</summary>
  internal WireFeatures Features { get; private set; }

  /// <summary>The server's administration: databases, users, sessions and drain, for an administrator.</summary>
  public ZoneTreeSqlClientAdmin Admin { get; }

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
      OptimizeLocalRequests = true,
      // A statement may run as long as it needs: statement timeouts travel in the protocol, cancellation
      // through the token, and the heartbeat finds a dead connection.
      RequestTimeout = Timeout.InfiniteTimeSpan,
      // A response carries its rows inline, up to this; larger values travel as references.
      MaxDecompressedPayloadSizeBytes = WireProtocol.MaxMessageBytes,
      HandshakeTimeout = options.ConnectTimeout,
      Authenticator = string.IsNullOrEmpty(options.Password)
          ? PureGate.Socket.Security.NoSocketAuthenticator.Shared
          : new ScramClientAuthenticator(options.User ?? string.Empty, options.Password),
    };
    if (options.TlsClientCertificate is { HasPrivateKey: false })
      throw new ArgumentException("The client certificate has no private key.", nameof(options));
    var tls = options.Tls;
    if (tls == ZoneTreeSqlTlsMode.Auto)
    {
      // A certificate is for TLS, so a client with one uses TLS on loopback too; a Unix socket carries none.
      var local = endpoint is IPEndPoint ip && IPAddress.IsLoopback(ip.Address) || options.Host == "localhost";
      tls = endpoint is UnixDomainSocketEndPoint || local && options.TlsClientCertificate == null
          ? ZoneTreeSqlTlsMode.Disable
          : ZoneTreeSqlTlsMode.VerifyFull;
    }
    if (tls != ZoneTreeSqlTlsMode.Disable)
      fabric = WithTls(fabric, options, tls);
    var uploads = new InsertUploads();
    var socket = new SocketClient(endpoint, uploads, fabric);
    var client = new ZoneTreeSqlClient(options, socket, uploads);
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

  static SocketFabricOptions WithTls(SocketFabricOptions fabric, ZoneTreeSqlClientOptions options, ZoneTreeSqlTlsMode mode)
  {
    // Made once: the certificate goes as it is, with the intermediates the system finds, whatever the server's
    // list of authorities says.
    var clientCertificate = options.TlsClientCertificate == null ? null : SslStreamCertificateContext.Create(options.TlsClientCertificate, null, offline: true);
    return new()
    {
      NodeId = fabric.NodeId,
      Codec = fabric.Codec,
      RequestTimeout = fabric.RequestTimeout,
      MaxDecompressedPayloadSizeBytes = fabric.MaxDecompressedPayloadSizeBytes,
      HandshakeTimeout = fabric.HandshakeTimeout,
      Authenticator = fabric.Authenticator,
      StreamFilter = new TlsSocketStreamFilter(
          _ => new SslClientAuthenticationOptions
          {
            TargetHost = options.Host,
            EnabledSslProtocols = SslProtocols.None,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            ClientCertificateContext = clientCertificate,
            RemoteCertificateValidationCallback = (_, certificate, chain, errors) => Accept(mode, options.TlsRootCertificate, certificate, chain, errors),
          },
          _ => throw new NotSupportedException("A client's TLS makes connections; it does not answer them.")),
    };
  }

  /// <summary>Checks the server's certificate as the mode asks, trusting the extra root too.</summary>
  static bool Accept(ZoneTreeSqlTlsMode mode, X509Certificate2 root, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
  {
    if (mode == ZoneTreeSqlTlsMode.Require)
      return true;
    if (certificate == null)
      return false;
    var nameOk = mode == ZoneTreeSqlTlsMode.VerifyCA || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0;
    if ((errors & SslPolicyErrors.RemoteCertificateChainErrors) == 0)
      return nameOk && (errors & SslPolicyErrors.RemoteCertificateNotAvailable) == 0;
    if (root == null)
      return false;
    // The system did not trust the chain: build it again with the extra root as the only trust anchor.
    using var custom = new X509Chain();
    custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
    custom.ChainPolicy.CustomTrustStore.Add(root);
    custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
    if (chain != null)
    {
      foreach (var element in chain.ChainElements)
        custom.ChainPolicy.ExtraStore.Add(element.Certificate);
    }
    using var server = new X509Certificate2(certificate);
    return nameOk && custom.Build(server);
  }

  /// <summary>This client's release, which a refusal of an older server names.</summary>
  static string ClientRelease => WireProtocol.Release(
      typeof(ZoneTreeSqlClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
      ?? typeof(ZoneTreeSqlClient).Assembly.GetName().Version?.ToString() ?? "unknown");

  async ValueTask HelloAsync(CancellationToken cancellationToken)
  {
    var peer = await PeerAsync(cancellationToken).ConfigureAwait(false);
    var request = new WireBuffer(64);
    request.WriteVarint((ulong)WireProtocol.Version);
    request.WriteString(Options.ApplicationName);
    request.WriteVarint((ulong)WireProtocol.Features);
    var result = await RequestAsync(peer, WireProtocol.Service, WireProtocol.Hello, request, cancellationToken).ConfigureAwait(false);
    var reader = OpenResponse(result.Payload.Span);
    var version = reader.ReadCount();
    // A server answers with the lower of its newest version and the client's. A lower answer than this client speaks
    // comes from an older server; the server's release follows the version in every version's answer.
    if (version < WireProtocol.MinVersion)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol,
          $"The server runs ZoneTree.Sql.Server {WireProtocol.Release(reader.ReadString())}, which speaks protocol version {version}; " +
          $"this client ({ClientRelease}) needs version {WireProtocol.MinVersion} or later. Upgrade the server to this client's release (ztsqld upgrade).");
    if (version > WireProtocol.Version)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol,
          $"The server answered with protocol version {version}, newer than this client's {WireProtocol.Version}.");
    ProtocolVersion = version;
    ServerVersion = reader.ReadString();
    EngineVersion = reader.ReadString();
    reader.ReadCount();
    // Fields a later server appends are skipped.
    Features = reader.End ? WireFeatures.None : (WireFeatures)reader.ReadVarint() & WireProtocol.Features;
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
    request.WriteVarint((ulong)(readOnly ? SessionOpenFlags.ReadOnly : SessionOpenFlags.None));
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
      // The innermost cause says why: a TLS alert of the server (certificate required, unknown authority,
      // certificate expired) arrives as a read that failed, whose message only points inward.
      var cause = e;
      while (cause.InnerException != null)
        cause = cause.InnerException;
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Connection, $"cannot connect to {where}: {cause.Message}", e);
    }
  }

  /// <summary>
  /// Sends a request and returns its result, whose payload is the client's own (PureGate.Socket allocates it
  /// for the response), so values may reference it. Failures of the connection become ZoneTreeSqlExceptions.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  internal static async ValueTask<SocketRequestResult> RequestAsync(SocketPeer peer, string service, string operation,
      WireBuffer request, CancellationToken cancellationToken, bool synchronous = false)
  {
    SocketRequestResult result;
    try
    {
      result = synchronous
          ? peer.RequestBuffer(service, operation, new ArraySegment<byte>(request.Array, 0, request.Length), cancellationToken)
          : await peer.RequestAsync(service, operation, request, cancellationToken).ConfigureAwait(false);
    }
    catch (Exception e) when (e is not OperationCanceledException and not ZoneTreeSqlException)
    {
      if (e is SocketProtocolException { ErrorCode: SocketProtocolError.ConnectionClosed })
        await RetirePeerAsync(peer).ConfigureAwait(false);
      throw Lost(e.Message, e);
    }
    if (!result.Succeeded)
    {
      if (result.ErrorCode == SocketProtocolError.ConnectionClosed)
        await RetirePeerAsync(peer).ConfigureAwait(false);
      throw Transport(result.ErrorCode, result.ErrorMessage, cancellationToken);
    }
    return result;
  }

  // A close frame cancels requests before the reader publishes Closed. Retire this peer
  // before the caller can borrow another session on it. A SQL error can end just one session.
  static ValueTask RetirePeerAsync(SocketPeer peer)
  {
    return peer.State == SocketPeerState.Closed ? ValueTask.CompletedTask : peer.CloseGracefullyAsync();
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
