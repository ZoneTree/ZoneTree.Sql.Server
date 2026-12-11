using System.Net;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>A host's user store that fails.</summary>
public sealed class UserStoreFailureTests
{
  sealed class FailingStore(ZoneTreeSqlServerUser user) : IZoneTreeSqlUserStore
  {
    public volatile bool Fail;

    public ValueTask<ZoneTreeSqlServerUser> FindAsync(string name, CancellationToken cancellationToken) =>
        Fail ? throw new IOException("the user store is unreachable") : ValueTask.FromResult(name == user.Name ? user : null);
  }

  [Test]
  public async Task AFailingUserStoreFailsTheSessionOpenItself()
  {
    var store = new FailingStore(ZoneTreeSqlServerUser.Create("ada", "ada-secret", new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Write }));
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    var options = new ZoneTreeSqlServerOptions { Users = store };
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.Databases["main"] = database;
    await using var server = await ZoneTreeSqlServer.StartAsync(options);
    await using var client = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
    {
      Host = "127.0.0.1",
      Port = ((IPEndPoint)server.LocalEndPoints[0]).Port,
      User = "ada",
      Password = "ada-secret",
    });
    store.Fail = true;
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.OpenSessionAsync("main"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Internal));
    Assert.That(e.Message, Does.Contain("unreachable"));
    // The connection goes on once the store answers again.
    store.Fail = false;
    await using var session = await client.OpenSessionAsync("main");
    Assert.That(await session.ExecuteScalarAsync("SELECT 1"), Is.EqualTo(1L));
  }
}
