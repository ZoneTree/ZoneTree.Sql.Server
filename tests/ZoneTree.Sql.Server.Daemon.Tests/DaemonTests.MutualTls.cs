using System.Net;
using System.Security.Cryptography.X509Certificates;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Server.Tests;

namespace ZoneTree.Sql.Server.Daemon.Tests;

/// <summary>ztsqld with mutual TLS, and certificate-only users in <c>_system</c>.</summary>
public sealed partial class DaemonTests
{
  [Test]
  public async Task MutualTlsBindsUsersAndKeepsCertificateOnlyUsers()
  {
    Assert.That(await Init(), Is.Zero);
    using var authority = TestCertificates.Authority("ztsqld clients");
    using var server = TestCertificates.Server(authority);
    using var trusted = TestCertificates.Public(authority);
    using var app = TestCertificates.Client(authority, "app", "app");
    using var rootCertificate = TestCertificates.Client(authority, Admin, Admin);
    var certificateFile = Path.Combine(directory.FullName, "server.crt");
    var keyFile = Path.Combine(directory.FullName, "server.key");
    var caFile = Path.Combine(directory.FullName, "clients.pem");
    File.WriteAllText(certificateFile, server.ExportCertificatePem());
    using (var key = server.GetECDsaPrivateKey())
      File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem());
    File.WriteAllText(caFile, trusted.ExportCertificatePem());
    string[] args =
    [
      "run", "--data", root, "--listen", "127.0.0.1:0", "--listen", "unix:" + socket, "--tls-certificate", certificateFile, "--tls-key", keyFile,
      "--tls-client-certificates", "verify-full", "--tls-client-ca", caFile,
    ];

    async Task<(Task<int> Run, int Port)> Run(CancellationToken stop)
    {
      var started = new TaskCompletionSource<ZoneTreeSqlServer>(TaskCreationOptions.RunContinuationsAsynchronously);
      var run = Cli.RunAsync(args, Environment(), stop, s => started.TrySetResult(s));
      if (await Task.WhenAny(run, started.Task) == run)
        Assert.Fail($"ztsqld exited with {await run} before it served.");
      var port = ((IPEndPoint)(await started.Task).LocalEndPoints.First(e => e is IPEndPoint)).Port;
      return (run, port);
    }

    ValueTask<ZoneTreeSqlClient> OverTls(int port, string user, string password, X509Certificate2 certificate) =>
        ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
        {
          Host = "127.0.0.1",
          Port = port,
          User = user,
          Password = password,
          Tls = ZoneTreeSqlTlsMode.VerifyFull,
          TlsRootCertificate = trusted,
          TlsClientCertificate = certificate,
          ConnectTimeout = TimeSpan.FromSeconds(5),
        });

    using (var stop = new CancellationTokenSource())
    {
      var (run, port) = await Run(stop.Token);
      // The administrator works over the Unix socket with its password, and over TLS with its certificate too.
      await using (var admin = await Connect(Admin, AdminPassword))
      {
        await admin.Admin.CreateDatabaseAsync("shop");
        await admin.Admin.SetCertificateUserAsync("app", isAdmin: false, new Dictionary<string, ZoneTreeSqlClientRole> { ["shop"] = ZoneTreeSqlClientRole.Write });
      }
      await using (var admin = await OverTls(port, Admin, AdminPassword, rootCertificate))
        Assert.That((await admin.Admin.ListUsersAsync()).Single(u => u.Name == "app").IsCertificateOnly, Is.True);
      var noCertificate = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await OverTls(port, Admin, AdminPassword, null));
      Assert.That(noCertificate.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
      var notNamed = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await OverTls(port, Admin, AdminPassword, app));
      Assert.That(notNamed.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm));

      await using (var client = await OverTls(port, "app", null, app))
      await using (var session = await client.OpenSessionAsync("shop"))
      {
        await session.ExecuteAsync("CREATE TABLE orders (n INTEGER)");
        await session.ExecuteAsync("INSERT INTO orders VALUES (1)");
      }
      var unix = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Connect("app", null));
      Assert.That(unix.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm), "A Unix socket carries no certificate.");
      stop.Cancel();
      Assert.That(await run, Is.Zero);
    }

    // Started again, the user is still certificate-only.
    using (var stop = new CancellationTokenSource())
    {
      var (run, port) = await Run(stop.Token);
      await using (var client = await OverTls(port, "app", null, app))
      await using (var session = await client.OpenSessionAsync("shop"))
        Assert.That(await session.ExecuteScalarAsync("SELECT count(*) FROM orders"), Is.EqualTo(1L));
      var password = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await OverTls(port, "app", "guess", app));
      Assert.That(password.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
      stop.Cancel();
      Assert.That(await run, Is.Zero);
    }
  }

  [Test]
  public async Task CertificateOnlyUsersAreKeptAndTheUsersDirectoryStaysPrivate()
  {
    var path = Path.Combine(directory.FullName, "_system");
    var ada = ZoneTreeSqlServerUser.Create("ada", "ada-secret", new Dictionary<string, ZoneTreeSqlRole>(), isAdmin: true);
    using (var system = SystemDatabase.Create(path, ada))
      system.SetUser(ZoneTreeSqlServerUser.CreateForCertificate("app", new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Write }));
    // A data root copied or restored with looser modes.
    if (!OperatingSystem.IsWindows())
      File.SetUnixFileMode(path, (UnixFileMode)Convert.ToInt32("755", 8));

    using (var system = SystemDatabase.Open(path))
    {
      var app = await system.FindAsync("app", default);
      Assert.That(app.IsCertificateOnly, Is.True);
      Assert.That(app.RoleIn("shop"), Is.EqualTo(ZoneTreeSqlRole.Write));
      var kept = await system.FindAsync("ada", default);
      Assert.That(kept.IsCertificateOnly, Is.False);
      Assert.That(kept.StoredKey.ToArray(), Is.EqualTo(ada.StoredKey.ToArray()));
      // Dropping a database keeps a certificate-only user so.
      system.RemoveRolesOn("shop");
      app = await system.FindAsync("app", default);
      Assert.That(app.IsCertificateOnly, Is.True);
      Assert.That(app.RoleIn("shop"), Is.EqualTo(ZoneTreeSqlRole.None));
    }
    if (!OperatingSystem.IsWindows())
      Assert.That(File.GetUnixFileMode(path), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
  }

  [Test]
  public async Task InitKeepsTheUsersDirectoryPrivate()
  {
    Assert.That(await Init(), Is.Zero);
    var path = Path.Combine(root, "_system");
    if (OperatingSystem.IsWindows())
    {
      using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
      Assert.That(WindowsPaths.HasPrivateAccess(path, identity.User), Is.True);
      return;
    }
    Assert.That(File.GetUnixFileMode(path), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
  }
}
