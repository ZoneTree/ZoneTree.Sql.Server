using System.Collections.Concurrent;
using System.Net;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// The administration operations end to end: databases and users through the host's administration, sessions,
/// kill and drain through the server's own.
/// </summary>
public sealed class AdministrationTests
{
  // A long statement that only an interrupt stops.
  const string Endless = "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 1000000000000) SELECT count(*) FROM c";

  TestAdministration host;
  ZoneTreeSqlDatabase main;
  ZoneTreeSqlServer server;
  int port;
  // Holds wait_for(), so a test decides when a statement finishes.
  SemaphoreSlim release;
  int waiting;

  [SetUp]
  public async Task Start()
  {
    release = new SemaphoreSlim(0);
    waiting = 0;
    main = ZoneTreeSqlDatabase.OpenInMemory();
    main.CreateFunction("wait_for", 1, SqlType.Integer, arguments =>
    {
      Interlocked.Increment(ref waiting);
      release.Wait();
      return arguments[0];
    }, deterministic: false);
    using (var setup = main.OpenSession())
      setup.Execute("CREATE TABLE t (n INTEGER); INSERT INTO t VALUES (1)");
    host = new TestAdministration();
    host.Users[Admin] = ZoneTreeSqlServerUser.Create(Admin, AdminPassword, null, isAdmin: true);
    var options = new ZoneTreeSqlServerOptions { Users = host, Administration = host, DrainTimeout = TimeSpan.FromSeconds(30) };
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.Databases["main"] = main;
    server = await ZoneTreeSqlServer.StartAsync(options);
    port = ((IPEndPoint)server.LocalEndPoints[0]).Port;
  }

  [TearDown]
  public async Task Stop()
  {
    // Lets any statement still held finish.
    release.Release(1000);
    ZoneTreeSqlClientConnection.ClearAllPools();
    await server.DisposeAsync();
    host.Dispose();
    main.Dispose();
    release.Dispose();
  }

  const string Admin = "root";
  const string AdminPassword = "root-secret";

  ValueTask<ZoneTreeSqlClient> Connect(string user, string password, string application = null) =>
      ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
      {
        Host = "127.0.0.1",
        Port = port,
        User = user,
        Password = password,
        ApplicationName = application,
      });

  ValueTask<ZoneTreeSqlClient> ConnectAdmin() => Connect(Admin, AdminPassword);

  static async Task Until(Func<Task<bool>> condition, string what)
  {
    var deadline = DateTime.UtcNow.AddSeconds(15);
    while (!await condition())
    {
      if (DateTime.UtcNow > deadline)
        Assert.Fail($"Timed out waiting until {what}.");
      await Task.Delay(10);
    }
  }

  static async Task<ZoneTreeSqlClientSessionInfo> Find(ZoneTreeSqlClient admin, long id) =>
      (await admin.Admin.ListSessionsAsync()).FirstOrDefault(s => s.Id == id);

  [Test]
  public async Task AnAdministratorCreatesADatabaseAndAUserWhoWorksInIt()
  {
    await using var admin = await ConnectAdmin();
    await admin.Admin.CreateDatabaseAsync("shop");
    await admin.Admin.SetUserAsync("ada", "ada-secret", isAdmin: false, new Dictionary<string, ZoneTreeSqlClientRole> { ["shop"] = ZoneTreeSqlClientRole.Write });

    var databases = await admin.Admin.ListDatabasesAsync();
    Assert.That(databases.Select(d => d.Name), Is.EqualTo(new[] { "main", "shop" }));
    var users = await admin.Admin.ListUsersAsync();
    Assert.That(users.Select(u => u.Name), Is.EqualTo(new[] { "ada", Admin }));
    var ada = users[0];
    Assert.That(ada.IsAdmin, Is.False);
    Assert.That(ada.Roles, Is.EqualTo(new Dictionary<string, ZoneTreeSqlClientRole> { ["shop"] = ZoneTreeSqlClientRole.Write }));
    Assert.That(users[1].IsAdmin, Is.True);
    Assert.That(host.Created, Is.EqualTo(new[] { ("shop", false) }));

    await using var client = await Connect("ada", "ada-secret");
    await using (var session = await client.OpenSessionAsync("shop"))
    {
      await session.ExecuteAsync("CREATE TABLE products (name TEXT, price DECIMAL)");
      await session.ExecuteAsync("INSERT INTO products VALUES (?1, ?2)", "Keyboard", 49.90m);
      Assert.That(await session.ExecuteScalarAsync("SELECT name FROM products"), Is.EqualTo("Keyboard"));
      Assert.That((await admin.Admin.ListDatabasesAsync()).Single(d => d.Name == "shop").Sessions, Is.EqualTo(1));
    }
    var refused = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.OpenSessionAsync("main"));
    Assert.That(refused.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm));

    // A role changes without the password: the user keeps its credential.
    await admin.Admin.SetUserAsync("ada", null, isAdmin: false, new Dictionary<string, ZoneTreeSqlClientRole>
    {
      ["shop"] = ZoneTreeSqlClientRole.Read,
      ["main"] = ZoneTreeSqlClientRole.Read,
    });
    await using var again = await Connect("ada", "ada-secret");
    await using var reader = await again.OpenSessionAsync("shop");
    var write = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await reader.ExecuteAsync("INSERT INTO products VALUES ('Mouse', 9)"));
    Assert.That(write.Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    await using var mainSession = await again.OpenSessionAsync("main");
    Assert.That(await mainSession.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(1L));

    var exists = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.CreateDatabaseAsync("SHOP"));
    Assert.That(exists.Message, Does.Contain("already"));
    var badName = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.CreateDatabaseAsync("../etc"));
    Assert.That(badName.Message, Does.Contain("not a database name"));
    var noUser = Assert.ThrowsAsync<ZoneTreeSqlException>(async () =>
        await admin.Admin.SetUserAsync("nobody", null, false, new Dictionary<string, ZoneTreeSqlClientRole>()));
    Assert.That(noUser.Message, Does.Contain("needs a password"));
  }

  [Test]
  public async Task ANonAdministratorIsRefused()
  {
    host.Users["ada"] = ZoneTreeSqlServerUser.Create("ada", "ada-secret", new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Owner });
    await using var client = await Connect("ada", "ada-secret");
    var operations = new Func<ValueTask>[]
    {
      async () => await client.Admin.ListDatabasesAsync(),
      () => client.Admin.CreateDatabaseAsync("shop"),
      () => client.Admin.DropDatabaseAsync("main"),
      async () => await client.Admin.ListUsersAsync(),
      () => client.Admin.SetUserAsync("ada", "new", isAdmin: true, null),
      () => client.Admin.RemoveUserAsync(Admin),
      async () => await client.Admin.ListSessionsAsync(),
      () => client.Admin.KillSessionAsync(1),
      async () => await client.Admin.DrainAsync(),
    };
    foreach (var operation in operations)
    {
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await operation());
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Auth));
      Assert.That(e.Message, Does.Contain("not an administrator"));
    }
    Assert.That(server.IsDraining, Is.False);
    Assert.That(host.Users["ada"].IsAdmin, Is.False);
    // The user still works in its database.
    await using var session = await client.OpenSessionAsync("main");
    Assert.That(await session.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(1L));
  }

  [Test]
  public async Task DroppingADatabaseEndsItsSessions()
  {
    await using var admin = await ConnectAdmin();
    await admin.Admin.CreateDatabaseAsync("shop", singleFile: true);
    await admin.Admin.SetUserAsync("ada", "ada-secret", false, new Dictionary<string, ZoneTreeSqlClientRole> { ["shop"] = ZoneTreeSqlClientRole.Owner });
    await using var client = await Connect("ada", "ada-secret");
    var session = await client.OpenSessionAsync("shop");
    await session.ExecuteAsync("CREATE TABLE x (n INTEGER)");
    await session.BeginTransactionAsync();
    await session.ExecuteAsync("INSERT INTO x VALUES (1)");
    var other = await client.OpenSessionAsync("shop");

    await admin.Admin.DropDatabaseAsync("SHOP");
    Assert.That(host.Dropped, Is.EqualTo(new[] { "shop" }), "The host dropped it by the name it was served by.");
    Assert.That((await admin.Admin.ListDatabasesAsync()).Select(d => d.Name), Is.EqualTo(new[] { "main" }));
    var ended = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("INSERT INTO x VALUES (2)"));
    Assert.That(ended.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    Assert.That(ended.Message, Does.Contain("database 'shop' was dropped"));
    ended = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await other.ExecuteScalarAsync("SELECT 1"));
    Assert.That(ended.Message, Does.Contain("was dropped"));
    var gone = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.OpenSessionAsync("shop"));
    Assert.That(gone.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    var unknown = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.DropDatabaseAsync("shop"));
    Assert.That(unknown.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    await session.DisposeAsync();
    await other.DisposeAsync();
    Assert.That(server.SessionCount, Is.Zero);
  }

  [Test]
  public async Task ADatabaseTakenOfflineEndsItsSessionsAndOpensNoneUntilItIsOnline()
  {
    await using var admin = await ConnectAdmin();
    await admin.Admin.CreateDatabaseAsync("shop");
    await admin.Admin.SetUserAsync("ada", "ada-secret", false, new Dictionary<string, ZoneTreeSqlClientRole> { ["shop"] = ZoneTreeSqlClientRole.Owner });
    await using var client = await Connect("ada", "ada-secret");
    var session = await client.OpenSessionAsync("shop");
    await session.ExecuteAsync("CREATE TABLE x (n INTEGER); INSERT INTO x VALUES (1)");
    await session.BeginTransactionAsync();
    await session.ExecuteAsync("INSERT INTO x VALUES (2)");

    await admin.Admin.TakeDatabaseOfflineAsync("SHOP");
    Assert.That(host.TakenOffline, Is.EqualTo(new[] { "shop" }), "By the name it was served by.");
    Assert.That(await admin.Admin.ListDatabasesAsync(),
        Is.EqualTo(new[] { new ZoneTreeSqlClientDatabaseInfo("main", 0), new ZoneTreeSqlClientDatabaseInfo("shop", 0, IsOffline: true) }));
    var ended = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("INSERT INTO x VALUES (3)"));
    Assert.That((ended.Code, ended.Message), Is.EqualTo((ZoneTreeSqlErrorCode.Connection, "The session was ended: its database 'shop' was taken offline.")));
    await session.DisposeAsync();

    // No one opens it, an administrator included, and nothing else uses it.
    const string offline = "The database 'shop' is offline.";
    foreach (var refused in new Func<Task>[]
    {
      async () => await client.OpenSessionAsync("shop"),
      async () => await admin.OpenSessionAsync("Shop"),
      async () => await admin.Admin.BackupDatabaseAsync("shop"),
    })
    {
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(refused);
      Assert.That((e.Code, e.Message), Is.EqualTo((ZoneTreeSqlErrorCode.CantOpen, offline)));
    }
    var taken = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.CreateDatabaseAsync("shop"));
    Assert.That(taken.Message, Is.EqualTo("The server has a database named 'shop' already, which is offline."));
    await admin.Admin.TakeDatabaseOfflineAsync("shop");
    Assert.That(host.TakenOffline, Has.Count.EqualTo(1), "Offline already: nothing done.");

    // A host that cannot open it leaves it offline.
    host.OfflineFailure = new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, "its files are gone");
    var failed = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.BringDatabaseOnlineAsync("shop"));
    Assert.That(failed.Message, Does.Contain("its files are gone"));
    Assert.That((await admin.Admin.ListDatabasesAsync()).Single(d => d.Name == "shop").IsOffline, Is.True);
    host.OfflineFailure = null;

    await admin.Admin.BringDatabaseOnlineAsync("Shop");
    await admin.Admin.BringDatabaseOnlineAsync("shop");
    Assert.That((await admin.Admin.ListDatabasesAsync()).Single(d => d.Name == "shop").IsOffline, Is.False);
    await using (var again = await client.OpenSessionAsync("shop"))
      Assert.That(await again.ExecuteScalarAsync("SELECT group_concat(n) FROM x"), Is.EqualTo("1"), "The open transaction rolled back; the role stayed.");

    foreach (var unknown in new Func<Task>[]
    {
      async () => await admin.Admin.TakeDatabaseOfflineAsync("nowhere"),
      async () => await admin.Admin.BringDatabaseOnlineAsync("nowhere"),
    })
    {
      Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(unknown).Message, Is.EqualTo("The server has no database named 'nowhere'."));
    }
  }

  [Test]
  public async Task AHostThatCannotTakeADatabaseOfflineKeepsItServed()
  {
    await using var admin = await ConnectAdmin();
    await using var session = await admin.OpenSessionAsync("main");
    host.KeepsDatabasesOffline = false;
    var refused = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.TakeDatabaseOfflineAsync("main"));
    Assert.That(refused.Message, Does.Contain("keeps no databases offline"));
    Assert.That(await session.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(1L), "Refused before any session ends.");

    host.KeepsDatabasesOffline = true;
    host.OfflineFailure = new ZoneTreeSqlException(ZoneTreeSqlErrorCode.IoErr, "the disk is full");
    var failed = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.TakeDatabaseOfflineAsync("main"));
    Assert.That(failed.Message, Does.Contain("the disk is full"));
    Assert.That(await admin.Admin.ListDatabasesAsync(), Is.EqualTo(new[] { new ZoneTreeSqlClientDatabaseInfo("main", 0) }));
    await using var again = await admin.OpenSessionAsync("main");
    Assert.That(await again.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(1L), "Served again.");
  }

  [TestCase("kill")]
  [TestCase("disconnect")]
  public async Task OfflineWaitsForASessionThatIsStillEnding(string how)
  {
    await using var admin = await ConnectAdmin();
    var client = await ConnectAdmin();
    var session = await client.OpenSessionAsync("main");
    await session.BeginTransactionAsync();
    await session.ExecuteAsync("INSERT INTO t VALUES (2)");
    var held = Task.Run(async () => await session.ExecuteScalarAsync("SELECT wait_for(1)"));
    await Until(() => Task.FromResult(Volatile.Read(ref waiting) == 1), "the statement runs");

    // Its statement runs on, as no interrupt stops wait_for, and its transaction is open until it returns.
    await using var other = await ConnectAdmin();
    var end = how == "kill" ? other.Admin.KillSessionAsync(session.Id).AsTask() : client.DisposeAsync().AsTask();
    await Task.Delay(200);
    var offline = admin.Admin.TakeDatabaseOfflineAsync("main").AsTask();
    await Until(async () => (await other.Admin.ListDatabasesAsync()).Single().IsOffline, "the server stops serving it");
    await Task.Delay(200);
    Assert.That(host.TakenOffline, Is.Empty, "The host closes it once no statement uses it.");
    Assert.That(offline.IsCompleted, Is.False);

    release.Release();
    await offline.WaitAsync(TimeSpan.FromSeconds(10));
    Assert.That(host.TakenOffline, Is.EqualTo(new[] { "main" }));
    Assert.CatchAsync(async () => await held);
    await end.WaitAsync(TimeSpan.FromSeconds(10));
    await client.DisposeAsync();
  }

  [Test]
  public async Task ADatabaseChangingItsStateIsAlwaysOneOfTheServers()
  {
    await using var admin = await ConnectAdmin();
    await admin.Admin.CreateDatabaseAsync("shop");
    var core = server.Core;
    using var stop = new CancellationTokenSource();
    var toggle = Task.Run(async () =>
    {
      for (var i = 0; i < 20_000; ++i)
      {
        await core.Admin.TakeDatabaseOfflineAsync("shop", null, default);
        await core.Admin.BringDatabaseOnlineAsync("shop", default);
      }
      await stop.CancelAsync();
    });
    while (!stop.IsCancellationRequested)
    {
      Assert.That(core.FindDatabase(null, out _), Is.Null, "Two databases: a session that names none must not land in either.");
      Assert.That(core.Admin.ListDatabases(), Has.Length.EqualTo(2));
    }
    await toggle;
  }

  [Test]
  public async Task AnOfflineDatabaseStillCountsWhenASessionNamesNone()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    var options = new ZoneTreeSqlServerOptions();
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.Databases["only"] = database;
    options.OfflineDatabases.Add("old");
    await using var open = await ZoneTreeSqlServer.StartAsync(options);
    await using var client = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { Host = "127.0.0.1", Port = ((IPEndPoint)open.LocalEndPoints[0]).Port });
    Assert.That((await client.Admin.ListDatabasesAsync()).Select(d => (d.Name, d.IsOffline)), Is.EqualTo(new[] { ("old", true), ("only", false) }));
    // The session might mean the offline one: it must not land in the other.
    var none = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.OpenSessionAsync());
    Assert.That(none.Message, Is.EqualTo("The server has no default database."));
    var old = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.OpenSessionAsync("old"));
    Assert.That(old.Message, Is.EqualTo("The database 'old' is offline."));
    await using var session = await client.OpenSessionAsync("only");
    Assert.That(await session.ExecuteScalarAsync("SELECT 1"), Is.EqualTo(1L));
  }

  [Test]
  public async Task SessionsAreListedAndKilled()
  {
    await using var admin = await ConnectAdmin();
    await using var client = await Connect(Admin, AdminPassword, application: "reporting");
    var idle = await client.OpenSessionAsync("main");
    await idle.BeginTransactionAsync();
    await idle.ExecuteAsync("INSERT INTO t VALUES (2)");
    await using var reading = await client.OpenSessionAsync("main", readOnly: true);
    using (var fill = main.OpenSession())
    {
      fill.Execute(s =>
      {
        using var insert = s.Prepare("INSERT INTO t VALUES (?1)");
        for (var i = 1; i <= 5000; ++i)
        {
          insert.Reset();
          insert.Bind(1, i);
          insert.Execute();
        }
      });
    }
    reading.FetchBytes = 64;
    var cursor = reading.Prepare("SELECT n FROM t");
    Assert.That(await cursor.StepAsync(), Is.True);

    var sessions = await admin.Admin.ListSessionsAsync();
    Assert.That(sessions.Select(s => s.Id), Is.EqualTo(new[] { idle.Id, reading.Id }));
    var info = sessions[0];
    Assert.That(info.User, Is.EqualTo(Admin));
    Assert.That(info.Database, Is.EqualTo("main"));
    Assert.That(info.ApplicationName, Is.EqualTo("reporting"));
    Assert.That(info.ClientAddress, Does.StartWith("127.0.0.1:"), "The client's address and port.");
    Assert.That(info.InTransaction, Is.True);
    Assert.That(info.TransactionAge, Is.Not.Null);
    Assert.That(info.ReadOnly, Is.False);
    Assert.That(info.Statement, Is.Null);
    Assert.That(info.StatementDuration, Is.Null);
    Assert.That(info.OpenCursors, Is.Zero);
    Assert.That(sessions[1].ReadOnly, Is.True);
    Assert.That(sessions[1].InTransaction, Is.False);
    Assert.That(sessions[1].TransactionAge, Is.Null);
    Assert.That(sessions[1].OpenCursors, Is.EqualTo(1));

    // A running statement shows, and kill interrupts it.
    var busy = await client.OpenSessionAsync("main");
    var running = Task.Run(async () => await busy.ExecuteScalarAsync(Endless));
    await Until(async () => (await Find(admin, busy.Id))?.Statement == Endless, "the statement runs");
    Assert.That((await Find(admin, busy.Id)).StatementDuration, Is.Not.Null);
    await admin.Admin.KillSessionAsync(busy.Id);
    var killed = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await running);
    Assert.That(killed.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    Assert.That(killed.Message, Does.Contain("an administrator ended it"));
    Assert.That(await Find(admin, busy.Id), Is.Null);

    // An idle session learns at its next request; its transaction rolled back.
    await admin.Admin.KillSessionAsync(idle.Id);
    var next = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await idle.ExecuteAsync("COMMIT"));
    Assert.That(next.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    using (var check = main.OpenSession())
      Assert.That(check.ExecuteScalar("SELECT count(*) FROM t WHERE n = 2"), Is.EqualTo(1L), "Only the row the fill inserted.");
    var unknown = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.KillSessionAsync(idle.Id));
    Assert.That(unknown.Message, Does.Contain("no session"));
    await idle.DisposeAsync();
    await busy.DisposeAsync();

    // The cursor's session was not touched.
    Assert.That(await cursor.StepAsync(), Is.True);
    await cursor.ResetAsync();
  }

  [Test]
  public async Task AKilledPooledSessionIsNotReused()
  {
    await using var admin = await ConnectAdmin();
    var connectionString = $"Server=127.0.0.1;Port={port};Database=main;User={Admin};Password={AdminPassword};Max Sessions=1";
    long id;
    await using (var connection = new ZoneTreeSqlClientConnection(connectionString))
    {
      await connection.OpenAsync();
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT count(*) FROM t";
      Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(1L));
      id = (await admin.Admin.ListSessionsAsync()).Single().Id;
      await admin.Admin.KillSessionAsync(id);
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await command.ExecuteScalarAsync());
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    }
    await using (var connection = new ZoneTreeSqlClientConnection(connectionString))
    {
      await connection.OpenAsync();
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT count(*) FROM t";
      Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(1L), "The pool opened a new session.");
      Assert.That((await admin.Admin.ListSessionsAsync()).Single().Id, Is.Not.EqualTo(id));
    }
  }

  [Test]
  public async Task ADrainLetsARunningStatementFinishAndRefusesNewSessions()
  {
    await using var admin = await ConnectAdmin();
    await using var client = await ConnectAdmin();
    var working = await client.OpenSessionAsync("main");
    var idle = await client.OpenSessionAsync("main");
    var transaction = await client.OpenSessionAsync("main");
    await transaction.BeginTransactionAsync();
    await transaction.ExecuteAsync("INSERT INTO t VALUES (3)");

    var running = Task.Run(async () => await working.ExecuteScalarAsync("SELECT wait_for(42)"));
    await Until(() => Task.FromResult(Volatile.Read(ref waiting) == 1), "the statement runs");
    var drain = admin.Admin.DrainAsync(TimeSpan.FromSeconds(30)).AsTask();
    await Until(() => Task.FromResult(server.IsDraining), "the drain starts");

    var refused = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.OpenSessionAsync("main"));
    Assert.That(refused.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    Assert.That(refused.Message, Does.Contain("shutting down"));
    // The listening socket closed: a new connection is refused at once, and clients can go elsewhere.
    var notListening = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await ConnectAdmin());
    Assert.That(notListening.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    var ended = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await idle.ExecuteScalarAsync("SELECT 1"));
    Assert.That(ended.Message, Does.Contain("the server is shutting down"));
    // A transaction finishes.
    await transaction.ExecuteAsync("INSERT INTO t VALUES (4)");
    await transaction.CommitAsync();
    Assert.That(drain.IsCompleted, Is.False, "The running statement holds the drain.");

    release.Release();
    Assert.That(await running, Is.EqualTo(42L), "The running statement finished.");
    Assert.That(await drain, Is.EqualTo(0), "The server's answer: nothing was interrupted.");
    await server.Drained;
    Assert.That(await server.DrainAsync(), Is.Zero, "Nothing was interrupted.");
    Assert.That(server.SessionCount, Is.Zero);
    var after = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await working.ExecuteScalarAsync("SELECT 1"));
    Assert.That(after.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    using var check = main.OpenSession();
    Assert.That(check.ExecuteScalar("SELECT count(*) FROM t WHERE n IN (3, 4)"), Is.EqualTo(2L), "The transaction committed.");
    await working.DisposeAsync();
    await idle.DisposeAsync();
    await transaction.DisposeAsync();
  }

  [Test]
  public async Task ADrainRollsBackWhatOutlastsItsTimeout()
  {
    await using var client = await ConnectAdmin();
    var transaction = await client.OpenSessionAsync("main");
    await transaction.BeginTransactionAsync();
    await transaction.ExecuteAsync("INSERT INTO t VALUES (5)");
    var busy = await client.OpenSessionAsync("main");
    var running = Task.Run(async () => await busy.ExecuteScalarAsync(Endless));
    await using var admin = await ConnectAdmin();
    await Until(async () => (await Find(admin, busy.Id))?.Statement != null, "the statement runs");

    Assert.That(await server.DrainAsync(TimeSpan.FromMilliseconds(200)), Is.EqualTo(2));
    var interrupted = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await running);
    Assert.That(interrupted.Message, Does.Contain("shutting down"));
    var rolledBack = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await transaction.CommitAsync());
    Assert.That(rolledBack.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    using var check = main.OpenSession();
    Assert.That(check.ExecuteScalar("SELECT count(*) FROM t WHERE n = 5"), Is.Zero);
    await transaction.DisposeAsync();
    await busy.DisposeAsync();
  }

  [Test]
  public async Task ABackupRunsBesideOtherOperationsAndKeepsItsDatabase()
  {
    await using var admin = await ConnectAdmin();
    var refused = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.BackupDatabaseAsync("main"));
    Assert.That(refused.Message, Does.Contain("keeps no backups"));

    var release = new TaskCompletionSource();
    host.Backup = async (database, token) =>
    {
      Assert.That(database, Is.SameAs(main));
      await release.Task.WaitAsync(token);
      return "/backups/nightly.ztdb";
    };
    // By the name the database is served by.
    var running = admin.Admin.BackupDatabaseAsync("MAIN", "nightly", singleFile: true).AsTask();
    await Until(() => Task.FromResult(!host.Backups.IsEmpty), "the backup starts");
    Assert.That(host.Backups.Single(), Is.EqualTo(("main", "nightly", (bool?)true)));

    // Other operations go on meanwhile, and the database is not dropped under the backup.
    await using var other = await ConnectAdmin();
    await other.Admin.CreateDatabaseAsync("shop");
    var busy = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await other.Admin.DropDatabaseAsync("main"));
    Assert.That(busy.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
    busy = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await other.Admin.TakeDatabaseOfflineAsync("main"));
    Assert.That((busy.Code, busy.Message), Is.EqualTo((ZoneTreeSqlErrorCode.Busy, "A backup of the database 'main' is running: take it offline once the backup is done.")));
    Assert.That(running.IsCompleted, Is.False);
    release.SetResult();
    Assert.That(await running, Is.EqualTo("/backups/nightly.ztdb"));

    var missing = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.BackupDatabaseAsync("nowhere"));
    Assert.That(missing.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    var badName = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.BackupDatabaseAsync("main", "../escape"));
    Assert.That(badName.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Error));
    Assert.That(host.Backups, Has.Count.EqualTo(1), "Refused before the host is asked.");
    // The backup is over: the database can go.
    await other.Admin.DropDatabaseAsync("main");
  }

  [Test]
  public async Task CancellingABackupStopsItOnTheServer()
  {
    var stopped = new TaskCompletionSource();
    host.Backup = async (_, token) =>
    {
      try
      {
        await Task.Delay(Timeout.Infinite, token);
      }
      finally
      {
        stopped.TrySetResult();
      }
      return null;
    };
    await using var admin = await ConnectAdmin();
    using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
      Assert.CatchAsync(async () => await admin.Admin.BackupDatabaseAsync("main", cancellationToken: cancel.Token));
    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await Until(async () =>
    {
      try
      {
        await admin.Admin.DropDatabaseAsync("main");
        return true;
      }
      catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Busy)
      {
        return false;
      }
    }, "the backup lets go of its database");
  }

  [Test]
  public async Task RemovingAUserEndsItsSessions()
  {
    await using var admin = await ConnectAdmin();
    await admin.Admin.SetUserAsync("ada", "ada-secret", false, new Dictionary<string, ZoneTreeSqlClientRole> { ["*"] = ZoneTreeSqlClientRole.Write });
    await using var client = await Connect("ada", "ada-secret");
    var session = await client.OpenSessionAsync("main");
    await admin.Admin.RemoveUserAsync("ada");
    var ended = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteScalarAsync("SELECT 1"));
    Assert.That(ended.Message, Does.Contain("its user was removed"));
    var refused = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.OpenSessionAsync("main"));
    Assert.That(refused.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    var missing = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.RemoveUserAsync("ada"));
    Assert.That(missing.Message, Does.Contain("no user named 'ada'"));
    await session.DisposeAsync();
  }

  [Test]
  public async Task WithoutUsersEveryConnectionAdministersAndWithoutAHostDatabasesStayAsTheyAre()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    var options = new ZoneTreeSqlServerOptions();
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.Databases["only"] = database;
    await using var open = await ZoneTreeSqlServer.StartAsync(options);
    await using var client = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { Host = "127.0.0.1", Port = ((IPEndPoint)open.LocalEndPoints[0]).Port });
    await using var session = await client.OpenSessionAsync();
    Assert.That((await client.Admin.ListSessionsAsync()).Single().Id, Is.EqualTo(session.Id));
    Assert.That((await client.Admin.ListDatabasesAsync()).Single(), Is.EqualTo(new ZoneTreeSqlClientDatabaseInfo("only", 1)));
    var create = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.Admin.CreateDatabaseAsync("more"));
    Assert.That(create.Message, Does.Contain("no administration"));
    var users = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.Admin.ListUsersAsync());
    Assert.That(users.Message, Does.Contain("no administration"));

    // The host may change its databases while the server runs.
    using var added = ZoneTreeSqlDatabase.OpenInMemory();
    options.Databases["added"] = added;
    await using var second = await client.OpenSessionAsync("added");
    Assert.That(await second.ExecuteScalarAsync("SELECT 7"), Is.EqualTo(7L));
  }

  [Test]
  public async Task AServerStartsWithNoDatabaseWhenItsHostCreatesThem()
  {
    using var administration = new TestAdministration();
    var options = new ZoneTreeSqlServerOptions { Administration = administration };
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    await using var empty = await ZoneTreeSqlServer.StartAsync(options);
    await using var client = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { Host = "127.0.0.1", Port = ((IPEndPoint)empty.LocalEndPoints[0]).Port });
    var none = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.OpenSessionAsync());
    Assert.That(none.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    await client.Admin.CreateDatabaseAsync("first");
    await using var session = await client.OpenSessionAsync();
    Assert.That(await session.ExecuteScalarAsync("SELECT 1"), Is.EqualTo(1L), "The only database is the default.");
  }

  [Test]
  public async Task AListeningSocketIsServedAsAServiceManagerHandsIt()
  {
    var directory = Directory.CreateTempSubdirectory("zt-");
    try
    {
      var path = Path.Combine(directory.FullName, "s.sock");
      var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
      socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
      socket.Listen();
      using var database = ZoneTreeSqlDatabase.OpenInMemory();
      var options = new ZoneTreeSqlServerOptions();
      options.ListenSockets.Add(socket);
      options.Databases["main"] = database;
      await using var activated = await ZoneTreeSqlServer.StartAsync(options);
      await using var client = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { UnixSocket = path });
      await using var session = await client.OpenSessionAsync();
      Assert.That(await session.ExecuteScalarAsync("SELECT 40 + 2"), Is.EqualTo(42L));
    }
    finally
    {
      directory.Delete(recursive: true);
    }
  }

  /// <summary>A host that keeps databases in memory and users in a dictionary, and records what it was asked.</summary>
  sealed class TestAdministration : IZoneTreeSqlServerAdministration, IZoneTreeSqlUserStore, IDisposable
  {
    readonly ConcurrentDictionary<string, ZoneTreeSqlDatabase> databases = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentDictionary<string, ZoneTreeSqlServerUser> Users { get; } = new(StringComparer.Ordinal);

    public List<(string Name, bool SingleFile)> Created { get; } = [];

    public List<string> Dropped { get; } = [];

    public ValueTask<ZoneTreeSqlDatabase> CreateDatabaseAsync(string name, bool singleFile, CancellationToken cancellationToken)
    {
      Created.Add((name, singleFile));
      return ValueTask.FromResult(databases[name] = ZoneTreeSqlDatabase.OpenInMemory());
    }

    public ValueTask DropDatabaseAsync(string name, ZoneTreeSqlDatabase database, CancellationToken cancellationToken)
    {
      Dropped.Add(name);
      databases.TryRemove(name, out var kept);
      (database ?? kept).Dispose();
      return ValueTask.CompletedTask;
    }

    public bool KeepsDatabasesOffline { get; set; } = true;

    public List<string> TakenOffline { get; } = [];

    /// <summary>Thrown as a database is taken offline or brought online; null for none.</summary>
    public ZoneTreeSqlException OfflineFailure { get; set; }

    // A database in memory has no files to open again, so it stays open while it is offline.
    public ValueTask TakeDatabaseOfflineAsync(string name, ZoneTreeSqlDatabase database, CancellationToken cancellationToken)
    {
      if (OfflineFailure != null)
        throw OfflineFailure;
      TakenOffline.Add(name);
      return ValueTask.CompletedTask;
    }

    public ValueTask<ZoneTreeSqlDatabase> BringDatabaseOnlineAsync(string name, CancellationToken cancellationToken) =>
        OfflineFailure != null ? throw OfflineFailure : ValueTask.FromResult(databases[name]);

    public ValueTask<IReadOnlyList<ZoneTreeSqlServerUser>> ListUsersAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<ZoneTreeSqlServerUser>>(Users.Values.ToList());

    public ValueTask SetUserAsync(ZoneTreeSqlServerUser user, CancellationToken cancellationToken)
    {
      Users[user.Name] = user;
      return ValueTask.CompletedTask;
    }

    public ValueTask<bool> RemoveUserAsync(string name, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Users.TryRemove(name, out _));

    /// <summary>What a backup does; none refuses backups, as a host that keeps none does.</summary>
    public Func<ZoneTreeSqlDatabase, CancellationToken, Task<string>> Backup { get; set; }

    public ConcurrentQueue<(string Name, string Backup, bool? SingleFile)> Backups { get; } = new();

    public async ValueTask<string> BackupDatabaseAsync(string name, ZoneTreeSqlDatabase database, string backup, bool? singleFile,
        CancellationToken cancellationToken)
    {
      if (Backup == null)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, "The server's host keeps no backups.");
      Backups.Enqueue((name, backup, singleFile));
      return await Backup(database, cancellationToken);
    }

    public ValueTask<ZoneTreeSqlServerUser> FindAsync(string name, CancellationToken cancellationToken) =>
        ValueTask.FromResult(name != null && Users.TryGetValue(name, out var user) ? user : null);

    public void Dispose()
    {
      foreach (var database in databases.Values)
        database.Dispose();
    }
  }
}
