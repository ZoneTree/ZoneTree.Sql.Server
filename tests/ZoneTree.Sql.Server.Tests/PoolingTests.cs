using System.Data;
using System.Net;
using Dapper;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// Connections and the session pool: one connection to a server per connection string, sessions that go back to
/// the pool and are reset for their next user, sessions a lost connection took that are not reused, Max Sessions,
/// Pooling off, and clearing pools.
/// </summary>
public sealed class PoolingTests : AdoNetTestBase
{
  const string Endless = "SELECT count(*) FROM generate_series(1, 9223372036854775807)";

  [Test]
  public async Task ASessionGoesBackToThePoolAndIsResetForItsNextUser()
  {
    var before = Server.SessionCount;
    ZoneTreeSqlClientSession first;
    await using (var c = Open())
    {
      first = c.NativeSession;
      c.Execute("CREATE TABLE t (n INTEGER)");
    }
    Assert.That(Server.SessionCount, Is.EqualTo(before + 1), "the session stays open, in the pool");
    await using (var c = Open())
    {
      Assert.That(c.NativeSession, Is.SameAs(first));
      // A transaction whose response never came: the client does not know it is open, the server does.
      await using var command = c.CreateCommand();
      command.CommandText = "BEGIN; INSERT INTO t VALUES (1); " + Endless;
      using var cancel = new CancellationTokenSource(300);
      Assert.ThrowsAsync<ZoneTreeSqlException>(() => command.ExecuteNonQueryAsync(cancel.Token));
      Assert.That(c.NativeSession.InTransaction, Is.False, "as far as the client knows");
    }
    await using (var c = Open())
    {
      Assert.That(c.NativeSession, Is.SameAs(first));
      Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(0), "the session's reset rolled the transaction back");
      Assert.That(c.NativeSession.InTransaction, Is.False);
    }
    Assert.That(Server.SessionCount, Is.EqualTo(before + 1));
  }

  [Test]
  public async Task ClosingRollsBackAndClosesCursors()
  {
    await using var setup = Open();
    setup.Execute("CREATE TABLE t (n INTEGER)");
    var c = Open("Fetch Size=1024");
    var tx = c.BeginTransaction();
    c.Execute("INSERT INTO t VALUES (1)", transaction: tx);
    var command = new ZoneTreeSqlClientCommand("SELECT value FROM generate_series(1, 1000000)", c);
    var reader = command.ExecuteReader();
    Assert.That(reader.Read(), Is.True);
    var session = c.NativeSession;
    Assert.That(session.InTransaction, Is.True);
    await c.CloseAsync();
    Assert.That(tx.Connection, Is.Null, "the transaction ended with its connection");
    Assert.That(session.InTransaction, Is.False);
    Assert.That(setup.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.Zero);
    Assert.That(reader.Read(), Is.False, "its cursor closed with the connection");

    await using var next = Open("Fetch Size=1024");
    Assert.That(next.NativeSession, Is.SameAs(session));
    Assert.That(next.ExecuteScalar<long>("SELECT count(*) FROM generate_series(1, 10)"), Is.EqualTo(10));
    reader.Dispose();
    command.Dispose();
    Assert.That(next.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.Zero, "the old reader and command leave the session alone");
  }

  [Test]
  public async Task AClosedTransportResponseRetiresEverySessionOnThatConnection()
  {
    await using var busy = Open();
    var peer = Server.Core.Sessions[busy.NativeSession.Id].Connection.Peer;
    var idle = Open();
    var previous = idle.NativeSession;
    await idle.DisposeAsync();

    // The server can report connection_closed before the socket reader finishes closing.
    await new ServerHandler(Server.Core).OnDisconnectedAsync(peer, null);
    var error = Assert.Throws<ZoneTreeSqlException>(() => busy.ExecuteScalar("SELECT 1"));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    await busy.CloseAsync();

    await using var next = Open();
    Assert.That(next.NativeSession, Is.Not.SameAs(previous));
    Assert.That(next.ExecuteScalar<long>("SELECT 2"), Is.EqualTo(2));
  }

  [Test]
  public async Task ASessionALostConnectionTookIsNotReused()
  {
    var endpoint = new IPEndPoint(IPAddress.Loopback, 0);
    ZoneTreeSqlServer Start(IPEndPoint at)
    {
      var options = new ZoneTreeSqlServerOptions();
      options.EndPoints.Add(at);
      options.Databases["main"] = Database;
      return ZoneTreeSqlServer.StartAsync(options).AsTask().GetAwaiter().GetResult();
    }
    var server = Start(endpoint);
    try
    {
      var cs = $"Server=127.0.0.1;Port={((IPEndPoint)server.LocalEndPoints[0]).Port};Database=main";
      await using var b = new ZoneTreeSqlClientConnection(cs);
      await b.OpenAsync();
      var busy = b.NativeSession;
      ZoneTreeSqlClientSession idle;
      await using (var a = new ZoneTreeSqlClientConnection(cs))
      {
        await a.OpenAsync();
        idle = a.NativeSession;
      }

      // The server restarts: every session of the connection is gone.
      var port = ((IPEndPoint)server.LocalEndPoints[0]).Port;
      await server.DisposeAsync();
      server = Start(new IPEndPoint(IPAddress.Loopback, port));

      var e = Assert.Throws<ZoneTreeSqlException>(() => b.ExecuteScalar("SELECT 1"));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
      Assert.That(e.IsTransient, Is.True);
      await b.CloseAsync();

      // The pool drops both sessions; the client connects again for a new one.
      await using var c = new ZoneTreeSqlClientConnection(cs);
      await c.OpenAsync();
      Assert.That(c.NativeSession, Is.Not.SameAs(idle).And.Not.SameAs(busy));
      Assert.That(c.ExecuteScalar<long>("SELECT 2"), Is.EqualTo(2));
      Assert.That(server.SessionCount, Is.EqualTo(1));
    }
    finally
    {
      ZoneTreeSqlClientConnection.ClearAllPools();
      await server.DisposeAsync();
    }
  }

  [Test]
  public async Task MaxSessionsBoundsThePool()
  {
    var keys = "Max Sessions=2;Connect Timeout=1";
    var a = Open(keys);
    await using var b = Open(keys);
    var first = a.NativeSession;
    await using var waiting = new ZoneTreeSqlClientConnection(ConnectionString + ";" + keys);
    var open = waiting.OpenAsync();
    await Task.Delay(100);
    Assert.That(open.IsCompleted, Is.False, "it waits for a session");
    await a.CloseAsync();
    await open;
    Assert.That(waiting.NativeSession, Is.SameAs(first));

    await using var late = new ZoneTreeSqlClientConnection(ConnectionString + ";" + keys);
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(() => late.OpenAsync());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
    Assert.That(late.State, Is.EqualTo(ConnectionState.Closed));
  }

  [Test]
  public async Task WithoutPoolingASessionEndsWithItsConnection()
  {
    var before = Server.SessionCount;
    ZoneTreeSqlClientSession first;
    await using (var c = Open("Pooling=false"))
    {
      first = c.NativeSession;
      Assert.That(Server.SessionCount, Is.EqualTo(before + 1));
    }
    Assert.That(Server.SessionCount, Is.EqualTo(before));
    await using (var c = Open("Pooling=false"))
      Assert.That(c.NativeSession, Is.Not.SameAs(first));
  }

  [Test]
  public async Task ConnectionsShareAConnectionToTheServerAndClearingPoolsEndsIdleSessions()
  {
    var before = Server.SessionCount;
    var connections = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
    {
      var c = new ZoneTreeSqlClientConnection(ConnectionString);
      await c.OpenAsync();
      return c;
    }));
    Assert.That(connections.Select(c => c.NativeSession).Distinct().Count(), Is.EqualTo(8));
    // The test's own client, and the pool's.
    Assert.That(Server.ConnectionCount, Is.EqualTo(2));
    await Task.WhenAll(connections.Select(async c =>
    {
      Assert.That(await c.ExecuteScalarAsync<long>("SELECT 1"), Is.EqualTo(1));
      await c.CloseAsync();
    }));
    Assert.That(Server.SessionCount, Is.EqualTo(before + 8));

    ZoneTreeSqlClientConnection.ClearPool(connections[0]);
    Assert.That(Server.SessionCount, Is.EqualTo(before));
    for (var i = 0; i < 100 && Server.ConnectionCount > 1; ++i)
      await Task.Delay(10);
    Assert.That(Server.ConnectionCount, Is.EqualTo(1), "the pool's connection closed with its last session");

    // A session in use when its pool is cleared ends when its connection closes.
    await using var open = Open();
    ZoneTreeSqlClientConnection.ClearAllPools();
    Assert.That(Server.SessionCount, Is.EqualTo(before + 1));
    await open.CloseAsync();
    Assert.That(Server.SessionCount, Is.EqualTo(before));
    await using var again = Open();
    Assert.That(again.ExecuteScalar<long>("SELECT 3"), Is.EqualTo(3));
  }

  [Test]
  public async Task ConnectionProperties()
  {
    await using var c = new ZoneTreeSqlClientConnection(ConnectionString);
    var changes = new List<string>();
    c.StateChange += (_, e) => changes.Add($"{e.OriginalState}>{e.CurrentState}");
    Assert.That(c.Database, Is.EqualTo("main"));
    Assert.That(c.DataSource, Is.EqualTo($"127.0.0.1:{Port}"));
    Assert.That(() => c.ServerVersion, Throws.InvalidOperationException);
    Assert.That(() => c.NativeSession, Throws.InvalidOperationException);
    Assert.That(() => c.CreateCommand().ExecuteScalar(), Throws.InvalidOperationException);
    await c.OpenAsync();
    await c.OpenAsync();
    Assert.That(c.State, Is.EqualTo(ConnectionState.Open));
    Assert.That(c.ServerVersion, Is.EqualTo(Client.EngineVersion));
    Assert.That(() => c.ConnectionString = "", Throws.InvalidOperationException);
    Assert.That(() => c.ChangeDatabase("other"), Throws.InstanceOf<NotSupportedException>());
    c.Close();
    c.Close();
    Assert.That(changes, Is.EqualTo(new[] { "Closed>Open", "Open>Closed" }));
    Assert.That(new ZoneTreeSqlClientConnection("Unix Socket=/run/zt.sock").DataSource, Is.EqualTo("/run/zt.sock"));
  }
}

/// <summary>The connection string builder, and <see cref="ZoneTreeSqlClientOptions.Parse"/>, which reads through it.</summary>
public sealed class ConnectionStringTests
{
  [Test]
  public void KeysMatchWithoutCaseAndSpacesAndAreWrittenCanonically()
  {
    var b = new ZoneTreeSqlClientConnectionStringBuilder(
        "host=db.example.com;PORT=1234;user id=ada;readonly=TRUE;pooling=false;MaxSessions=5;fetch size=4096;timeout=3;initial catalog=shop;applicationname=tool");
    Assert.That((b.Server, b.Port, b.User, b.ReadOnly, b.Pooling, b.MaxSessions, b.FetchSize, b.ConnectTimeout, b.Database, b.ApplicationName),
        Is.EqualTo(("db.example.com", 1234, "ada", true, false, 5, 4096, 3, "shop", "tool")));
    Assert.That(b.ConnectionString, Is.EqualTo(
        "Server=db.example.com;Port=1234;User=ada;Read Only=True;Pooling=False;Max Sessions=5;Fetch Size=4096;Connect Timeout=3;Database=shop;Application Name=tool"));
    Assert.That(b.ContainsKey("Data Source"), Is.True);
    Assert.That(b["data source"], Is.EqualTo("db.example.com"));
    Assert.That(b.ContainsKey("nope"), Is.False);
    Assert.That(b.Remove("username"), Is.True);
    Assert.That(b.User, Is.Null);

    var defaults = new ZoneTreeSqlClientConnectionStringBuilder();
    Assert.That((defaults.Server, defaults.Port, defaults.Pooling, defaults.MaxSessions, defaults.ConnectTimeout, defaults.FetchSize, defaults.ReadOnly),
        Is.EqualTo(((string)null, 9663, true, 100, 15, 0, false)));
    defaults.Port = 1;
    defaults.Pooling = false;
    Assert.That(defaults.ConnectionString, Is.EqualTo("Port=1;Pooling=False"));
  }

  [Test]
  public void UnknownKeysAndBadValuesThrow()
  {
    Assert.That(() => new ZoneTreeSqlClientConnectionStringBuilder("Server=a;Nope=1"), Throws.ArgumentException);
    Assert.That(() => new ZoneTreeSqlClientConnectionStringBuilder("Port=abc"), Throws.ArgumentException);
    Assert.That(() => new ZoneTreeSqlClientConnectionStringBuilder("Pooling=maybe"), Throws.ArgumentException);
    Assert.That(() => ZoneTreeSqlClientOptions.Parse("Nope=1"), Throws.ArgumentException);
    Assert.That(() => new ZoneTreeSqlClientConnection("Max Sessions=0").Open(), Throws.ArgumentException);
  }

  [Test]
  public void ParseReadsThroughTheBuilder()
  {
    var o = ZoneTreeSqlClientOptions.Parse("Server=db:1234;Database=shop;User=ada;Application Name=tool;Read Only=true;Fetch Size=10;Connect Timeout=3;Pooling=false;Max Sessions=7");
    Assert.That((o.Host, o.Port, o.Database, o.User, o.ApplicationName, o.ReadOnly, o.FetchBytes, o.ConnectTimeout),
        Is.EqualTo(("db", 1234, "shop", "ada", "tool", true, 10, TimeSpan.FromSeconds(3))));
    Assert.That(ZoneTreeSqlClientOptions.Parse("Server=db:1234;Port=99").Port, Is.EqualTo(99), "Port wins over the server's port");
    Assert.That(ZoneTreeSqlClientOptions.Parse("Server=[::1]:5000").Host, Is.EqualTo("::1"));
    Assert.That(ZoneTreeSqlClientOptions.Parse("Data Source=/run/zt.sock").UnixSocket, Is.EqualTo("/run/zt.sock"));
    Assert.That(ZoneTreeSqlClientOptions.Parse("Unix Socket=/run/zt.sock").UnixSocket, Is.EqualTo("/run/zt.sock"));
    var empty = ZoneTreeSqlClientOptions.Parse(null);
    Assert.That((empty.Host, empty.Port), Is.EqualTo(("localhost", 9663)));
  }
}
