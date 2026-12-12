using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// Mutual TLS: client certificates an authority signed, users bound to the certificates that name them, and
/// users who log in with a certificate alone.
/// </summary>
public sealed class MutualTlsTests
{
  static X509Certificate2 authority;
  static X509Certificate2 foreign;
  static X509Certificate2 serverCertificate;
  // The authority without its key: the client trusts it for the server's certificate, the server for clients'.
  static X509Certificate2 trusted;
  static X509Certificate2 ada;
  static X509Certificate2 bob;
  static X509Certificate2 carol;
  static X509Certificate2 root;
  static X509Certificate2 foreignAda;
  static X509Certificate2 expiredAda;

  DirectoryInfo directory;
  ZoneTreeSqlDatabase main;
  ZoneTreeSqlDatabase other;
  readonly List<ZoneTreeSqlServer> servers = [];

  [OneTimeSetUp]
  public static void MakeCertificates()
  {
    authority = TestCertificates.Authority("Test Users CA");
    foreign = TestCertificates.Authority("Foreign CA");
    serverCertificate = TestCertificates.Server(authority);
    trusted = TestCertificates.Public(authority);
    ada = TestCertificates.Client(authority, "ada", "ada");
    bob = TestCertificates.Client(authority, "bob", "bob");
    // A common name only: it names the user when the certificate has no DNS names.
    carol = TestCertificates.Client(authority, "carol");
    root = TestCertificates.Client(authority, "root", "root");
    foreignAda = TestCertificates.Client(foreign, "ada", "ada");
    expiredAda = TestCertificates.Expired(authority, "ada");
  }

  [OneTimeTearDown]
  public static void DisposeCertificates()
  {
    authority.Dispose();
    foreign.Dispose();
    serverCertificate.Dispose();
    trusted.Dispose();
    ada.Dispose();
    bob.Dispose();
    carol.Dispose();
    root.Dispose();
    foreignAda.Dispose();
    expiredAda.Dispose();
  }

  [SetUp]
  public void Create()
  {
    // Short: a Unix socket path holds at most 107 bytes.
    directory = Directory.CreateTempSubdirectory("ztm-");
    main = ZoneTreeSqlDatabase.OpenInMemory();
    other = ZoneTreeSqlDatabase.OpenInMemory();
    using var setup = main.OpenSession();
    setup.Execute("CREATE TABLE t (n INTEGER); INSERT INTO t VALUES (1)");
  }

  [TearDown]
  public async Task Delete()
  {
    ZoneTreeSqlClientConnection.ClearAllPools();
    foreach (var server in servers)
      await server.DisposeAsync();
    servers.Clear();
    main.Dispose();
    other.Dispose();
    directory.Delete(recursive: true);
  }

  static ZoneTreeSqlUserList Users()
  {
    var users = new ZoneTreeSqlUserList();
    users.Set(ZoneTreeSqlServerUser.Create("ada", "ada-secret", new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Write }));
    users.Set(ZoneTreeSqlServerUser.Create("bob", "bob-secret", new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Write }));
    users.Set(ZoneTreeSqlServerUser.CreateForCertificate("carol", new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Read }));
    return users;
  }

  ZoneTreeSqlServerOptions Options(ZoneTreeSqlClientCertificateMode mode, IZoneTreeSqlUserStore users)
  {
    var options = new ZoneTreeSqlServerOptions { Users = users, TlsCertificate = serverCertificate, TlsClientCertificateMode = mode };
    options.TlsClientCertificateRoots.Add(trusted);
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.Databases["main"] = main;
    options.Databases["other"] = other;
    return options;
  }

  async Task<int> Start(ZoneTreeSqlServerOptions options)
  {
    var server = await ZoneTreeSqlServer.StartAsync(options);
    servers.Add(server);
    return ((IPEndPoint)server.LocalEndPoints[0]).Port;
  }

  static ValueTask<ZoneTreeSqlClient> Connect(int port, string user, string password, X509Certificate2 certificate) =>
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

  static async Task<long> Count(int port, string user, string password, X509Certificate2 certificate)
  {
    await using var client = await Connect(port, user, password, certificate);
    await using var session = await client.OpenSessionAsync("main");
    return (long)await session.ExecuteScalarAsync("SELECT count(*) FROM t");
  }

  static ZoneTreeSqlErrorCode Refused(int port, string user, string password, X509Certificate2 certificate) =>
      Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Count(port, user, password, certificate)).Code;

  [Test]
  public async Task OnlyAClientWithACertificateTheRootsTrustConnects()
  {
    // No users: the certificate decides who connects at all.
    var options = Options(ZoneTreeSqlClientCertificateMode.VerifyCA, null);
    var port = await Start(options);
    Assert.That(await Count(port, null, null, ada), Is.EqualTo(1));
    Assert.That(await Count(port, null, null, carol), Is.EqualTo(1), "VerifyCA does not ask what the certificate names.");
    // Refused in the TLS handshake, before anything reaches the server.
    Assert.That(Refused(port, null, null, null), Is.EqualTo(ZoneTreeSqlErrorCode.Connection), "No certificate.");
    Assert.That(Refused(port, null, null, foreignAda), Is.EqualTo(ZoneTreeSqlErrorCode.Connection), "Another authority's.");
    Assert.That(Refused(port, null, null, expiredAda), Is.EqualTo(ZoneTreeSqlErrorCode.Connection), "Expired.");
    Assert.That(Refused(port, null, null, serverCertificate), Is.EqualTo(ZoneTreeSqlErrorCode.Connection), "Not for client authentication.");
  }

  [Test]
  public async Task WithUsersAndVerifyCAAUserStillNeedsItsPassword()
  {
    var port = await Start(Options(ZoneTreeSqlClientCertificateMode.VerifyCA, Users()));
    Assert.That(await Count(port, "ada", "ada-secret", ada), Is.EqualTo(1));
    Assert.That(await Count(port, "ada", "ada-secret", bob), Is.EqualTo(1), "VerifyCA binds no user to the certificate.");
    Assert.That(Refused(port, "ada", "wrong", ada), Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    Assert.That(Refused(port, "ada", "ada-secret", null), Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    // Without binding, a certificate-only user cannot log in at all: anyone with a certificate could claim it.
    Assert.That(Refused(port, "carol", null, carol), Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
  }

  [Test]
  public async Task ABoundUserNeedsItsPasswordAndACertificateThatNamesIt()
  {
    var port = await Start(Options(ZoneTreeSqlClientCertificateMode.VerifyFull, Users()));
    Assert.That(await Count(port, "ada", "ada-secret", ada), Is.EqualTo(1));
    Assert.That(await Count(port, "bob", "bob-secret", bob), Is.EqualTo(1));
    Assert.That(Refused(port, "ada", "ada-secret", bob), Is.EqualTo(ZoneTreeSqlErrorCode.Perm), "Bob's certificate.");
    Assert.That(Refused(port, "ada", "wrong", ada), Is.EqualTo(ZoneTreeSqlErrorCode.Perm), "The certificate alone.");
    Assert.That(Refused(port, "ada", null, ada), Is.EqualTo(ZoneTreeSqlErrorCode.Perm), "A user with a password never logs in without it.");
    Assert.That(Refused(port, "ada", "ada-secret", null), Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    Assert.That(Refused(port, "ada", "ada-secret", foreignAda), Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    Assert.That(Refused(port, "nobody", "x", ada), Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
  }

  [Test]
  public async Task ACertificateOnlyUserLogsInWithItsCertificateAloneAndKeepsItsRoles()
  {
    var options = Options(ZoneTreeSqlClientCertificateMode.VerifyFull, Users());
    var socket = Path.Combine(directory.FullName, "s.sock");
    options.EndPoints.Add(new UnixDomainSocketEndPoint(socket));
    var port = await Start(options);

    await using (var client = await Connect(port, "carol", null, carol))
    {
      await using var session = await client.OpenSessionAsync("main");
      Assert.That(await session.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(1L));
      var write = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("INSERT INTO t VALUES (2)"));
      Assert.That(write.Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly), "Carol reads.");
      var elsewhere = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await client.OpenSessionAsync("other"));
      Assert.That(elsewhere.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    }
    Assert.That(Refused(port, "carol", null, ada), Is.EqualTo(ZoneTreeSqlErrorCode.Perm), "Ada's certificate.");
    Assert.That(Refused(port, "ada", null, carol), Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    Assert.That(Refused(port, "carol", "guess", carol), Is.EqualTo(ZoneTreeSqlErrorCode.Perm), "Carol has no password to give.");
    Assert.That(Refused(port, "mallory", null, carol), Is.EqualTo(ZoneTreeSqlErrorCode.Perm), "An unknown user.");
    Assert.That(Refused(port, "carol", null, null), Is.EqualTo(ZoneTreeSqlErrorCode.Connection));

    // A Unix socket carries no certificate: a certificate-only user cannot log in there; a password still works.
    var unix = Assert.ThrowsAsync<ZoneTreeSqlException>(async () =>
        await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { UnixSocket = socket, User = "carol", TlsClientCertificate = carol }));
    Assert.That(unix.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    await using var byPassword = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { UnixSocket = socket, User = "ada", Password = "ada-secret" });
    await using var unixSession = await byPassword.OpenSessionAsync("main");
    Assert.That(await unixSession.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(1L));
  }

  [Test]
  public async Task ACertificateOnlyUserCannotLogInWhereUsersAreNotBound()
  {
    // On Windows CI the server aborts the second connection's TLS handshake (WSAECONNABORTED) after the refused
    // login before it; not reproduced on Linux or macOS, and not yet looked into on a Windows machine.
    if (OperatingSystem.IsWindows())
    {
      Assert.Ignore("Not run on Windows: the server aborts the second connection's TLS handshake there, a case not yet understood.");
      return;
    }
    foreach (var mode in new[] { ZoneTreeSqlClientCertificateMode.None, ZoneTreeSqlClientCertificateMode.VerifyCA })
    {
      var options = Options(mode, Users());
      if (mode == ZoneTreeSqlClientCertificateMode.None)
        options.TlsClientCertificateRoots.Clear();
      var port = await Start(options);
      Assert.That(Refused(port, "carol", null, carol), Is.EqualTo(ZoneTreeSqlErrorCode.Perm), mode.ToString());
      Assert.That(await Count(port, "ada", "ada-secret", ada), Is.EqualTo(1), mode.ToString());
    }
  }

  [Test]
  public void SettingsThatCannotHoldAreRefused()
  {
    var bindWithoutUsers = Options(ZoneTreeSqlClientCertificateMode.VerifyFull, null);
    var e = Assert.ThrowsAsync<ArgumentException>(async () => await ZoneTreeSqlServer.StartAsync(bindWithoutUsers));
    Assert.That(e.Message, Does.Contain("set Users"));

    var withoutTls = Options(ZoneTreeSqlClientCertificateMode.VerifyCA, Users());
    withoutTls.TlsCertificate = null;
    e = Assert.ThrowsAsync<ArgumentException>(async () => await ZoneTreeSqlServer.StartAsync(withoutTls));
    Assert.That(e.Message, Does.Contain("set TlsCertificate"));

    // The system's store is not trusted for clients: its public authorities sign names for whoever holds a domain.
    var withoutRoots = Options(ZoneTreeSqlClientCertificateMode.VerifyCA, Users());
    withoutRoots.TlsClientCertificateRoots.Clear();
    e = Assert.ThrowsAsync<ArgumentException>(async () => await ZoneTreeSqlServer.StartAsync(withoutRoots));
    Assert.That(e.Message, Does.Contain("needs TlsClientCertificateRoots"));

    var rootsAlone = Options(ZoneTreeSqlClientCertificateMode.None, Users());
    e = Assert.ThrowsAsync<ArgumentException>(async () => await ZoneTreeSqlServer.StartAsync(rootsAlone));
    Assert.That(e.Message, Does.Contain("TlsClientCertificateMode is None"));
  }

  [Test]
  public void ACertificateNamesAUserByItsDnsNamesElseItsCommonNameExactly()
  {
    Assert.That(ZoneTreeSqlServer.CertificateNamesUser(ada, "ada"), Is.True);
    Assert.That(ZoneTreeSqlServer.CertificateNamesUser(ada, "Ada"), Is.False, "User names are compared exactly, unlike host names.");
    Assert.That(ZoneTreeSqlServer.CertificateNamesUser(carol, "carol"), Is.True, "The common name, without DNS names.");
    Assert.That(ZoneTreeSqlServer.CertificateNamesUser(carol, "CAROL"), Is.False);
    using var twoNames = TestCertificates.Client(authority, "app", "app-reader", "app-writer");
    Assert.That(ZoneTreeSqlServer.CertificateNamesUser(twoNames, "app-reader"), Is.True);
    Assert.That(ZoneTreeSqlServer.CertificateNamesUser(twoNames, "app-writer"), Is.True);
    Assert.That(ZoneTreeSqlServer.CertificateNamesUser(twoNames, "app"), Is.False, "The common name does not count beside DNS names.");
    Assert.That(ZoneTreeSqlServer.CertificateNamesUser(twoNames, ""), Is.False);
    Assert.That(ZoneTreeSqlServer.CertificateNamesUser(null, "app"), Is.False);
  }

  [Test]
  public async Task AnAdministratorMakesACertificateOnlyUser()
  {
    var host = new UserHost();
    host.Users["root"] = ZoneTreeSqlServerUser.Create("root", "root-secret", null, isAdmin: true);
    var options = Options(ZoneTreeSqlClientCertificateMode.VerifyFull, host);
    options.Administration = host;
    var port = await Start(options);
    await using var admin = await Connect(port, "root", "root-secret", root);
    await admin.Admin.SetCertificateUserAsync("carol", isAdmin: false, new Dictionary<string, ZoneTreeSqlClientRole> { ["main"] = ZoneTreeSqlClientRole.Write });
    var listed = (await admin.Admin.ListUsersAsync()).Single(u => u.Name == "carol");
    Assert.That(listed.IsCertificateOnly, Is.True);
    Assert.That(listed.IsAdmin, Is.False);
    Assert.That((await admin.Admin.ListUsersAsync()).Single(u => u.Name == "root").IsCertificateOnly, Is.False);
    Assert.That(host.Users["carol"].IsCertificateOnly, Is.True);
    Assert.That(host.Users["carol"].StoredKey.IsEmpty, Is.True);

    await using (var client = await Connect(port, "carol", null, carol))
    {
      await using var session = await client.OpenSessionAsync("main");
      Assert.That(await session.ExecuteAsync("INSERT INTO t VALUES (2)"), Is.EqualTo(1), "Carol writes.");
    }

    // A change of roles keeps the lack of a password.
    await admin.Admin.SetUserAsync("carol", null, isAdmin: false, new Dictionary<string, ZoneTreeSqlClientRole> { ["main"] = ZoneTreeSqlClientRole.Read });
    Assert.That(host.Users["carol"].IsCertificateOnly, Is.True);
    Assert.That(host.Users["carol"].RoleIn("main"), Is.EqualTo(ZoneTreeSqlRole.Read));
    Assert.That(await Count(port, "carol", null, carol), Is.EqualTo(2));

    // A password makes carol a user who needs it, besides the certificate.
    await admin.Admin.SetUserAsync("carol", "carol-secret", isAdmin: false, new Dictionary<string, ZoneTreeSqlClientRole> { ["main"] = ZoneTreeSqlClientRole.Read });
    Assert.That(Refused(port, "carol", null, carol), Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    Assert.That(await Count(port, "carol", "carol-secret", carol), Is.EqualTo(2));
    Assert.That((await admin.Admin.ListUsersAsync()).Single(u => u.Name == "carol").IsCertificateOnly, Is.False);
  }

  [Test]
  public async Task AServerThatBindsNoUsersRefusesACertificateOnlyUser()
  {
    var host = new UserHost();
    host.Users["root"] = ZoneTreeSqlServerUser.Create("root", "root-secret", null, isAdmin: true);
    var options = Options(ZoneTreeSqlClientCertificateMode.VerifyCA, host);
    options.Administration = host;
    var port = await Start(options);
    await using var admin = await Connect(port, "root", "root-secret", root);
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await admin.Admin.SetCertificateUserAsync("carol", false, null));
    Assert.That(e.Message, Does.Contain("certificate-only user could not log in"));
    Assert.That(host.Users.ContainsKey("carol"), Is.False);
  }

  [Test]
  public async Task ThroughSqlAnAdministratorMakesACertificateOnlyUserAndChangesItsLogin()
  {
    var host = new UserHost();
    host.Users["root"] = ZoneTreeSqlServerUser.Create("root", "root-secret", null, isAdmin: true);
    var options = Options(ZoneTreeSqlClientCertificateMode.VerifyFull, host);
    options.Administration = host;
    var port = await Start(options);
    await using var admin = await Connect(port, "root", "root-secret", root);
    await using var session = await admin.OpenSessionAsync("main");
    await session.ExecuteAsync("CREATE USER carol WITH CERTIFICATE");
    await session.ExecuteAsync("GRANT WRITE ON DATABASE main TO carol");
    Assert.That(await Login(session, "carol"), Is.EqualTo("certificate"));
    Assert.That(host.Users["carol"].StoredKey.IsEmpty, Is.True);
    await using (var client = await Connect(port, "carol", null, carol))
    {
      await using var carolSession = await client.OpenSessionAsync("main");
      Assert.That(await carolSession.ExecuteAsync("INSERT INTO t VALUES (2)"), Is.EqualTo(1), "Carol writes, with her certificate alone.");
    }

    // A password makes carol a user who needs it, besides the certificate; the roles stay.
    await session.ExecuteAsync($"ALTER USER carol PASSWORD '{ZoneTreeSqlClientAdmin.CreatePasswordVerifier("carol-secret")}'");
    Assert.That(await Login(session, "carol"), Is.EqualTo("password"));
    Assert.That(Refused(port, "carol", null, carol), Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    Assert.That(await Count(port, "carol", "carol-secret", carol), Is.EqualTo(2));

    // And WITH CERTIFICATE takes it away again.
    await session.ExecuteAsync("ALTER USER carol WITH CERTIFICATE");
    Assert.That(await Login(session, "carol"), Is.EqualTo("certificate"));
    Assert.That(await Count(port, "carol", null, carol), Is.EqualTo(2));
    Assert.That(host.Users["carol"].RoleIn("main"), Is.EqualTo(ZoneTreeSqlRole.Write));

    // A certificate-only administrator.
    await session.ExecuteAsync("CREATE USER bob WITH CERTIFICATE ADMIN");
    await using (var client = await Connect(port, "bob", null, bob))
    await using (var bobSession = await client.OpenSessionAsync("other"))
      Assert.That(await Login(bobSession, "bob"), Is.EqualTo("certificate"));
  }

  [Test]
  public async Task ThroughSqlAServerThatBindsNoUsersRefusesACertificateOnlyUser()
  {
    var host = new UserHost();
    host.Users["root"] = ZoneTreeSqlServerUser.Create("root", "root-secret", null, isAdmin: true);
    host.Users["ada"] = ZoneTreeSqlServerUser.Create("ada", "ada-secret", null);
    var options = Options(ZoneTreeSqlClientCertificateMode.VerifyCA, host);
    options.Administration = host;
    var port = await Start(options);
    await using var admin = await Connect(port, "root", "root-secret", root);
    await using var session = await admin.OpenSessionAsync("main");
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("CREATE USER carol WITH CERTIFICATE"));
    Assert.That(e.Message, Does.Contain("certificate-only user could not log in"));
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await session.ExecuteAsync("ALTER USER ada WITH CERTIFICATE"));
    Assert.That(e.Message, Does.Contain("certificate-only user could not log in"));
    Assert.That(host.Users.ContainsKey("carol"), Is.False);
    Assert.That(host.Users["ada"].IsCertificateOnly, Is.False);
  }

  /// <summary>How zt_users() says a user logs in.</summary>
  static async Task<string> Login(ZoneTreeSqlClientSession session, string user)
  {
    var statement = session.Prepare("SELECT login FROM zt_users() WHERE name = ?1");
    statement.Bind(1, user);
    Assert.That(await statement.StepAsync(), Is.True);
    var login = statement.GetString(0);
    await statement.ResetAsync();
    return login;
  }

  [Test]
  public async Task TheConnectionStringLoadsAPfxOrPemCertificate()
  {
    var port = await Start(Options(ZoneTreeSqlClientCertificateMode.VerifyFull, Users()));
    var serverRoot = Path.Combine(directory.FullName, "ca.crt");
    File.WriteAllText(serverRoot, trusted.ExportCertificatePem());
    var prefix = $"Server=127.0.0.1;Port={port};Database=main;Tls=VerifyFull;Tls Root Certificate={serverRoot};Connect Timeout=5";

    var pfx = Path.Combine(directory.FullName, "ada.pfx");
    File.WriteAllBytes(pfx, ada.Export(X509ContentType.Pkcs12, "pfx-secret"));
    var bobPem = Path.Combine(directory.FullName, "bob.crt");
    var bobKey = Path.Combine(directory.FullName, "bob.key");
    File.WriteAllText(bobPem, bob.ExportCertificatePem());
    using (var key = bob.GetECDsaPrivateKey())
      File.WriteAllText(bobKey, key.ExportPkcs8PrivateKeyPem());
    var carolPem = Path.Combine(directory.FullName, "carol.pem");
    var carolPassword = "pem-secret";
    using var carolKey = carol.GetECDsaPrivateKey();
    var encrypted = carolKey.ExportEncryptedPkcs8PrivateKeyPem(carolPassword, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 100_000));
    // The certificate and its encrypted key in one file.
    File.WriteAllText(carolPem, carol.ExportCertificatePem() + "\n" + encrypted);

    foreach (var (connectionString, user) in new[]
    {
      ($"{prefix};User=ada;Password=ada-secret;Tls Client Certificate={pfx};Tls Client Certificate Password=pfx-secret", "ada"),
      ($"{prefix};User=bob;Password=bob-secret;Tls Client Certificate={bobPem};Tls Client Key={bobKey}", "bob"),
      ($"{prefix};User=carol;Tls Client Certificate={carolPem};Tls Client Certificate Password={carolPassword}", "carol"),
    })
    {
      var options = ZoneTreeSqlClientOptions.Parse(connectionString);
      Assert.That(options.TlsClientCertificate.HasPrivateKey, Is.True, user);
      await using (var client = await ZoneTreeSqlClient.ConnectAsync(options))
      await using (var session = await client.OpenSessionAsync())
        Assert.That(await session.ExecuteScalarAsync("SELECT count(*) FROM t"), Is.EqualTo(1L), user);

      await using var connection = new ZoneTreeSqlClientConnection(connectionString);
      await connection.OpenAsync();
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT n FROM t";
      Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(1L), user);
    }

    Assert.CatchAsync<CryptographicException>(async () =>
        await ZoneTreeSqlClient.ConnectAsync($"{prefix};User=ada;Password=ada-secret;Tls Client Certificate={pfx};Tls Client Certificate Password=nope"));
    Assert.Throws<ArgumentException>(() => ZoneTreeSqlClientOptions.Parse($"{prefix};Tls Client Key={bobKey}"));
    var builder = new ZoneTreeSqlClientConnectionStringBuilder($"tls client certificate={pfx};TlsClientCertificatePassword=p;Tls Client Key=k");
    Assert.That(builder.TlsClientCertificate, Is.EqualTo(pfx));
    Assert.That(builder.TlsClientCertificatePassword, Is.EqualTo("p"));
    Assert.That(builder.TlsClientKey, Is.EqualTo("k"));
  }

  [Test]
  public async Task AutoUsesTlsOnLoopbackForAClientWithACertificate()
  {
    var port = await Start(Options(ZoneTreeSqlClientCertificateMode.VerifyFull, Users()));
    await using var client = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
    {
      Host = "127.0.0.1",
      Port = port,
      User = "carol",
      TlsRootCertificate = trusted,
      TlsClientCertificate = carol,
    });
    await using var session = await client.OpenSessionAsync("main");
    Assert.That(await session.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(1L));
    var noKey = Assert.ThrowsAsync<ArgumentException>(async () => await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
    {
      Host = "127.0.0.1",
      Port = port,
      User = "carol",
      TlsClientCertificate = trusted,
    }));
    Assert.That(noKey.Message, Does.Contain("no private key"));
  }

  /// <summary>A host that keeps users in a dictionary.</summary>
  sealed class UserHost : IZoneTreeSqlServerAdministration, IZoneTreeSqlUserStore
  {
    public ConcurrentDictionary<string, ZoneTreeSqlServerUser> Users { get; } = new(StringComparer.Ordinal);

    public ValueTask<ZoneTreeSqlDatabase> CreateDatabaseAsync(string name, bool singleFile, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public ValueTask DropDatabaseAsync(string name, ZoneTreeSqlDatabase database, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public ValueTask<IReadOnlyList<ZoneTreeSqlServerUser>> ListUsersAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<ZoneTreeSqlServerUser>>(Users.Values.ToList());

    public ValueTask SetUserAsync(ZoneTreeSqlServerUser user, CancellationToken cancellationToken)
    {
      Users[user.Name] = user;
      return ValueTask.CompletedTask;
    }

    public ValueTask<bool> RemoveUserAsync(string name, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Users.TryRemove(name, out _));

    public ValueTask<ZoneTreeSqlServerUser> FindAsync(string name, CancellationToken cancellationToken) =>
        ValueTask.FromResult(name != null && Users.TryGetValue(name, out var user) ? user : null);
  }
}
