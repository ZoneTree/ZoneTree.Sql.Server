using System.Collections.Concurrent;
using PureGate.Socket.Protocol;
using PureGate.Socket.Transport;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server;

/// <summary>One client connection: its sessions, and the routing of its requests to them.</summary>
sealed class ServerConnection(ServerCore core, SocketPeer peer)
{
  readonly ConcurrentDictionary<long, ServerSession> sessions = new();
  int closed;

  public ServerCore Core { get; } = core;

  public SocketPeer Peer { get; } = peer;

  /// <summary>The user the connection authenticated as; without users, the name the client gave.</summary>
  public string User => Peer?.RemoteNodeId;

  /// <summary>The name the client's hello gave.</summary>
  public string ApplicationName { get; private set; }

  /// <summary>The protocol version hello settled on: the lower of the client's newest and the server's.</summary>
  public int ProtocolVersion { get; private set; } = WireProtocol.Version;

  /// <summary>The features hello settled on: those the client offered that the server understands.</summary>
  public WireFeatures Features { get; private set; }

  /// <summary>
  /// The client's address, as <c>host:port</c> over TCP; null over a Unix socket, where a connecting socket has
  /// none. Read once, when the connection was established.
  /// </summary>
  public string Client { get; } = peer?.RemoteEndPoint?.ToString();

  public ValueTask<SocketResponse> HandleRequestAsync(SocketRequest request, CancellationToken cancellationToken)
  {
    try
    {
      if (request.Service == WireProtocol.Service)
      {
        switch (request.Operation)
        {
          case WireProtocol.ImportInserts:
            {
              var reader = new WireReader(request.Payload.Span);
              var session = FindSession(reader.ReadVarint());
              var upload = reader.ReadVarint();
              if (!reader.End)
                throw new WireFormatException("Trailing input in insert import.");
              return session.ImportInsertsAsync(upload, cancellationToken);
            }
          case WireProtocol.Execute:
            {
              var reader = new WireReader(request.Payload.Span);
              var session = FindSession(reader.ReadVarint());
              return session.ExecuteAsync(request, reader.Position, cancellationToken);
            }
          case WireProtocol.OpenSession:
            return OpenSessionAsync(request.Payload, cancellationToken);
          case WireProtocol.Hello:
            return ValueTask.FromResult(Hello(request.Payload.Span));
        }
      }
      else if (request.Service == WireProtocol.ControlService)
      {
        switch (request.Operation)
        {
          case WireProtocol.CloseCursor:
            {
              var reader = new WireReader(request.Payload.Span);
              var session = FindSession(reader.ReadVarint());
              var number = reader.ReadCount();
              return session.CloseCursorAsync(number);
            }
          case WireProtocol.CloseSession:
            {
              var reader = new WireReader(request.Payload.Span);
              return CloseSessionAsync((long)reader.ReadVarint());
            }
          default:
            if (request.Operation.StartsWith(WireProtocol.AdminPrefix, StringComparison.Ordinal))
              return Core.Admin.HandleAsync(this, request.Operation, request.Payload, cancellationToken);
            break;
        }
      }
      return ValueTask.FromResult(SocketResponse.Failed(SocketProtocolError.UnsupportedOperation,
          $"Unknown operation {request.Service}.{request.Operation}."));
    }
    catch (Exception e)
    {
      return ValueTask.FromResult(Failure(e));
    }
  }

  public ValueTask<SocketStreamResponse> HandleStreamAsync(SocketStreamRequest request, CancellationToken cancellationToken)
  {
    var cursor = request.Operation == WireProtocol.CursorStream;
    if (request.Service != WireProtocol.Service || !cursor && request.Operation != WireProtocol.ValueStream)
      return ValueTask.FromResult(SocketStreamResponse.Failed(SocketProtocolError.UnsupportedOperation,
          $"Unknown stream {request.Service}.{request.Operation}."));
    try
    {
      var reader = new WireReader(request.Payload.Span);
      var session = FindSession(reader.ReadVarint());
      var number = reader.ReadCount();
      if (cursor)
      {
        var batchBytes = reader.ReadCount();
        return ValueTask.FromResult(SocketStreamResponse.Success(session.OpenCursorStream(number, batchBytes)));
      }
      // The value's row is checked when the stream is read, in order with the session's other work.
      var column = reader.ReadCount();
      var offset = reader.ReadVarint();
      var length = reader.ReadVarint();
      if (offset > long.MaxValue || length > long.MaxValue)
        throw new WireFormatException("A value's offset or length is out of range.");
      return ValueTask.FromResult(SocketStreamResponse.Success(session.OpenValueStream(number, column, (long)offset, (long)length)));
    }
    catch (Exception e)
    {
      // A stream cannot carry the error before it starts: the message says what failed.
      return ValueTask.FromResult(SocketStreamResponse.Failed(SocketProtocolError.HandlerFailed, e.Message));
    }
  }

  SocketResponse Hello(ReadOnlySpan<byte> payload)
  {
    // A socket accepted as the listener closes can still reach the SQL handshake.
    if (Core.IsDraining)
      return Failure(ShuttingDown());

    // The client's newest version, then fields a client may leave out, then any a later client adds, which are
    // skipped: hello only ever grows at its end.
    var reader = new WireReader(payload);
    var version = reader.ReadCount();
    if (!reader.End)
      ApplicationName = reader.ReadString();
    var offered = reader.End ? WireFeatures.None : (WireFeatures)reader.ReadVarint();
    var output = new WireBuffer(128);
    if (version < WireProtocol.MinVersion)
    {
      output.WriteByte((byte)WireStatus.Error);
      WireError.Write(output, new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol,
          $"The server runs ZoneTree.Sql.Server {WireProtocol.Release(Core.ServerVersion)}, which needs protocol version {WireProtocol.MinVersion} or later; " +
          $"the client speaks version {version}. Upgrade the client to the server's release."));
      return SocketResponse.Success(SqlWireCodec.Instance, output);
    }
    ProtocolVersion = Math.Min(version, WireProtocol.Version);
    Features = offered & WireProtocol.Features;
    output.WriteByte((byte)WireStatus.Ok);
    output.WriteVarint((ulong)ProtocolVersion);
    output.WriteString(Core.ServerVersion);
    output.WriteString(Core.EngineVersion);
    output.WriteVarint((ulong)Math.Max(1, Core.Options.MaxActiveSessionsPerConnection));
    output.WriteVarint((ulong)Features);
    return SocketResponse.Success(SqlWireCodec.Instance, output);
  }

  static (string Name, SessionOpenFlags Flags) ReadOpen(ReadOnlySpan<byte> payload)
  {
    var reader = new WireReader(payload);
    return (reader.ReadString(), (SessionOpenFlags)reader.ReadCount());
  }

  async ValueTask<SocketResponse> OpenSessionAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
  {
    var output = new WireBuffer(32);
    try
    {
      var (name, flags) = ReadOpen(payload.Span);
      if (Volatile.Read(ref closed) != 0)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Connection, "The connection is closing.");
      if (Core.IsDraining)
        throw ShuttingDown();
      if (sessions.Count >= Core.Options.MaxSessionsPerConnection)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Busy,
            $"The connection holds {Core.Options.MaxSessionsPerConnection} sessions, as many as the server allows.");
      var database = Core.FindDatabase(name, out var databaseName) ?? throw NoDatabase(name);
      Core.Admin.AddFunctions(database);
      // Without users every connection has full access; with them, the user's role decides.
      var restrictions = Core.Unrestricted;
      var users = Core.Options.Users;
      if (users != null)
      {
        var user = await users.FindAsync(Peer.RemoteNodeId, cancellationToken).ConfigureAwait(false);
        var role = user?.RoleIn(databaseName) ?? ZoneTreeSqlRole.None;
        if (role == ZoneTreeSqlRole.None)
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Perm, $"user '{Peer.RemoteNodeId}' has no access to database '{databaseName}'");
        restrictions = Core.RestrictionsOf(role, user.IsAdmin);
      }
      ZoneTreeSqlSession sql;
      try
      {
        sql = database.OpenSession();
      }
      catch (ObjectDisposedException)
      {
        // Dropped meanwhile.
        throw NoDatabase(name);
      }
      sql.Restrictions = restrictions;
      var readOnly = (flags & SessionOpenFlags.ReadOnly) != 0;
      if (readOnly)
        sql.ReadOnly = true;
      var session = new ServerSession(Core.NextSessionId(), this, sql, readOnly, databaseName);
      sessions[session.Id] = session;
      Core.Sessions[session.Id] = session;
      // A drain or a drop that started meanwhile may have looked for the database's sessions before this one
      // was there: once registered, the session checks again, and either they find it or it sees them.
      var dropped = !Core.Options.Databases.TryGetValue(databaseName, out var current) || !ReferenceEquals(current, database);
      if (dropped || Core.IsDraining)
      {
        sessions.TryRemove(session.Id, out _);
        Core.Sessions.TryRemove(session.Id, out _);
        await session.CloseAsync().ConfigureAwait(false);
        throw dropped ? NoDatabase(name) : ShuttingDown();
      }
      output.WriteByte((byte)WireStatus.Ok);
      output.WriteVarint((ulong)session.Id);
    }
    // Every failure is the response, the host's user store failing included: an Internal error, not a request
    // failed in the transport.
    catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
    {
      output.Truncate(0);
      output.WriteByte((byte)WireStatus.Error);
      WireError.Write(output, e);
    }
    return SocketResponse.Success(SqlWireCodec.Instance, output);
  }

  static ZoneTreeSqlException NoDatabase(string name) => new(ZoneTreeSqlErrorCode.CantOpen,
      string.IsNullOrEmpty(name) ? "The server has no default database." : $"The server has no database named '{name}'.");

  static ZoneTreeSqlException ShuttingDown() => new(ZoneTreeSqlErrorCode.Connection, "The server is shutting down: it opens no sessions.");

  // A session the server ended stays here until its client closes it, so its requests learn why it ended.
  async ValueTask<SocketResponse> CloseSessionAsync(long id)
  {
    if (sessions.TryRemove(id, out var session))
    {
      Core.Sessions.TryRemove(id, out _);
      await session.CloseAsync().ConfigureAwait(false);
    }
    return SocketResponse.Success();
  }

  ServerSession FindSession(ulong id)
  {
    if (!sessions.TryGetValue((long)id, out var session))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, $"The connection has no session {id}.");
    return session;
  }

  /// <summary>Closes every session; idempotent. Their uncommitted work rolls back.</summary>
  public async ValueTask CloseAsync()
  {
    if (Interlocked.Exchange(ref closed, 1) != 0)
      return;
    foreach (var id in sessions.Keys)
    {
      if (sessions.TryRemove(id, out var session))
      {
        Core.Sessions.TryRemove(id, out _);
        await session.CloseAsync().ConfigureAwait(false);
      }
    }
  }

  internal static SocketResponse Failure(Exception e)
  {
    var output = new WireBuffer(128);
    output.WriteByte((byte)WireStatus.Error);
    WireError.Write(output, e);
    return SocketResponse.Success(SqlWireCodec.Instance, output);
  }
}
