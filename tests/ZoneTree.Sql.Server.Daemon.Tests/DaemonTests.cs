using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Daemon.Tests;

/// <summary>
/// ztsqld end to end: init, then run on a Unix socket, in this process and as a process of its own that SIGTERM
/// drains; and its systemd readiness datagrams.
/// </summary>
public sealed partial class DaemonTests
{
  const string Admin = "root";
  const string AdminPassword = "root-secret";

  DirectoryInfo directory;
  string root;
  string socket;

  [SetUp]
  public void Create()
  {
    // Short: a Unix socket path holds at most 107 bytes.
    directory = Directory.CreateTempSubdirectory("ztd-");
    root = Path.Combine(directory.FullName, "data");
    socket = Path.Combine(directory.FullName, "d.sock");
  }

  [TearDown]
  public void Delete() => directory.Delete(recursive: true);

  static Func<string, string> Environment(params (string Name, string Value)[] variables) =>
      name => variables.FirstOrDefault(v => v.Name == name).Value;

  Task<int> Init() => Cli.RunAsync(["init", "--data", root, "--admin", Admin], Environment(("ZTSQLD_ADMIN_PASSWORD", AdminPassword)), default);

  /// <summary>Runs the daemon in this process with the configuration init wrote, on the test's Unix socket.</summary>
  async Task<Task<int>> Start(CancellationToken stop)
  {
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var run = Cli.RunAsync(["run", "--config", Path.Combine(root, "ztsqld.json"), "--listen", "unix:" + socket], Environment(), stop, _ => started.TrySetResult());
    if (await Task.WhenAny(run, started.Task) == run)
      Assert.Fail($"ztsqld exited with {await run} before it served.");
    return run;
  }

  ValueTask<ZoneTreeSqlClient> Connect(string user, string password) =>
      ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { UnixSocket = socket, User = user, Password = password });

  [Test]
  public async Task EachDatabaseOpensWithItsStorageSettings()
  {
    Assert.That(await Init(), Is.Zero);
    var file = Path.Combine(root, "ztsqld.json");
    var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file)).AsObject();
    json["storage"] = new System.Text.Json.Nodes.JsonObject { ["synchronous"] = "full", ["rowCacheSize"] = 0 };
    json["databases"] = new System.Text.Json.Nodes.JsonObject { ["shop"] = new System.Text.Json.Nodes.JsonObject { ["synchronous"] = "normal" } };
    File.WriteAllText(file, json.ToJsonString());
    using var stop = new CancellationTokenSource();
    var run = await Start(stop.Token);
    await using (var admin = await Connect(Admin, AdminPassword))
    {
      await using (var main = await admin.OpenSessionAsync("main"))
      {
        Assert.That(await main.ExecuteScalarAsync("PRAGMA synchronous"), Is.EqualTo(2L), "storage's, as the daemon opened it.");
        await main.ExecuteAsync("CREATE DATABASE shop");
      }
      await using var shop = await admin.OpenSessionAsync("shop");
      Assert.That(await shop.ExecuteScalarAsync("PRAGMA synchronous"), Is.EqualTo(1L), "Its own, made while the daemon runs.");
    }
    stop.Cancel();
    Assert.That(await run, Is.Zero);
  }

  [Test]
  public async Task InitMakesTheDataRootOnce()
  {
    Assert.That(await Init(), Is.Zero);
    Assert.That(Directory.Exists(Path.Combine(root, "_system")), Is.True);
    Assert.That(Directory.Exists(Path.Combine(root, "databases")), Is.True);
    Assert.That(Directory.Exists(Path.Combine(root, "databases", "main")), Is.True, "init made the database main.");
    var config = DaemonConfig.Load(new Dictionary<string, List<string>> { ["data"] = [root] }, Environment());
    Assert.That(config.ConfigFile, Is.EqualTo(Path.Combine(root, "ztsqld.json")), "init wrote the data root's configuration.");
    Assert.That(config.DataRoot, Is.EqualTo(root));
    Assert.That(await Init(), Is.EqualTo(1), "A data root is initialized once.");
    var noAdmin = await Cli.RunAsync(["init", "--data", Path.Combine(directory.FullName, "other")], Environment(), default);
    Assert.That(noAdmin, Is.EqualTo(2));
  }

  [Test]
  public async Task RunWithoutInitFails()
  {
    var exit = await Cli.RunAsync(["run", "--data", root, "--listen", "unix:" + socket], Environment(), default);
    Assert.That(exit, Is.EqualTo(1));
    Assert.That(File.Exists(socket), Is.False);
  }

  [Test]
  public async Task TheAdministratorManagesARunningDaemonAndItKeepsWhatWasMade()
  {
    Assert.That(await Init(), Is.Zero);
    using (var stop = new CancellationTokenSource())
    {
      var run = await Start(stop.Token);
      await using (var admin = await Connect(Admin, AdminPassword))
      {
        Assert.That((await admin.Admin.ListDatabasesAsync()).Select(d => d.Name), Is.EqualTo(new[] { "main" }), "The database init made.");
        await admin.Admin.CreateDatabaseAsync("shop");
        await admin.Admin.CreateDatabaseAsync("files", singleFile: true);
        Assert.That(Directory.Exists(Path.Combine(root, "databases", "shop")), Is.True);
        Assert.That(File.Exists(Path.Combine(root, "databases", "files.ztdb")), Is.True);
        await admin.Admin.SetUserAsync("ada", "ada-secret", isAdmin: false, new Dictionary<string, ZoneTreeSqlClientRole>
        {
          ["shop"] = ZoneTreeSqlClientRole.Write,
          ["files"] = ZoneTreeSqlClientRole.Read,
        });

        await using (var ada = await Connect("ada", "ada-secret"))
        await using (var session = await ada.OpenSessionAsync("shop"))
        {
          await session.ExecuteAsync("CREATE TABLE products (name TEXT)");
          await session.ExecuteAsync("INSERT INTO products VALUES ('Keyboard')");
        }

        // The server keeps an administrator.
        var last = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.RemoveUserAsync(Admin));
        Assert.That(last.Message, Does.Contain("at least one administrator"));
        last = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.SetUserAsync(Admin, null, isAdmin: false, null));
        Assert.That(last.Message, Does.Contain("at least one administrator"));
        var taken = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.CreateDatabaseAsync("x.ztdb"));
        Assert.That(taken.Message, Does.Contain(".ztdb"));
      }
      stop.Cancel();
      Assert.That(await run, Is.Zero);
      Assert.That(File.Exists(socket), Is.False, "The daemon removed its socket.");
    }

    // Started again, it serves what it made, to the users it made.
    using (var stop = new CancellationTokenSource())
    {
      var run = await Start(stop.Token);
      await using var admin = await Connect(Admin, AdminPassword);
      Assert.That((await admin.Admin.ListDatabasesAsync()).Select(d => d.Name), Is.EqualTo(new[] { "files", "main", "shop" }));
      await using (var ada = await Connect("ada", "ada-secret"))
      await using (var session = await ada.OpenSessionAsync("shop"))
        Assert.That(await session.ExecuteScalarAsync("SELECT name FROM products"), Is.EqualTo("Keyboard"));

      await admin.Admin.DropDatabaseAsync("files");
      Assert.That(File.Exists(Path.Combine(root, "databases", "files.ztdb")), Is.False);
      var ada2 = (await admin.Admin.ListUsersAsync()).Single(u => u.Name == "ada");
      Assert.That(ada2.Roles.Keys, Is.EqualTo(new[] { "shop" }), "A dropped database's roles go with it.");

      // A backup of a database the daemon serves opens as a database, under the data root.
      var backup = await admin.Admin.BackupDatabaseAsync("shop", "shop-copy");
      Assert.That(backup, Is.EqualTo(Path.Combine(root, "backups", "shop-copy")));
      var named = await admin.Admin.BackupDatabaseAsync("shop", singleFile: true);
      Assert.That(Path.GetFileName(named), Does.Match(@"^shop-\d{8}-\d{6}\.ztdb$"));
      var exists = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.BackupDatabaseAsync("shop", "shop-copy"));
      Assert.That(exists.Message, Does.Contain("exists already"));
      using (var copy = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = backup }))
      using (var check = copy.OpenSession())
        Assert.That(check.ExecuteScalar("SELECT name FROM products"), Is.EqualTo("Keyboard"));
      using (var copy = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = named, SingleFile = true }))
      using (var check = copy.OpenSession())
        Assert.That(check.ExecuteScalar("SELECT count(*) FROM products"), Is.EqualTo(1L));

      // An administrator's drain stops the daemon. The server is drained once it has its answer, but ztsqld can
      // close the connection before PureGate.Socket writes it: then DrainAsync returns null, as it says.
      await admin.Admin.DrainAsync(TimeSpan.FromSeconds(5));
      Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(30)), Is.Zero);
    }
  }

  [Test]
  public async Task WhatSqlMakesTheDaemonKeepsAcrossARestart()
  {
    Assert.That(await Init(), Is.Zero);
    using (var stop = new CancellationTokenSource())
    {
      var run = await Start(stop.Token);
      await using (var admin = await Connect(Admin, AdminPassword))
      {
        // A session needs a database: init made main, so everything else comes through SQL.
        await using var session = await admin.OpenSessionAsync("main");
        await session.ExecuteAsync("CREATE DATABASE shop");
        await session.ExecuteAsync("CREATE DATABASE IF NOT EXISTS files SINGLE FILE");
        Assert.That(Directory.Exists(Path.Combine(root, "databases", "shop")), Is.True);
        Assert.That(File.Exists(Path.Combine(root, "databases", "files.ztdb")), Is.True);
        await session.ExecuteAsync($"CREATE USER ada PASSWORD '{ZoneTreeSqlClientAdmin.CreatePasswordVerifier("ada-secret")}'");
        await session.ExecuteAsync("GRANT WRITE ON DATABASE shop TO ada");
        await session.ExecuteAsync("GRANT READ ON DATABASE files TO ada");

        await using (var ada = await Connect("ada", "ada-secret"))
        await using (var shop = await ada.OpenSessionAsync("shop"))
        {
          await shop.ExecuteAsync("CREATE TABLE products (name TEXT)");
          await shop.ExecuteAsync("INSERT INTO products VALUES ('Keyboard')");
        }

        // The daemon keeps an administrator; a connection cannot drop its own user.
        var last = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync($"ALTER USER {Admin} NOADMIN"));
        Assert.That(last.Message, Does.Contain("at least one administrator"));
        var own = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync($"DROP USER {Admin}"));
        Assert.That(own.Message, Does.Contain("is logged in as"));
        var taken = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("CREATE DATABASE \"x.ztdb\""));
        Assert.That(taken.Message, Does.Contain(".ztdb"));
      }
      stop.Cancel();
      Assert.That(await run, Is.Zero);
    }

    // Started again, it serves what SQL made, to the users SQL made, with their roles.
    using (var stop = new CancellationTokenSource())
    {
      var run = await Start(stop.Token);
      await using var admin = await Connect(Admin, AdminPassword);
      await using var session = await admin.OpenSessionAsync("main");
      Assert.That(await Column(session, "SELECT name FROM zt_databases()"), Is.EqualTo(new[] { "files", "main", "shop" }));
      Assert.That(await Column(session, "SELECT name || ':' || login FROM zt_users()"), Is.EqualTo(new[] { "ada:password", "root:password" }));
      Assert.That(await Column(session, "SELECT database || ':' || role FROM zt_grants() WHERE user = 'ada'"), Is.EqualTo(new[] { "files:read", "shop:write" }));
      await using (var ada = await Connect("ada", "ada-secret"))
      await using (var shop = await ada.OpenSessionAsync("shop"))
        Assert.That(await shop.ExecuteScalarAsync("SELECT name FROM products"), Is.EqualTo("Keyboard"));

      // BACKUP returns where the backup is, under the data root; DROP takes the database and its roles.
      Assert.That(await session.ExecuteScalarAsync("BACKUP DATABASE shop TO 'shop-copy'"), Is.EqualTo(Path.Combine(root, "backups", "shop-copy")));
      using (var copy = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = Path.Combine(root, "backups", "shop-copy") }))
      using (var check = copy.OpenSession())
        Assert.That(check.ExecuteScalar("SELECT name FROM products"), Is.EqualTo("Keyboard"));
      await session.ExecuteAsync("DROP DATABASE files");
      Assert.That(File.Exists(Path.Combine(root, "databases", "files.ztdb")), Is.False);
      Assert.That(await Column(session, "SELECT database FROM zt_grants() WHERE user = 'ada'"), Is.EqualTo(new[] { "shop" }));
      await session.ExecuteAsync("REVOKE ON DATABASE shop FROM ada");
      await session.ExecuteAsync("DROP USER ada");

      // SHUTDOWN stops the daemon, which may close the connection before its row arrives, as for admin.drain's answer.
      try
      {
        Assert.That(await session.ExecuteScalarAsync("SHUTDOWN WITH TIMEOUT 5"), Is.Zero);
      }
      catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Connection)
      {
      }
      Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(30)), Is.Zero);
    }

    // And once more: the drop, the revoke and the removal stayed.
    using (var stop = new CancellationTokenSource())
    {
      var run = await Start(stop.Token);
      await using (var admin = await Connect(Admin, AdminPassword))
      await using (var session = await admin.OpenSessionAsync("main"))
      {
        Assert.That(await Column(session, "SELECT name FROM zt_databases()"), Is.EqualTo(new[] { "main", "shop" }));
        Assert.That(await Column(session, "SELECT name FROM zt_users()"), Is.EqualTo(new[] { Admin }));
      }
      stop.Cancel();
      Assert.That(await run, Is.Zero);
    }
  }

  [Test]
  public async Task AnOfflineDatabaseReleasesItsFilesAndStaysOfflineAcrossARestart()
  {
    Assert.That(await Init(), Is.Zero);
    var shopPath = Path.Combine(root, "databases", "shop");
    var filesPath = Path.Combine(root, "databases", "files.ztdb");
    var moved = Path.Combine(directory.FullName, "moved");
    using (var stop = new CancellationTokenSource())
    {
      var run = await Start(stop.Token);
      await using (var admin = await Connect(Admin, AdminPassword))
      await using (var session = await admin.OpenSessionAsync("main"))
      {
        await session.ExecuteAsync("CREATE DATABASE shop; CREATE DATABASE files SINGLE FILE");
        await session.ExecuteAsync($"CREATE USER ada PASSWORD '{ZoneTreeSqlClientAdmin.CreatePasswordVerifier("ada-secret")}'");
        await session.ExecuteAsync("GRANT WRITE ON DATABASE shop TO ada; GRANT READ ON DATABASE files TO ada");
        foreach (var name in new[] { "shop", "files" })
        {
          await using var of = await admin.OpenSessionAsync(name);
          await of.ExecuteAsync("CREATE TABLE products (name TEXT); INSERT INTO products VALUES ('Keyboard')");
        }
        await session.ExecuteAsync("ALTER DATABASE shop SET OFFLINE; ALTER DATABASE files SET OFFLINE");

        // Closed: another process could open and change them while the daemon runs.
        foreach (var options in new[] { new ZoneTreeSqlOptions { DataDirectory = shopPath }, new ZoneTreeSqlOptions { DataDirectory = filesPath, SingleFile = true } })
        {
          using var database = ZoneTreeSqlDatabase.Open(options);
          using var direct = database.OpenSession();
          Assert.That(direct.ExecuteScalar("SELECT name FROM products"), Is.EqualTo("Keyboard"));
          direct.Execute("INSERT INTO products VALUES ('Mouse')");
        }
        await session.ExecuteAsync("ALTER DATABASE files SET ONLINE");
        await using var files = await admin.OpenSessionAsync("files");
        Assert.That(await files.ExecuteScalarAsync("SELECT group_concat(name) FROM products"), Is.EqualTo("Keyboard,Mouse"));
      }
      stop.Cancel();
      Assert.That(await run, Is.Zero);
    }

    using (var stop = new CancellationTokenSource())
    {
      var run = await Start(stop.Token);
      await using (var admin = await Connect(Admin, AdminPassword))
      await using (var session = await admin.OpenSessionAsync("main"))
      {
        Assert.That(await Column(session, "SELECT name || ':' || state FROM zt_databases()"), Is.EqualTo(new[] { "files:online", "main:online", "shop:offline" }));

        // Without its files it stays offline, and no empty database takes its place.
        Directory.Move(shopPath, moved);
        var gone = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("ALTER DATABASE shop SET ONLINE"));
        Assert.That(gone.Message, Does.Contain("has no files in"));
        Directory.CreateDirectory(shopPath);
        File.WriteAllText(Path.Combine(shopPath, ".DS_Store"), "left behind");
        Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("ALTER DATABASE shop SET ONLINE"), "A directory without a database in it.");
        Assert.That(Directory.EnumerateFileSystemEntries(shopPath).Count(), Is.EqualTo(1));
        Directory.Delete(shopPath, recursive: true);
        Directory.Move(moved, shopPath);
        await session.ExecuteAsync("ALTER DATABASE shop SET ONLINE");
        await using (var ada = await Connect("ada", "ada-secret"))
        await using (var shop = await ada.OpenSessionAsync("shop"))
          Assert.That(await shop.ExecuteScalarAsync("SELECT group_concat(name) FROM products"), Is.EqualTo("Keyboard,Mouse"), "Its data and its roles came back.");

        // Dropped while offline: one with its files, and one whose files were moved away.
        await session.ExecuteAsync("ALTER DATABASE files SET OFFLINE; DROP DATABASE files; ALTER DATABASE shop SET OFFLINE");
        Assert.That(File.Exists(filesPath), Is.False);
        Directory.Move(shopPath, moved);
        Directory.CreateDirectory(shopPath);
        await session.ExecuteAsync("DROP DATABASE shop");
        Assert.That(await Column(session, "SELECT database FROM zt_grants() WHERE user = 'ada'"), Is.Empty);
        Assert.That(Directory.Exists(moved), Is.True, "Files moved away are not the daemon's.");
      }
      stop.Cancel();
      Assert.That(await run, Is.Zero);
    }

    using (var stop = new CancellationTokenSource())
    {
      var run = await Start(stop.Token);
      await using (var admin = await Connect(Admin, AdminPassword))
        Assert.That(await admin.Admin.ListDatabasesAsync(), Is.EqualTo(new[] { new ZoneTreeSqlClientDatabaseInfo("main", 0) }), "The drops stayed, and the empty directory is no database.");
      stop.Cancel();
      Assert.That(await run, Is.Zero);
    }
  }

  [Test]
  public async Task AnOfflineDatabaseWithTwoOnDiskIsNeitherOpenedNorDropped()
  {
    Assert.That(await Init(), Is.Zero);
    var filePath = Path.Combine(root, "databases", "shop.ztdb");
    var directoryPath = Path.Combine(root, "databases", "shop");
    using var stop = new CancellationTokenSource();
    var run = await Start(stop.Token);
    await using (var admin = await Connect(Admin, AdminPassword))
    await using (var session = await admin.OpenSessionAsync("main"))
    {
      await session.ExecuteAsync("CREATE DATABASE shop SINGLE FILE; ALTER DATABASE shop SET OFFLINE");
      ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = directoryPath }).Dispose();
      foreach (var sql in new[] { "DROP DATABASE shop", "ALTER DATABASE shop SET ONLINE" })
      {
        var two = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync(sql), sql);
        Assert.That(two.Message, Does.Contain(filePath).And.Contain(directoryPath), sql);
      }
      Assert.That(File.Exists(filePath) && Directory.Exists(directoryPath), Is.True);
      Directory.Delete(directoryPath, recursive: true);
      await session.ExecuteAsync("ALTER DATABASE shop SET ONLINE");
    }
    stop.Cancel();
    Assert.That(await run, Is.Zero);
  }

  [Test]
  public async Task OnlyWhatTheEngineWouldOpenCountsAsADatabase()
  {
    Assert.That(await Init(), Is.Zero);
    var filePath = Path.Combine(root, "databases", "shop.ztdb");
    var directoryPath = Path.Combine(root, "databases", "shop");
    var notes = Path.Combine(directoryPath, "data", "notes.txt");
    using (var stop = new CancellationTokenSource())
    {
      var run = await Start(stop.Token);
      await using (var admin = await Connect(Admin, AdminPassword))
      await using (var session = await admin.OpenSessionAsync("main"))
      {
        await session.ExecuteAsync("CREATE DATABASE shop SINGLE FILE; ALTER DATABASE shop SET OFFLINE");
        // A copy cut short leaves its directories first.
        Directory.CreateDirectory(Path.GetDirectoryName(notes));
        await session.ExecuteAsync("ALTER DATABASE shop SET ONLINE");
        Assert.That(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(notes)), Is.Empty, "The file is the only database of the name.");

        await session.ExecuteAsync("ALTER DATABASE shop SET OFFLINE");
        File.Delete(filePath);
        var gone = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("ALTER DATABASE shop SET ONLINE"));
        Assert.That(gone.Message, Does.Contain("has no files in"));
        File.WriteAllText(notes, "not a database");
        await session.ExecuteAsync("DROP DATABASE shop");
        Assert.That(File.ReadAllText(notes), Is.EqualTo("not a database"), "A drop deletes a database's files only.");
      }
      stop.Cancel();
      Assert.That(await run, Is.Zero);
    }

    using (var stop = new CancellationTokenSource())
    {
      var run = await Start(stop.Token);
      await using (var admin = await Connect(Admin, AdminPassword))
        Assert.That((await admin.Admin.ListDatabasesAsync()).Select(d => d.Name), Is.EqualTo(new[] { "main" }));
      stop.Cancel();
      Assert.That(await run, Is.Zero);
      Assert.That(Directory.EnumerateFiles(Path.GetDirectoryName(notes)).Count(), Is.EqualTo(1), "Nothing opened there.");
    }
  }

  [Test]
  public async Task ALogThatCannotBeWrittenChangesNothing()
  {
    Assert.That(await Init(), Is.Zero);
    using var stop = new CancellationTokenSource();
    var run = await Start(stop.Token);
    var output = Log.Output;
    Log.Output = new FullDisk();
    try
    {
      await using var admin = await Connect(Admin, AdminPassword);
      await admin.Admin.CreateDatabaseAsync("shop");
      await admin.Admin.TakeDatabaseOfflineAsync("shop");
      Assert.That((await admin.Admin.ListDatabasesAsync()).Single(d => d.Name == "shop").IsOffline, Is.True);
      await admin.Admin.BringDatabaseOnlineAsync("shop");
      await using (var shop = await admin.OpenSessionAsync("shop"))
        Assert.That(await shop.ExecuteScalarAsync("SELECT 1"), Is.EqualTo(1L));
      await admin.Admin.DropDatabaseAsync("shop");
    }
    finally
    {
      Log.Output = output;
    }
    stop.Cancel();
    Assert.That(await run, Is.Zero);
  }

  sealed class FullDisk : StringWriter
  {
    public override void WriteLine(string value) => throw new IOException("No space left on device");
  }

  /// <summary>The first column of a query's rows, as text.</summary>
  static async Task<List<string>> Column(ZoneTreeSqlClientSession session, string sql)
  {
    var statement = session.Prepare(sql);
    var values = new List<string>();
    while (await statement.StepAsync())
      values.Add(statement.GetString(0));
    await statement.ResetAsync();
    return values;
  }

  [Test]
  public async Task SigtermDrainsADaemonProcess()
  {
    if (OperatingSystem.IsWindows())
      Assert.Ignore("SIGTERM is a POSIX signal.");
    Assert.That(await Init(), Is.Zero);
    var daemon = Path.Combine(AppContext.BaseDirectory, "ztsqld.dll");
    var start = new ProcessStartInfo(System.Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var arg in new[] { daemon, "run", "--data", root, "--listen", "unix:" + socket, "--drain-timeout", "1" })
      start.ArgumentList.Add(arg);
    using var process = Process.Start(start);
    var output = new StringBuilder();
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    process.OutputDataReceived += (_, e) =>
    {
      if (e.Data == null)
        return;
      lock (output)
        output.AppendLine(e.Data);
      if (e.Data.Contains(" ready ", StringComparison.Ordinal))
        ready.TrySetResult();
    };
    process.ErrorDataReceived += (_, e) =>
    {
      if (e.Data != null)
      {
        lock (output)
          output.AppendLine(e.Data);
      }
    };
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    try
    {
      await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
      await using (var admin = await Connect(Admin, AdminPassword))
      {
        await admin.Admin.CreateDatabaseAsync("shop");
        await using var committed = await admin.OpenSessionAsync("shop");
        await committed.ExecuteAsync("CREATE TABLE t (n INTEGER)");
        await committed.ExecuteAsync("INSERT INTO t VALUES (1)");
        // A transaction the drain waits for, then rolls back.
        await using var open = await admin.OpenSessionAsync("shop");
        await open.BeginTransactionAsync();
        await open.ExecuteAsync("INSERT INTO t VALUES (2)");

        Assert.That(Kill(process.Id, SigTerm), Is.Zero);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
      }
      Assert.That(process.ExitCode, Is.Zero, output.ToString());
      var log = output.ToString();
      Assert.That(log, Does.Contain("draining"));
      Assert.That(log, Does.Contain("drained interrupted=1"));
      Assert.That(log, Does.Contain("closed database name=shop"));
      Assert.That(log, Does.Contain("stopped"));
      Assert.That(File.Exists(socket), Is.False);

      // Closed cleanly: the committed row is there, the rolled back one is not.
      using var database = ZoneTreeSqlDatabase.Open(Path.Combine(root, "databases", "shop"));
      using var session = database.OpenSession();
      Assert.That(session.ExecuteScalar("SELECT count(*) FROM t WHERE n = 1"), Is.EqualTo(1L));
      Assert.That(session.ExecuteScalar("SELECT count(*) FROM t WHERE n = 2"), Is.Zero);
    }
    finally
    {
      if (!process.HasExited)
        process.Kill();
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public async Task TlsComesFromPemOrPfxFiles(bool pfx)
  {
    Assert.That(await Init(), Is.Zero);
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
    var names = new SubjectAlternativeNameBuilder();
    names.AddDnsName("localhost");
    names.AddIpAddress(IPAddress.Loopback);
    request.CertificateExtensions.Add(names.Build());
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
    using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    string[] tls;
    if (pfx)
    {
      var file = Path.Combine(directory.FullName, "server.pfx");
      File.WriteAllBytes(file, certificate.Export(X509ContentType.Pfx, "pfx-secret"));
      tls = ["--tls-pfx", file, "--tls-password", "pfx-secret"];
    }
    else
    {
      var certificateFile = Path.Combine(directory.FullName, "server.crt");
      var keyFile = Path.Combine(directory.FullName, "server.key");
      File.WriteAllText(certificateFile, certificate.ExportCertificatePem());
      File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem());
      tls = ["--tls-certificate", certificateFile, "--tls-key", keyFile];
    }

    using var stop = new CancellationTokenSource();
    var started = new TaskCompletionSource<ZoneTreeSqlServer>(TaskCreationOptions.RunContinuationsAsynchronously);
    var run = Cli.RunAsync(["run", "--data", root, "--listen", "127.0.0.1:0", .. tls], Environment(), stop.Token, s => started.TrySetResult(s));
    if (await Task.WhenAny(run, started.Task) == run)
      Assert.Fail($"ztsqld exited with {await run} before it served.");
    var port = ((IPEndPoint)(await started.Task).LocalEndPoints[0]).Port;
    using var trusted = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
    await using (var client = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
    {
      Host = "127.0.0.1",
      Port = port,
      User = Admin,
      Password = AdminPassword,
      Tls = ZoneTreeSqlTlsMode.VerifyFull,
      TlsRootCertificate = trusted,
    }))
    {
      Assert.That((await client.Admin.ListDatabasesAsync()).Select(d => d.Name), Is.EqualTo(new[] { "main" }), "A verified TLS connection.");
    }
    stop.Cancel();
    Assert.That(await run, Is.Zero);
  }

  [Test]
  public async Task AWrongTlsPasswordStopsTheStart()
  {
    Assert.That(await Init(), Is.Zero);
    var file = Path.Combine(directory.FullName, "server.pfx");
    using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
    {
      using var certificate = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256)
          .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
      File.WriteAllBytes(file, certificate.Export(X509ContentType.Pfx, "right"));
    }
    var exit = await Cli.RunAsync(["run", "--data", root, "--listen", "unix:" + socket, "--tls-pfx", file, "--tls-password", "wrong"], Environment(), default);
    Assert.That(exit, Is.EqualTo(1));
  }

  const int SigTerm = 15;

  [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
  private static partial int Kill(int pid, int signal);

  [Test]
  public void ReadinessGoesToTheNotifySocket()
  {
    if (OperatingSystem.IsWindows())
      Assert.Ignore("systemd is Linux's.");
    var path = Path.Combine(directory.FullName, "n.sock");
    using (var listener = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified))
    {
      listener.Bind(new UnixDomainSocketEndPoint(path));
      Assert.That(Systemd.Notify(path, "READY=1\nSTATUS=Serving"), Is.True);
      Assert.That(Receive(listener), Is.EqualTo("READY=1\nSTATUS=Serving"));
    }
    if (OperatingSystem.IsLinux())
    {
      // The abstract namespace: '@' in NOTIFY_SOCKET stands for the leading NUL.
      var name = "ztd-" + Guid.NewGuid().ToString("N");
      using var listener = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
      listener.Bind(new UnixDomainSocketEndPoint("\0" + name));
      Assert.That(Systemd.Notify("@" + name, "STOPPING=1"), Is.True);
      Assert.That(Receive(listener), Is.EqualTo("STOPPING=1"));
    }
    Assert.That(Systemd.Notify(null, "READY=1"), Is.False, "Outside systemd it does nothing.");
    Assert.That(Systemd.ListenSockets(Environment()), Is.Empty);
    Assert.That(Systemd.ListenSockets(Environment(("LISTEN_FDS", "1"), ("LISTEN_PID", "1"))), Is.Empty, "Sockets passed to another process are not ours.");
  }

  static string Receive(Socket socket)
  {
    socket.ReceiveTimeout = 5000;
    var buffer = new byte[256];
    var count = socket.Receive(buffer);
    return Encoding.UTF8.GetString(buffer, 0, count);
  }
}
