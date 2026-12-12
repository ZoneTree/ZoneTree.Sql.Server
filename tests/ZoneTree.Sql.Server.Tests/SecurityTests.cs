using System.Net;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>SCRAM-SHA-256 users, roles per database, the restrictions they carry, and the server's caps.</summary>
public sealed class SecurityTests
{
  ZoneTreeSqlDatabase main;
  ZoneTreeSqlDatabase other;
  ZoneTreeSqlServer server;
  int port;

  [SetUp]
  public async Task Start()
  {
    main = ZoneTreeSqlDatabase.OpenInMemory();
    other = ZoneTreeSqlDatabase.OpenInMemory();
    using (var setup = main.OpenSession())
      setup.Execute("CREATE TABLE t (n INTEGER); INSERT INTO t VALUES (1)");
    var users = new ZoneTreeSqlUserList();
    users.Set(ZoneTreeSqlServerUser.Create("reader", "r-secret", new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Read }));
    users.Set(ZoneTreeSqlServerUser.Create("writer", "w-secret", new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Write }));
    users.Set(ZoneTreeSqlServerUser.Create("owner", "o-secret", new Dictionary<string, ZoneTreeSqlRole> { [ZoneTreeSqlServerUser.EveryDatabase] = ZoneTreeSqlRole.Owner }));
    users.Set(ZoneTreeSqlServerUser.Create("admin", "a-secret", null, isAdmin: true));
    var options = new ZoneTreeSqlServerOptions { Users = users, MaxQueryMemoryLimit = 64L << 20, MaxDegreeOfParallelism = 2 };
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.Databases["main"] = main;
    options.Databases["other"] = other;
    server = await ZoneTreeSqlServer.StartAsync(options);
    port = ((IPEndPoint)server.LocalEndPoints[0]).Port;
  }

  [TearDown]
  public async Task Stop()
  {
    ZoneTreeSqlClientConnection.ClearAllPools();
    await server.DisposeAsync();
    main.Dispose();
    other.Dispose();
  }

  ValueTask<ZoneTreeSqlClient> Connect(string user, string password) =>
      ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { Host = "127.0.0.1", Port = port, User = user, Password = password });

  [Test]
  public async Task TheRightPasswordConnects()
  {
    await using var client = await Connect("writer", "w-secret");
    await using var session = await client.OpenSessionAsync("main");
    Assert.That(await session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(1L));
  }

  [Test]
  public void AWrongPasswordOrAnUnknownUserIsRefusedAlike()
  {
    var wrong = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Connect("writer", "nope"));
    Assert.That(wrong.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    Assert.That(wrong.IsTransient, Is.False);
    var unknown = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Connect("nobody", "nope"));
    Assert.That(unknown.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    var anonymous = Assert.ThrowsAsync<ZoneTreeSqlException>(async () =>
        await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { Host = "127.0.0.1", Port = port }));
    Assert.That(anonymous.Code, Is.AnyOf(ZoneTreeSqlErrorCode.Perm, ZoneTreeSqlErrorCode.Connection));
  }

  [Test]
  public async Task FailedLoginsBackOffPerUser()
  {
    // Two wrong guesses at writer: its next attempt waits its turn, the right password too; reader's does not.
    for (var i = 0; i < 2; ++i)
      Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Connect("writer", "guess" + i));
    var watch = System.Diagnostics.Stopwatch.StartNew();
    await using (await Connect("reader", "r-secret"))
      Assert.That(watch.Elapsed, Is.LessThan(LoginBackoff.FirstDelay), "Another user's login does not wait.");
    watch.Restart();
    await using (await Connect("writer", "w-secret"))
      Assert.That(watch.Elapsed, Is.GreaterThanOrEqualTo(LoginBackoff.Delay(2) * 0.8), "The right password waits its turn too.");
    // The success cleared writer's failures.
    watch.Restart();
    await using (await Connect("writer", "w-secret"))
      Assert.That(watch.Elapsed, Is.LessThan(LoginBackoff.FirstDelay));
  }

  [Test]
  public async Task AUserWithoutARoleCannotOpenTheDatabase()
  {
    await using var client = await Connect("writer", "w-secret");
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.OpenSessionAsync("other"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    Assert.That(e.Message, Does.Contain("no access"));
  }

  [Test]
  public async Task AReaderReadsAndCannotWriteOrUnlockItself()
  {
    await using var client = await Connect("reader", "r-secret");
    await using var session = await client.OpenSessionAsync("main");
    Assert.That(await session.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(1L));
    var write = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("INSERT INTO t VALUES (2)"));
    Assert.That(write.Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    var unlock = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("PRAGMA query_only = 0"));
    Assert.That(unlock.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Auth));
  }

  [Test]
  public async Task AWriterCannotReachFilesOrDatabaseSettings()
  {
    await using var client = await Connect("writer", "w-secret");
    await using var session = await client.OpenSessionAsync("main");
    Assert.That(await session.ExecuteAsync("INSERT INTO t VALUES (2)"), Is.EqualTo(1));
    var file = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("VACUUM INTO 'copy.ztdb'"));
    Assert.That(file.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Auth));
    var setting = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("PRAGMA write_concurrency = serialized"));
    Assert.That(setting.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Auth));
    // Reading the setting is fine.
    Assert.That(await session.ExecuteScalarAsync("PRAGMA write_concurrency"), Is.EqualTo("optimistic"));
    // A checkpoint is the whole database's: an owner's.
    var checkpoint = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("PRAGMA wal_checkpoint"));
    Assert.That(checkpoint.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Auth));
  }

  [Test]
  public async Task AnOwnerChangesDatabaseSettingsButReachesNoFiles()
  {
    await using var client = await Connect("owner", "o-secret");
    await using var session = await client.OpenSessionAsync("other");
    await session.ExecuteAsync("PRAGMA write_concurrency = serialized");
    await session.ExecuteAsync("PRAGMA write_concurrency = optimistic");
    Assert.That(await session.ExecuteScalarAsync("PRAGMA wal_checkpoint(FULL)"), Is.EqualTo(0L), "busy 0: the checkpoint ran.");
    var file = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("VACUUM INTO 'copy.ztdb'"));
    Assert.That(file.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Auth));
  }

  [Test]
  public async Task TheServersCapsHoldForEveryRole()
  {
    await using var client = await Connect("admin", "a-secret");
    await using var session = await client.OpenSessionAsync("main");
    var unlimited = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("PRAGMA query_memory_limit = 0"));
    Assert.That(unlimited.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Auth));
    var threads = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("PRAGMA threads = 15"));
    Assert.That(threads.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Auth));
    await session.ExecuteAsync("PRAGMA threads = 1");
  }

  [Test]
  public async Task APooledSessionIsResetForItsNextUser()
  {
    var connectionString = $"Server=127.0.0.1;Port={port};Database=main;User=writer;Password=w-secret;Max Sessions=1";
    await using (var first = new ZoneTreeSqlClientConnection(connectionString))
    {
      await first.OpenAsync();
      using var create = first.CreateCommand();
      create.CommandText = "CREATE TEMP TABLE scratch (x INTEGER); PRAGMA case_sensitive_like = 1";
      await create.ExecuteNonQueryAsync();
    }
    await using var second = new ZoneTreeSqlClientConnection(connectionString);
    await second.OpenAsync();
    using var probe = second.CreateCommand();
    probe.CommandText = "SELECT count(*) FROM sqlite_temp_schema";
    Assert.That(await probe.ExecuteScalarAsync(), Is.EqualTo(0L), "The TEMP table of the session's last user is gone.");
    probe.CommandText = "PRAGMA case_sensitive_like";
    Assert.That(await probe.ExecuteScalarAsync(), Is.EqualTo(0L).Or.EqualTo(false), "Settings are the database's again.");
  }

  [Test]
  public void AServerWithoutUsersStaysOffTheNetwork()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    var options = new ZoneTreeSqlServerOptions();
    options.EndPoints.Add(new IPEndPoint(IPAddress.Any, 0));
    options.Databases["main"] = database;
    var e = Assert.ThrowsAsync<ArgumentException>(async () => await ZoneTreeSqlServer.StartAsync(options));
    Assert.That(e.Message, Does.Contain("full access"));
  }
}
