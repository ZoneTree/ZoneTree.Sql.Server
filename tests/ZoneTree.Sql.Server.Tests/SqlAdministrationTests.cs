using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// The administration through SQL, end to end: every statement and zt_ table function over the native client and
/// over ADO.NET and Dapper, the rules each follows (administrators only, outside transactions, nothing that waits
/// for its own session), and the verifiers PASSWORD takes.
/// </summary>
public sealed class SqlAdministrationTests
{
  const string Admin = "root";
  const string AdminPassword = "root-secret";

  // A long statement that only an interrupt stops.
  const string Endless = "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 1000000000000) SELECT count(*) FROM c";

  // Holds wait_for(), so a test decides when a statement finishes.
  SemaphoreSlim release;
  int waiting;
  Host host;
  ZoneTreeSqlDatabase main;
  ZoneTreeSqlServerOptions options;
  ZoneTreeSqlServer server;
  int port;
  readonly ConcurrentQueue<ZoneTreeSqlSlowStatement> slow = new();

  [SetUp]
  public async Task Start()
  {
    release = new SemaphoreSlim(0);
    waiting = 0;
    slow.Clear();
    main = ZoneTreeSqlDatabase.OpenInMemory();
    main.CreateFunction("wait_for", 1, SqlType.Integer, arguments =>
    {
      Interlocked.Increment(ref waiting);
      release.Wait();
      return arguments[0];
    }, deterministic: false);
    using (var setup = main.OpenSession())
      setup.Execute("CREATE TABLE t (n INTEGER); INSERT INTO t VALUES (1)");
    host = new Host();
    host.Users[Admin] = ZoneTreeSqlServerUser.Create(Admin, AdminPassword, null, isAdmin: true);
    options = new ZoneTreeSqlServerOptions
    {
      Users = host,
      Administration = host,
      DrainTimeout = TimeSpan.FromSeconds(30),
      // Every request reaches the log.
      SlowStatementThreshold = TimeSpan.FromTicks(1),
      SlowStatementLog = slow.Enqueue,
    };
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.Databases["main"] = main;
    server = await ZoneTreeSqlServer.StartAsync(options);
    port = ((IPEndPoint)server.LocalEndPoints[0]).Port;
  }

  [TearDown]
  public async Task Stop()
  {
    release.Release(1000);
    ZoneTreeSqlClientConnection.ClearAllPools();
    await server.DisposeAsync();
    host.Dispose();
    main.Dispose();
    release.Dispose();
  }

  ValueTask<ZoneTreeSqlClient> Connect(string user, string password) =>
      ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { Host = "127.0.0.1", Port = port, User = user, Password = password });

  async Task<ZoneTreeSqlClientSession> AdminSession(string database = "main")
  {
    var client = await Connect(Admin, AdminPassword);
    clients.Add(client);
    return await client.OpenSessionAsync(database);
  }

  readonly List<ZoneTreeSqlClient> clients = [];

  [TearDown]
  public async Task CloseClients()
  {
    foreach (var client in clients)
      await client.DisposeAsync();
    clients.Clear();
  }

  static async Task<List<object[]>> Rows(ZoneTreeSqlClientSession session, string sql)
  {
    var statement = session.Prepare(sql);
    var rows = new List<object[]>();
    while (await statement.StepAsync())
    {
      var row = new object[statement.ColumnCount];
      for (var c = 0; c < row.Length; ++c)
        row[c] = statement.GetValue(c).ToObject();
      rows.Add(row);
    }
    await statement.ResetAsync();
    return rows;
  }

  static async Task<List<string>> Lines(ZoneTreeSqlClientSession session, string sql) =>
      (await Rows(session, sql)).Select(r => string.Join("|", r.Select(v => v is null or DBNull ? "NULL" : v.ToString()))).ToList();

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

  static string Verifier(string password) => ZoneTreeSqlClientAdmin.CreatePasswordVerifier(password);

  [Test]
  public async Task DatabasesAreCreatedListedAndDropped()
  {
    var session = await AdminSession();
    await session.ExecuteAsync("CREATE DATABASE shop");
    Assert.That(host.Created, Is.EqualTo(new[] { ("shop", false) }));
    await session.ExecuteAsync("CREATE DATABASE IF NOT EXISTS SHOP SINGLE FILE");
    Assert.That(host.Created, Has.Count.EqualTo(1), "IF NOT EXISTS: nothing done.");
    var exists = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("CREATE DATABASE Shop"));
    Assert.That(exists.Message, Does.Contain("has a database named 'Shop' already"));
    await session.ExecuteAsync("CREATE DATABASE \"files.2026\" SINGLE FILE");
    Assert.That(host.Created[1], Is.EqualTo(("files.2026", true)));
    var badName = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("CREATE DATABASE \"../etc\""));
    Assert.That(badName.Message, Does.Contain("is not a database name"));

    // The new database serves at once, with the zt_ functions.
    var client = await Connect(Admin, AdminPassword);
    clients.Add(client);
    var shop = await client.OpenSessionAsync("shop");
    await shop.ExecuteAsync("CREATE TABLE p (n INTEGER)");
    Assert.That(await Lines(shop, "SELECT name, sessions FROM zt_databases()"), Is.EqualTo(new[] { "files.2026|0", "main|1", "shop|1" }));
    Assert.That(await Lines(session, "SELECT name FROM zt_databases() WHERE sessions = 0"), Is.EqualTo(new[] { "files.2026" }));
    await shop.DisposeAsync();

    await session.ExecuteAsync("DROP DATABASE SHOP");
    Assert.That(host.Dropped, Is.EqualTo(new[] { "shop" }), "By the name it was served by.");
    await session.ExecuteAsync("DROP DATABASE IF EXISTS shop");
    Assert.That(host.Dropped, Has.Count.EqualTo(1), "IF EXISTS: nothing done.");
    var missing = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("DROP DATABASE shop"));
    Assert.That(missing.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    Assert.That(await Lines(session, "SELECT name FROM zt_databases() ORDER BY name DESC"), Is.EqualTo(new[] { "main", "files.2026" }));
  }

  [Test]
  public async Task DatabasesGoOfflineAndOnline()
  {
    var session = await AdminSession();
    await session.ExecuteAsync("CREATE DATABASE shop; CREATE DATABASE stock");
    await session.ExecuteAsync($"CREATE USER ada PASSWORD '{Verifier("ada-secret")}'");
    await using var client = await Connect("ada", "ada-secret");

    await session.ExecuteAsync("ALTER DATABASE SHOP SET OFFLINE");
    await session.ExecuteAsync("ALTER DATABASE shop SET OFFLINE");
    Assert.That(host.TakenOffline, Is.EqualTo(new[] { "shop" }));
    Assert.That(await Lines(session, "SELECT * FROM zt_databases()"), Is.EqualTo(new[] { "main|1|online", "shop|0|offline", "stock|0|online" }));
    await session.ExecuteAsync("CREATE DATABASE IF NOT EXISTS shop");
    Assert.That(host.Created, Has.Count.EqualTo(2), "IF NOT EXISTS: nothing done.");

    // Its roles can change meanwhile, and wait for it.
    await session.ExecuteAsync("GRANT READ ON DATABASE SHOP TO ada");
    Assert.That(await Lines(session, "SELECT * FROM zt_grants()"), Is.EqualTo(new[] { "ada|shop|read" }));
    var offline = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.OpenSessionAsync("shop"));
    Assert.That((offline.Code, offline.Message), Is.EqualTo((ZoneTreeSqlErrorCode.CantOpen, "The database 'shop' is offline.")));
    await session.ExecuteAsync("ALTER DATABASE shop SET ONLINE");
    await using (var shop = await client.OpenSessionAsync("shop"))
      Assert.That(await shop.ExecuteScalarAsync("SELECT 1"), Is.EqualTo(1L));
    Assert.That(await Lines(session, "SELECT name FROM zt_databases() WHERE state = 'offline'"), Is.Empty);

    // An offline database drops too, and is gone then.
    await session.ExecuteAsync("ALTER DATABASE stock SET OFFLINE; DROP DATABASE STOCK");
    Assert.That(host.Dropped, Is.EqualTo(new[] { "stock" }));
    await session.ExecuteAsync("DROP DATABASE IF EXISTS stock");
    Assert.That(await Lines(session, "SELECT name FROM zt_databases()"), Is.EqualTo(new[] { "main", "shop" }));
    Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("ALTER DATABASE stock SET ONLINE")).Message,
        Is.EqualTo("The server has no database named 'stock'."));
  }

  [Test]
  public async Task UsersAreCreatedGrantedAlteredAndDropped()
  {
    var session = await AdminSession();
    await session.ExecuteAsync("CREATE DATABASE shop");
    await session.ExecuteAsync($"CREATE USER ada PASSWORD '{Verifier("ada-secret")}'");
    await session.ExecuteAsync("GRANT WRITE ON DATABASE SHOP TO ada");
    Assert.That(host.Users["ada"].Roles, Is.EqualTo(new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Write }), "By the name the database is served by.");
    Assert.That(await Lines(session, "SELECT * FROM zt_users()"), Is.EqualTo(new[] { "ada|False|password", "root|True|password" }));
    Assert.That(await Lines(session, "SELECT * FROM zt_grants()"), Is.EqualTo(new[] { "ada|shop|write" }));

    await using (var ada = await Connect("ada", "ada-secret"))
    {
      await using var shop = await ada.OpenSessionAsync("shop");
      await shop.ExecuteAsync("CREATE TABLE p (n INTEGER)");
      var denied = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await ada.OpenSessionAsync("main"));
      Assert.That(denied.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    }

    // A new password; the roles stay.
    await session.ExecuteAsync($"ALTER USER ada PASSWORD '{Verifier("ada-new")}'");
    Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Connect("ada", "ada-secret")).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    await using (var ada = await Connect("ada", "ada-new"))
    await using (var shop = await ada.OpenSessionAsync("shop"))
      Assert.That(await shop.ExecuteScalarAsync("SELECT count(*) FROM p"), Is.EqualTo(0L));

    await session.ExecuteAsync("GRANT READ ON ALL DATABASES TO ada");
    await session.ExecuteAsync("GRANT OWNER ON DATABASE shop TO ada");
    Assert.That(await Lines(session, "SELECT database, role FROM zt_grants() WHERE user = 'ada'"), Is.EqualTo(new[] { "*|read", "shop|owner" }));
    await session.ExecuteAsync("ALTER USER ada ADMIN");
    Assert.That(await Lines(session, "SELECT admin FROM zt_users() WHERE name = 'ada'"), Is.EqualTo(new[] { "True" }));
    await session.ExecuteAsync("ALTER USER ada NOADMIN");
    Assert.That(host.Users["ada"].IsAdmin, Is.False);
    Assert.That(host.Users["ada"].Roles, Has.Count.EqualTo(2), "The roles stay.");

    await session.ExecuteAsync("REVOKE ON DATABASE shop FROM ada");
    await session.ExecuteAsync("REVOKE ON DATABASE shop FROM ada");
    Assert.That(await Lines(session, "SELECT database FROM zt_grants() WHERE user = 'ada'"), Is.EqualTo(new[] { "*" }), "A second REVOKE does nothing.");
    await using (var ada = await Connect("ada", "ada-new"))
    await using (var shop = await ada.OpenSessionAsync("shop"))
      Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await shop.ExecuteAsync("INSERT INTO p VALUES (1)")).Code,
          Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly), "Read on every database is left.");
    await session.ExecuteAsync("REVOKE ON ALL DATABASES FROM ada");
    Assert.That(await Lines(session, "SELECT count(*) FROM zt_grants()"), Is.EqualTo(new[] { "0" }));

    // The errors.
    var again = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync($"CREATE USER ada PASSWORD '{Verifier("x")}'"));
    Assert.That(again.Message, Does.Contain("has a user named 'ada' already: ALTER USER changes it"));
    var nobody = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("ALTER USER nobody ADMIN"));
    Assert.That(nobody.Message, Does.Contain("no user named 'nobody'"));
    nobody = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("GRANT READ ON DATABASE main TO nobody"));
    Assert.That(nobody.Message, Does.Contain("no user named 'nobody'"));
    var noDatabase = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("GRANT READ ON DATABASE nowhere TO ada"));
    Assert.That(noDatabase.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    var certificate = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("CREATE USER app WITH CERTIFICATE"));
    Assert.That(certificate.Message, Does.Contain("certificate-only user could not log in"));

    // Dropping a user ends its sessions.
    await session.ExecuteAsync("GRANT WRITE ON DATABASE main TO ada");
    var adaClient = await Connect("ada", "ada-new");
    clients.Add(adaClient);
    var adaSession = await adaClient.OpenSessionAsync("main");
    await session.ExecuteAsync("DROP USER ada");
    var ended = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await adaSession.ExecuteScalarAsync("SELECT 1"));
    Assert.That(ended.Message, Does.Contain("its user was removed"));
    await session.ExecuteAsync("DROP USER IF EXISTS ada");
    var gone = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("DROP USER ada"));
    Assert.That(gone.Message, Does.Contain("no user named 'ada'"));
    Assert.That(await Lines(session, "SELECT name FROM zt_users()"), Is.EqualTo(new[] { Admin }));
  }

  [Test]
  public async Task PasswordTakesAVerifierInPostgreSqlsFormatAndNeverAPassword()
  {
    var verifier = Verifier("ada-secret");
    Assert.That(verifier, Does.Match(@"^SCRAM-SHA-256\$4096:[A-Za-z0-9+/=]{24}\$[A-Za-z0-9+/=]{44}:[A-Za-z0-9+/=]{44}$"));
    Assert.That(Verifier("ada-secret"), Is.Not.EqualTo(verifier), "A new salt each time.");
    Assert.That(ZoneTreeSqlClientAdmin.CreatePasswordVerifier("x", 10000), Does.StartWith("SCRAM-SHA-256$10000:"));
    Assert.Throws<ArgumentOutOfRangeException>(() => ZoneTreeSqlClientAdmin.CreatePasswordVerifier("x", 1000));
    Assert.Throws<ArgumentException>(() => ZoneTreeSqlClientAdmin.CreatePasswordVerifier(""));

    var session = await AdminSession();
    // A verifier made as PostgreSQL makes one, not by this library: the salt and iteration count of RFC 7677's example.
    await session.ExecuteAsync($"CREATE USER pg PASSWORD '{PostgreSqlVerifier("pencil", Convert.FromBase64String("W22ZaJ0SNY7soEsUEjb6gQ=="), 4096)}'");
    await session.ExecuteAsync("GRANT READ ON DATABASE main TO pg");
    await using (var pg = await Connect("pg", "pencil"))
    await using (var reader = await pg.OpenSessionAsync("main"))
      Assert.That(await reader.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(1L));

    string[] refused =
    [
      "ada-secret",
      "md5a1b2c3",
      "SCRAM-SHA-256$4096:c2FsdA==",
      "SCRAM-SHA-256$1000:" + verifier[19..],
      "SCRAM-SHA-256$4096:not base64$" + verifier[(verifier.IndexOf('$', 14) + 1)..],
      verifier[..^4],
      "scram-sha-256" + verifier[13..],
      "",
    ];
    foreach (var text in refused)
    {
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync($"CREATE USER ada PASSWORD '{text}'"), text);
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Error));
      Assert.That(e.Message, Does.StartWith("PASSWORD takes a SCRAM-SHA-256 verifier, never the password itself"));
      Assert.That(e.Message, Does.Contain("ZoneTreeSqlClientAdmin.CreatePasswordVerifier"));
      if (text.Length > 0)
        Assert.That(e.Message, Does.Not.Contain(text), "The error does not repeat the text.");
    }
    Assert.That(host.Users.ContainsKey("ada"), Is.False);
    Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("ALTER USER pg PASSWORD 'pencil'")).Message,
        Does.StartWith("PASSWORD takes a SCRAM-SHA-256 verifier"));
  }

  /// <summary>A SCRAM-SHA-256 verifier computed from RFC 5802's definitions, as PostgreSQL computes one.</summary>
  static string PostgreSqlVerifier(string password, byte[] salt, int iterations)
  {
    var salted = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
    var storedKey = SHA256.HashData(HMACSHA256.HashData(salted, "Client Key"u8));
    var serverKey = HMACSHA256.HashData(salted, "Server Key"u8);
    return $"SCRAM-SHA-256${iterations}:{Convert.ToBase64String(salt)}${Convert.ToBase64String(storedKey)}:{Convert.ToBase64String(serverKey)}";
  }

  [Test]
  public async Task TheVerifierStaysOutOfTheSessionListAndTheSlowStatementLog()
  {
    var verifier = Verifier("ada-secret");
    var session = await AdminSession();
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    host.BeforeSetUser = () => gate.Task;
    // A failure below must not leave the statement waiting, which would hold the server's shutdown.
    using var cleanup = new Cleanup(() => gate.TrySetResult());
    // Run for its rows: a statement run without them (ExecuteAsync) shows in neither the list nor the log.
    var create = Task.Run(async () => await session.ExecuteScalarAsync($"CREATE USER ada PASSWORD '{verifier}' ADMIN; SELECT 1"));
    await using var admin = await Connect(Admin, AdminPassword);
    await Until(async () => (await admin.Admin.ListSessionsAsync()).Any(s => s.Statement != null && s.Statement.StartsWith("CREATE USER")), "the statement runs");
    var listed = (await admin.Admin.ListSessionsAsync()).Single(s => s.Id == session.Id);
    Assert.That(listed.Statement, Is.EqualTo("CREATE USER ada PASSWORD '********' ADMIN; SELECT 1"));
    var monitor = await admin.OpenSessionAsync("main");
    Assert.That(await Lines(monitor, $"SELECT statement FROM zt_sessions() WHERE id = {session.Id}"), Is.EqualTo(new[] { "CREATE USER ada PASSWORD '********' ADMIN; SELECT 1" }));
    gate.SetResult();
    await create;
    host.BeforeSetUser = null;
    await session.ExecuteScalarAsync($"ALTER USER ada PASSWORD '{verifier}'");
    var logged = slow.Where(s => s.Sql != null && s.Sql.Contains("PASSWORD")).Select(s => s.Sql).ToList();
    Assert.That(logged, Is.EqualTo(new[] { "CREATE USER ada PASSWORD '********' ADMIN; SELECT 1", "ALTER USER ada PASSWORD '********'" }));
    Assert.That(slow.Any(s => s.Sql != null && s.Sql.Contains(verifier[14..30])), Is.False);
    // Other statements are logged as they are.
    Assert.That(slow.Any(s => s.Sql == $"SELECT statement FROM zt_sessions() WHERE id = {session.Id}"), Is.True);
    await monitor.DisposeAsync();
  }

  [Test]
  public async Task BackupReturnsWhereTheBackupIsAndItsTimeoutStopsIt()
  {
    var session = await AdminSession();
    var refused = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("BACKUP DATABASE main"));
    Assert.That(refused.Message, Does.Contain("keeps no backups"));
    host.Backup = (_, _) => Task.FromResult("/backups/nightly.ztdb");
    var statement = session.Prepare("BACKUP DATABASE MAIN TO 'nightly' AS SINGLE FILE");
    Assert.That(await statement.StepAsync(), Is.True);
    Assert.That((statement.ColumnCount, statement.GetName(0), statement.GetColumnType(0)), Is.EqualTo((1, "location", SqlType.Text)));
    Assert.That(statement.GetString(0), Is.EqualTo("/backups/nightly.ztdb"));
    Assert.That(await statement.StepAsync(), Is.False);
    await statement.ResetAsync();
    Assert.That(host.Backups.Single(), Is.EqualTo(("main", "nightly", (bool?)true)));
    Assert.That(await session.ExecuteScalarAsync("BACKUP DATABASE main AS DIRECTORY"), Is.EqualTo("/backups/nightly.ztdb"));
    Assert.That(host.Backups.Last(), Is.EqualTo(("main", (string)null, (bool?)false)));
    var badName = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("BACKUP DATABASE main TO '../x'"));
    Assert.That(badName.Message, Does.Contain("is not a database name"));
    Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("BACKUP DATABASE nowhere")).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));

    // The statement's timeout stops a long backup on the server, which lets go of its database.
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
    var slowBackup = session.Prepare("BACKUP DATABASE main");
    slowBackup.Timeout = TimeSpan.FromMilliseconds(200);
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await slowBackup.StepAsync());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(e.Message, Does.StartWith("timed out"));
    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
    // So does a kill of its session.
    stopped = new TaskCompletionSource();
    var killed = Task.Run(async () => await session.ExecuteAsync("BACKUP DATABASE main"));
    await Until(() => Task.FromResult(host.Backups.Count == 4), "the backup runs");
    await using var admin = await Connect(Admin, AdminPassword);
    await admin.Admin.KillSessionAsync(session.Id);
    Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await killed).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
    host.Backup = null;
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
    }, "the backups let go of the database");
  }

  [Test]
  public async Task SessionsAreListedFilteredAndKilled()
  {
    var session = await AdminSession();
    var client = await Connect(Admin, AdminPassword);
    clients.Add(client);
    var idle = await client.OpenSessionAsync("main", readOnly: true);
    var transaction = await client.OpenSessionAsync("main");
    await transaction.BeginTransactionAsync();
    await transaction.ExecuteAsync("INSERT INTO t VALUES (2)");
    var busy = await client.OpenSessionAsync("main");
    var running = Task.Run(async () => await busy.ExecuteScalarAsync(Endless));
    await using var admin = await Connect(Admin, AdminPassword);
    await Until(async () => (await admin.Admin.ListSessionsAsync()).Any(s => s.Id == busy.Id && s.Statement != null), "the statement runs");

    var statement = session.Prepare("SELECT * FROM zt_sessions() ORDER BY id");
    Assert.That(await statement.StepAsync(), Is.True);
    var columns = Enumerable.Range(0, statement.ColumnCount).Select(c => $"{statement.GetName(c)}:{statement.GetColumnType(c)}").ToArray();
    Assert.That(columns, Is.EqualTo(new[]
    {
      "id:Integer", "user:Text", "database:Text", "application:Text", "client:Text", "age_ms:Integer", "transaction_ms:Integer",
      "statement:Text", "statement_ms:Integer", "cursors:Integer", "in_transaction:Boolean", "read_only:Boolean", "running:Boolean",
    }));
    await statement.ResetAsync();
    var rows = (await Rows(session, "SELECT * FROM zt_sessions() ORDER BY id")).ToDictionary(r => (long)r[0]);
    Assert.That(rows.Keys, Is.EqualTo(new[] { session.Id, idle.Id, transaction.Id, busy.Id }));
    var own = rows[session.Id];
    Assert.That(own[1], Is.EqualTo(Admin));
    Assert.That(own[2], Is.EqualTo("main"));
    Assert.That((string)own[4], Does.StartWith("127.0.0.1:"));
    Assert.That(own[7], Is.EqualTo("SELECT * FROM zt_sessions() ORDER BY id"), "This session runs the query.");
    Assert.That(own[8], Is.TypeOf<long>());
    Assert.That(own[10..], Is.EqualTo(new object[] { false, false, true }));
    var idleRow = rows[idle.Id];
    Assert.That(idleRow[6..9], Is.EqualTo(new object[] { DBNull.Value, DBNull.Value, DBNull.Value }), "NULL where there is nothing.");
    Assert.That(idleRow[10..], Is.EqualTo(new object[] { false, true, false }));
    Assert.That(rows[transaction.Id][6], Is.TypeOf<long>());
    Assert.That(rows[transaction.Id][10], Is.EqualTo(true));
    Assert.That(rows[busy.Id][7], Is.EqualTo(Endless));

    Assert.That(await Lines(session, "SELECT id FROM zt_sessions() WHERE running AND id <> " + session.Id), Is.EqualTo(new[] { busy.Id.ToString() }));
    Assert.That(await Lines(session, "SELECT count(*) FROM zt_sessions() WHERE in_transaction"), Is.EqualTo(new[] { "1" }));
    Assert.That(await Lines(session, "SELECT id FROM zt_sessions() ORDER BY id DESC LIMIT 1"), Is.EqualTo(new[] { busy.Id.ToString() }));
    Assert.That(await Lines(session, "SELECT d.name, count(s.id) FROM zt_databases() d LEFT JOIN zt_sessions() s ON s.database = d.name GROUP BY d.name"),
        Is.EqualTo(new[] { "main|4" }));

    // KILL SESSION interrupts a running statement; an idle session learns at its next request, and its
    // transaction rolls back. SESSION may go, as in KILL 42.
    await session.ExecuteAsync($"KILL SESSION {busy.Id}");
    var killed = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await running);
    Assert.That(killed.Message, Does.Contain("an administrator ended it"));
    await session.ExecuteAsync($"KILL {transaction.Id}");
    Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await transaction.CommitAsync()).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    using (var check = main.OpenSession())
      Assert.That(check.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(1L));
    var unknown = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync($"KILL SESSION {busy.Id}"));
    Assert.That(unknown.Message, Does.Contain("no session"));
    Assert.That(await Lines(session, "SELECT id FROM zt_sessions() ORDER BY id"), Is.EqualTo(new[] { session.Id.ToString(), idle.Id.ToString() }));
    await busy.DisposeAsync();
    await transaction.DisposeAsync();
    await idle.DisposeAsync();
  }

  [Test]
  public async Task ANonAdministratorIsRefusedAsTheProtocolRefusesIt()
  {
    host.Users["ada"] = ZoneTreeSqlServerUser.Create("ada", "ada-secret", new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Owner });
    await using var client = await Connect("ada", "ada-secret");
    await using var session = await client.OpenSessionAsync("main");
    string[] statements =
    [
      "CREATE DATABASE shop", "DROP DATABASE main", "ALTER DATABASE main SET OFFLINE", "ALTER DATABASE main SET ONLINE", "BACKUP DATABASE main", $"CREATE USER bob PASSWORD '{Verifier("b")}'",
      "CREATE USER app WITH CERTIFICATE", $"ALTER USER ada PASSWORD '{Verifier("x")}'", "ALTER USER ada ADMIN", "DROP USER root",
      "GRANT OWNER ON ALL DATABASES TO ada", "REVOKE ON DATABASE main FROM ada", "KILL SESSION 1", "SHUTDOWN",
      "SELECT * FROM zt_databases()", "SELECT * FROM zt_users()", "SELECT * FROM zt_grants()", "SELECT count(*) FROM zt_sessions()",
      "SELECT n FROM t WHERE n IN (SELECT sessions FROM zt_databases())",
    ];
    foreach (var sql in statements)
    {
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync(sql), sql);
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Auth), sql);
      Assert.That(e.Message, Is.EqualTo("user 'ada' is not an administrator"), sql);
    }
    // Through the protocol, the same error.
    var protocol = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.Admin.ListSessionsAsync());
    Assert.That((protocol.Code, protocol.Message), Is.EqualTo((ZoneTreeSqlErrorCode.Auth, "user 'ada' is not an administrator")));
    Assert.That(server.IsDraining, Is.False);
    Assert.That(host.Users["ada"].IsAdmin, Is.False);
    Assert.That(host.Users.Keys, Is.EquivalentTo(new[] { Admin, "ada" }));
    Assert.That(await session.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(1L), "The user still works in its database.");

    // A user who stops being an administrator stops at once.
    await using var admin = await AdminSessionClient();
    var adminSession = await admin.OpenSessionAsync("main");
    await adminSession.ExecuteAsync($"CREATE USER bob PASSWORD '{Verifier("bob-secret")}' ADMIN");
    await using var bob = await Connect("bob", "bob-secret");
    await using var bobSession = await bob.OpenSessionAsync("main");
    Assert.That(await Lines(bobSession, "SELECT count(*) FROM zt_users()"), Is.EqualTo(new[] { "3" }));
    await adminSession.ExecuteAsync("ALTER USER bob NOADMIN");
    Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await bobSession.ExecuteAsync("SELECT * FROM zt_users()")).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.Auth));
    await adminSession.DisposeAsync();
  }

  async Task<ZoneTreeSqlClient> AdminSessionClient() => await Connect(Admin, AdminPassword);

  [Test]
  public async Task TheyRunOutsideTransactionsAndAtomicBatches()
  {
    var session = await AdminSession();
    await session.BeginTransactionAsync();
    await session.ExecuteAsync("INSERT INTO t VALUES (5)");
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("CREATE DATABASE shop"));
    Assert.That((e.Code, e.Message), Is.EqualTo((ZoneTreeSqlErrorCode.Error, "CREATE DATABASE cannot run inside a transaction")));
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("SHUTDOWN"));
    Assert.That(e.Message, Is.EqualTo("SHUTDOWN cannot run inside a transaction"));
    Assert.That(session.InTransaction, Is.True, "The transaction goes on.");
    await session.CommitAsync();

    var batch = session.CreateBatch();
    batch.Atomic = true;
    batch.Add("INSERT INTO t VALUES (6)");
    batch.Add("DROP DATABASE main");
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await batch.ExecuteAsync());
    Assert.That(e.Message, Is.EqualTo("DROP DATABASE cannot run inside a transaction"));
    using (var check = main.OpenSession())
      Assert.That(check.ExecuteScalar("SELECT group_concat(n) FROM t"), Is.EqualTo("1,5"), "The atomic batch rolled back.");
    Assert.That(host.Created, Is.Empty);
    Assert.That(server.IsDraining, Is.False);

    // A script that is no transaction runs them.
    await session.ExecuteAsync("CREATE DATABASE shop; CREATE DATABASE stock");
    Assert.That(host.Created.Select(c => c.Name), Is.EqualTo(new[] { "shop", "stock" }));
  }

  [Test]
  public async Task NothingWaitsForItsOwnSession()
  {
    var session = await AdminSession();
    var drop = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("DROP DATABASE MAIN").AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    Assert.That(drop.Message, Is.EqualTo("This session is open on the database 'main': drop it from a session on another database."));
    var offline = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("ALTER DATABASE main SET OFFLINE").AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    Assert.That(offline.Message, Is.EqualTo("This session is open on the database 'main': take it offline from a session on another database."));
    Assert.That(host.TakenOffline, Is.Empty);
    var kill = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync($"KILL SESSION {session.Id}").AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    Assert.That(kill.Message, Is.EqualTo($"Session {session.Id} is this one: close it instead."));
    var dropUser = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync($"DROP USER {Admin}").AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    Assert.That(dropUser.Message, Is.EqualTo($"This connection is logged in as '{Admin}': drop the user from another user's connection."));
    Assert.That(await session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(1L), "The session goes on.");
    Assert.That(host.Dropped, Is.Empty);
    Assert.That(host.Users.ContainsKey(Admin), Is.True);

    // From another session of the same connection they run.
    await session.ExecuteAsync("CREATE DATABASE shop");
    var client = clients[0];
    var shop = await client.OpenSessionAsync("shop");
    await shop.ExecuteAsync($"KILL SESSION {session.Id}");
    Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteScalarAsync("SELECT 1")).Message, Does.Contain("an administrator ended it"));
    var other = await client.OpenSessionAsync("main");
    await other.ExecuteAsync("DROP DATABASE shop");
    Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await shop.ExecuteScalarAsync("SELECT 1")).Message, Does.Contain("was dropped"));
    await shop.DisposeAsync();
    await session.DisposeAsync();
    await other.DisposeAsync();
  }

  [Test]
  public async Task SessionsThatEndEachOtherDoNotWaitForEachOther()
  {
    // busy holds its gate in wait_for, which no interrupt stops; a waits to kill it, and b kills a meanwhile: a
    // stops waiting, so b's kill completes, and busy's end completes once wait_for returns.
    var a = await AdminSession();
    var b = await AdminSession();
    var busy = await AdminSession();
    var held = Task.Run(async () => await busy.ExecuteScalarAsync("SELECT wait_for(1)"));
    await Until(() => Task.FromResult(Volatile.Read(ref waiting) == 1), "busy runs");
    var killBusy = Task.Run(async () => await a.ExecuteAsync($"KILL SESSION {busy.Id}"));
    await Until(() => Task.FromResult(server.Core.Sessions[busy.Id].IsEnding), "a ends busy, which stays a session until it lets go");
    await b.ExecuteAsync($"KILL SESSION {a.Id}").AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await killBusy.WaitAsync(TimeSpan.FromSeconds(10)));
    Assert.That(e.Message, Does.Contain("an administrator ended it"));
    release.Release();
    Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await held.WaitAsync(TimeSpan.FromSeconds(10))).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    await Until(async () => (await Lines(b, "SELECT count(*) FROM zt_sessions()"))[0] == "1", "busy has ended too");
  }

  [Test]
  public async Task ShutdownDrainsWithoutWaitingForItselfAndReturnsWhatItInterrupted()
  {
    var session = await AdminSession();
    var client = clients[0];
    var working = await client.OpenSessionAsync("main");
    var transaction = await client.OpenSessionAsync("main");
    await transaction.BeginTransactionAsync();
    await transaction.ExecuteAsync("INSERT INTO t VALUES (3)");
    var running = Task.Run(async () => await working.ExecuteScalarAsync("SELECT wait_for(42)"));
    await Until(() => Task.FromResult(Volatile.Read(ref waiting) == 1), "the statement runs");

    var shutdown = session.Prepare("SHUTDOWN WITH TIMEOUT 2");
    var step = shutdown.StepAsync().AsTask();
    await Until(() => Task.FromResult(server.IsDraining), "the drain starts");
    // The running statement finishes; the transaction outlasts the timeout and rolls back.
    release.Release();
    Assert.That(await running, Is.EqualTo(42L));
    Assert.That(await step.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
    Assert.That((shutdown.GetName(0), shutdown.GetColumnType(0), shutdown.GetInt64(0)), Is.EqualTo(("interrupted", SqlType.Integer, 1L)));
    Assert.That(await shutdown.StepAsync(), Is.False);
    await server.Drained.WaitAsync(TimeSpan.FromSeconds(10));
    Assert.That(server.SessionCount, Is.Zero, "The drain let go of the session that ran SHUTDOWN too.");
    Assert.That(await server.DrainAsync(), Is.EqualTo(1), "The drain's result.");

    // The session ended once its response was made: its next request learns it.
    var ended = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteScalarAsync("SELECT 1"));
    Assert.That(ended.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    Assert.That(ended.Message, Does.Contain("the server is shutting down"));
    Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await transaction.CommitAsync()).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    using (var check = main.OpenSession())
      Assert.That(check.ExecuteScalar("SELECT count(*) FROM t WHERE n = 3"), Is.Zero, "The transaction rolled back.");
    await working.DisposeAsync();
    await transaction.DisposeAsync();
    await session.DisposeAsync();
  }

  [Test]
  public async Task ShutdownWithoutATimeoutTakesTheServersAndAnIdleServerDrainsAtOnce()
  {
    options.DrainTimeout = TimeSpan.FromMilliseconds(100);
    var session = await AdminSession();
    var client = clients[0];
    var idle = await client.OpenSessionAsync("main");
    var transaction = await client.OpenSessionAsync("main");
    await transaction.BeginTransactionAsync();
    var watch = System.Diagnostics.Stopwatch.StartNew();
    Assert.That(await session.ExecuteScalarAsync("SHUTDOWN").AsTask().WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(1L), "The open transaction outlasted DrainTimeout.");
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
    Assert.That(Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await idle.ExecuteScalarAsync("SELECT 1")).Message, Does.Contain("shutting down"));
    Assert.That(server.SessionCount, Is.Zero);
    await idle.DisposeAsync();
    await transaction.DisposeAsync();
  }

  [Test]
  public async Task WithoutUsersEveryConnectionAdministersAndWithoutAHostDatabasesStayAsTheyAre()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    var open = new ZoneTreeSqlServerOptions();
    open.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    open.Databases["only"] = database;
    await using var openServer = await ZoneTreeSqlServer.StartAsync(open);
    await using var client = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { Host = "127.0.0.1", Port = ((IPEndPoint)openServer.LocalEndPoints[0]).Port });
    await using var session = await client.OpenSessionAsync();
    Assert.That(await Lines(session, "SELECT name, sessions FROM zt_databases()"), Is.EqualTo(new[] { "only|1" }));
    Assert.That(await Lines(session, "SELECT id FROM zt_sessions()"), Is.EqualTo(new[] { session.Id.ToString() }));
    foreach (var sql in new[] { "CREATE DATABASE more", "SELECT * FROM zt_users()", "SELECT * FROM zt_grants()", $"CREATE USER ada PASSWORD '{Verifier("x")}'" })
    {
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync(sql), sql);
      Assert.That(e.Message, Does.Contain("no administration"), sql);
    }
    // A database the host adds while the server runs has the functions too.
    using var added = ZoneTreeSqlDatabase.OpenInMemory();
    open.Databases["added"] = added;
    await using var second = await client.OpenSessionAsync("added");
    Assert.That(await Lines(second, "SELECT name FROM zt_databases() ORDER BY name"), Is.EqualTo(new[] { "added", "only" }));
    // An embedded session of a served database finds them, and is refused: they list the server's state.
    using var embedded = database.OpenSession();
    var refused = Assert.Throws<ZoneTreeSqlException>(() => embedded.ExecuteScalar("SELECT count(*) FROM zt_sessions()"));
    Assert.That(refused.Message, Does.Contain("only a session the server opened reads it"));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => embedded.Execute("KILL SESSION 1")).Message, Does.Contain("is not supported"));
  }

  [Test]
  public async Task AdoNetAndDapperRunThemToo()
  {
    var connectionString = $"Server=127.0.0.1;Port={port};Database=main;User={Admin};Password={AdminPassword}";
    ZoneTreeSqlException e;
    await using var connection = new ZoneTreeSqlClientConnection(connectionString);
    await connection.OpenAsync();
    Assert.That(await connection.ExecuteAsync("CREATE DATABASE shop"), Is.EqualTo(0).Or.EqualTo(-1));
    // The values come as parameters too: the verifier stays out of the statement's text.
    await connection.ExecuteAsync("CREATE USER ada PASSWORD @verifier", new { verifier = Verifier("ada-secret") });
    await connection.ExecuteAsync("GRANT READ ON DATABASE shop TO ada");
    var databases = (await connection.QueryAsync<DatabaseRow>("SELECT name AS Name, sessions AS Sessions FROM zt_databases() ORDER BY name")).ToList();
    Assert.That(databases.Select(d => (d.Name, d.Sessions)), Is.EqualTo(new[] { ("main", 1L), ("shop", 0L) }));
    await connection.ExecuteAsync("ALTER USER ada PASSWORD @verifier", new { verifier = Verifier("ada-new") });
    await using (var ada = new ZoneTreeSqlClientConnection($"Server=127.0.0.1;Port={port};Database=shop;User=ada;Password=ada-new"))
    {
      await ada.OpenAsync();
      Assert.That(await ada.ExecuteScalarAsync<long>("SELECT 1"), Is.EqualTo(1));
    }
    var grants = (await connection.QueryAsync<GrantRow>("SELECT user AS User, database AS Database, role AS Role FROM zt_grants() WHERE user = @user", new { user = "ada" })).ToList();
    Assert.That(grants.Single(), Is.EqualTo(new GrantRow { User = "ada", Database = "shop", Role = "read" }));
    var users = await connection.QueryAsync<(string, bool, string)>("SELECT name, admin, login FROM zt_users() ORDER BY name");
    Assert.That(users, Is.EqualTo(new[] { ("ada", false, "password"), (Admin, true, "password") }));
    host.Backup = (_, _) => Task.FromResult("/backups/shop-1");
    Assert.That(await connection.ExecuteScalarAsync<string>("BACKUP DATABASE shop"), Is.EqualTo("/backups/shop-1"));
    Assert.That(await connection.ExecuteScalarAsync<string>("BACKUP DATABASE shop TO @name AS SINGLE FILE", new { name = "nightly" }), Is.EqualTo("/backups/shop-1"));
    Assert.That(host.Backups.Last(), Is.EqualTo(("shop", "nightly", (bool?)true)));
    var other = await AdminSession();
    await connection.ExecuteAsync("KILL @id", new { id = other.Id });
    Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM zt_sessions() WHERE id = @id", new { id = other.Id }), Is.Zero);
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await connection.ExecuteAsync("KILL SESSION @id", new { id = "7" }));
    Assert.That(e.Message, Is.EqualTo("KILL SESSION takes a session's id, an integer from 0: @id is TEXT"));
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT count(*) FROM zt_sessions() WHERE user = @user";
      var parameter = command.CreateParameter();
      parameter.ParameterName = "@user";
      parameter.Value = Admin;
      command.Parameters.Add(parameter);
      Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(1L));
    }
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await connection.ExecuteAsync("DROP DATABASE main"));
    Assert.That(e.Message, Does.Contain("This session is open on the database 'main'"));
    await using (var transaction = await connection.BeginTransactionAsync())
    {
      e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await connection.ExecuteAsync("DROP DATABASE shop", transaction: transaction));
      Assert.That(e.Message, Is.EqualTo("DROP DATABASE cannot run inside a transaction"));
    }
    await connection.ExecuteAsync("DROP USER ada");
    await connection.ExecuteAsync("DROP DATABASE shop");
    Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM zt_databases()"), Is.EqualTo(1));
    Assert.That(await connection.ExecuteScalarAsync<long>("SHUTDOWN WITH TIMEOUT @seconds", new { seconds = 1 }), Is.Zero);
    await server.Drained.WaitAsync(TimeSpan.FromSeconds(10));
  }

  sealed class Cleanup(Action action) : IDisposable
  {
    public void Dispose() => action();
  }

  public sealed class DatabaseRow
  {
    public string Name { get; set; }
    public long Sessions { get; set; }
  }

  public sealed record GrantRow
  {
    public string User { get; set; }
    public string Database { get; set; }
    public string Role { get; set; }
  }

  /// <summary>A host that keeps databases in memory and users in a dictionary, and records what it was asked.</summary>
  sealed class Host : IZoneTreeSqlServerAdministration, IZoneTreeSqlUserStore, IDisposable
  {
    readonly ConcurrentDictionary<string, ZoneTreeSqlDatabase> databases = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentDictionary<string, ZoneTreeSqlServerUser> Users { get; } = new(StringComparer.Ordinal);

    public List<(string Name, bool SingleFile)> Created { get; } = [];

    public List<string> Dropped { get; } = [];

    /// <summary>Awaited before a user is kept, so a test sees the statement while it runs.</summary>
    public Func<Task> BeforeSetUser { get; set; }

    /// <summary>What a backup does; none refuses backups, as a host that keeps none does.</summary>
    public Func<ZoneTreeSqlDatabase, CancellationToken, Task<string>> Backup { get; set; }

    public ConcurrentQueue<(string Name, string Backup, bool? SingleFile)> Backups { get; } = new();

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

    public async ValueTask SetUserAsync(ZoneTreeSqlServerUser user, CancellationToken cancellationToken)
    {
      if (BeforeSetUser != null)
        await BeforeSetUser();
      Users[user.Name] = user;
    }

    public ValueTask<bool> RemoveUserAsync(string name, CancellationToken cancellationToken) => ValueTask.FromResult(Users.TryRemove(name, out _));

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
