using System.Net;
using PureGate.Socket.Handling;
using PureGate.Socket.Protocol;
using PureGate.Socket.Security;
using PureGate.Socket.Transport;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// hello settles a connection's protocol version and features (docs/protocol.md, Compatibility): the lower of the two
/// sides' newest versions, the features both understand, and the fields a later client appends skipped.
/// </summary>
public sealed class HelloTests
{
  ZoneTreeSqlDatabase database;
  ServerConnection connection;

  [SetUp]
  public void Open()
  {
    database = ZoneTreeSqlDatabase.OpenInMemory();
    var options = new ZoneTreeSqlServerOptions();
    options.Databases["main"] = database;
    connection = new ServerConnection(new ServerCore(options), null);
  }

  [TearDown]
  public async Task Close()
  {
    await connection.CloseAsync();
    database.Dispose();
  }

  async Task<byte[]> Hello(Action<WireBuffer> write)
  {
    var request = new WireBuffer();
    write(request);
    var response = await connection.HandleRequestAsync(new SocketRequest(1, WireProtocol.Service, WireProtocol.Hello, request.WrittenSpan.ToArray()), default);
    Assert.That(response.Succeeded, Is.True);
    return response.Payload.ToArray();
  }

  /// <summary>An ok answer's version and features, and that nothing follows them.</summary>
  static (int Version, ulong Features) Answer(byte[] payload)
  {
    var reader = new WireReader(payload);
    Assert.That(reader.ReadByte(), Is.EqualTo((byte)WireStatus.Ok));
    var version = reader.ReadCount();
    Assert.That(reader.ReadString(), Is.Not.Empty, "The server's version.");
    Assert.That(reader.ReadString(), Is.Not.Empty, "The engine's version.");
    Assert.That(reader.ReadCount(), Is.Positive, "The active sessions a connection may have.");
    var features = reader.ReadVarint();
    Assert.That(reader.End, Is.True);
    return (version, features);
  }

  [Test]
  public async Task AConnectionAcceptedBeforeDrainCannotCompleteHelloDuringShutdown()
  {
    // The transport accepted the connection, but the client has yet to send its SQL hello.
    await connection.Core.DrainAsync(TimeSpan.Zero);
    var reader = new WireReader(await Hello(r => r.WriteVarint(WireProtocol.Version)));
    Assert.That(reader.ReadByte(), Is.EqualTo((byte)WireStatus.Error));
    var error = WireError.Read(ref reader);
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    Assert.That(error.Message, Does.Contain("shutting down"));
  }

  [Test]
  public async Task AClientOfThisVersionSpeaksItWithTheFeaturesBothKnow()
  {
    var answer = Answer(await Hello(r =>
    {
      r.WriteVarint(WireProtocol.Version);
      r.WriteString("billing");
      r.WriteVarint((ulong)WireProtocol.Features);
    }));
    Assert.That(answer, Is.EqualTo((WireProtocol.Version, (ulong)WireProtocol.Features)));
    Assert.That((connection.ProtocolVersion, connection.Features, connection.ApplicationName),
        Is.EqualTo((WireProtocol.Version, WireProtocol.Features, "billing")));
  }

  [Test]
  public async Task ALaterClientIsAnsweredInThisVersionAndItsExtraFieldsAreSkipped()
  {
    var answer = Answer(await Hello(r =>
    {
      r.WriteVarint(WireProtocol.Version + 6UL);
      r.WriteString("later");
      r.WriteVarint(ulong.MaxValue);
      // Fields a later version appends.
      r.WriteVarint(42UL);
      r.WriteString("more");
    }));
    Assert.That(answer, Is.EqualTo((WireProtocol.Version, (ulong)WireProtocol.Features)), "Only the features this server knows.");
    Assert.That((connection.ProtocolVersion, connection.Features), Is.EqualTo((WireProtocol.Version, WireProtocol.Features)));
  }

  [Test]
  public async Task AHelloWithoutItsLaterFieldsIsAnswered()
  {
    Assert.That(Answer(await Hello(r => r.WriteVarint(WireProtocol.Version))).Version, Is.EqualTo(WireProtocol.Version));
    Assert.That(connection.Features, Is.EqualTo(WireFeatures.None));
    Assert.That(Answer(await Hello(r =>
    {
      r.WriteVarint(WireProtocol.Version);
      r.WriteString("no features");
    })).Features, Is.Zero);
  }

  [Test]
  public async Task AVersionOlderThanTheServerSpeaksIsRefused()
  {
    var reader = new WireReader(await Hello(r =>
    {
      r.WriteVarint(WireProtocol.MinVersion - 1UL);
      r.WriteString("old");
    }));
    Assert.That(reader.ReadByte(), Is.EqualTo((byte)WireStatus.Error));
    var error = WireError.Read(ref reader);
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol));
    Assert.That(error.Message, Is.EqualTo($"The server runs ZoneTree.Sql.Server {WireProtocol.Release(connection.Core.ServerVersion)}, which needs protocol " +
        $"version {WireProtocol.MinVersion} or later; the client speaks version {WireProtocol.MinVersion - 1}. Upgrade the client to the server's release."));
    Assert.That(error.Message, Does.Not.Contain("+"), "The release, without the build's commit.");
  }

  [Test]
  public async Task AClientRefusesAnOlderServerAndNamesItsRelease()
  {
    // A server of an earlier release answers hello with the older version it speaks, as the protocol asks.
    await using var listener = new SocketListener(new SocketFabricOptions
    {
      Codec = SqlWireCodec.Instance,
      Authenticator = NoSocketAuthenticator.Shared,
      StreamFilter = NoSocketStreamFilter.Shared,
    });
    await listener.StartAsync(new IPEndPoint(IPAddress.Loopback, 0), new OlderServer());
    var port = ((IPEndPoint)listener.LocalEndPoint).Port;
    var error = Assert.ThrowsAsync<ZoneTreeSqlException>(async () =>
        await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { Host = "127.0.0.1", Port = port }));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol));
    Assert.That(error.Message, Does.StartWith($"The server runs ZoneTree.Sql.Server 1.0.0.0, which speaks protocol version {WireProtocol.MinVersion - 1}; this client ("));
    Assert.That(error.Message, Does.EndWith($") needs version {WireProtocol.MinVersion} or later. Upgrade the server to this client's release (ztsqld upgrade)."));
  }

  sealed class OlderServer : ISocketPeerHandler
  {
    public IReadOnlyList<(string Service, string Operation)> ScopedRequests => [];

    public ValueTask OnConnectedAsync(SocketPeer peer, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask<SocketResponse> HandleRequestAsync(SocketPeer peer, SocketRequest request, CancellationToken cancellationToken)
    {
      var output = new WireBuffer();
      output.WriteByte((byte)WireStatus.Ok);
      output.WriteVarint(WireProtocol.MinVersion - 1UL);
      output.WriteString("1.0.0.0+0123abcd");
      output.WriteString("1.0.0.0");
      output.WriteVarint(1);
      return ValueTask.FromResult(SocketResponse.Success(SqlWireCodec.Instance, output));
    }

    public ValueTask<SocketStreamResponse> HandleStreamAsync(SocketPeer peer, SocketStreamRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(SocketStreamResponse.Failed(SocketProtocolError.UnsupportedOperation, "Not served."));

    public ValueTask OnDisconnectedAsync(SocketPeer peer, Exception exception) => ValueTask.CompletedTask;
  }
}
