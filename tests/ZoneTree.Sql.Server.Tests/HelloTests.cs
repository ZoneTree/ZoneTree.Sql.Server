using PureGate.Socket.Protocol;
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
    Assert.That(error.Message, Is.EqualTo($"The server speaks protocol versions {WireProtocol.MinVersion} to {WireProtocol.Version}; the client speaks {WireProtocol.MinVersion - 1} at most."));
  }
}
