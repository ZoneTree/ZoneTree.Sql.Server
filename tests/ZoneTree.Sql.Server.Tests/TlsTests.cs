using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>TLS on TCP endpoints, and what each client mode checks of the server's certificate.</summary>
public sealed class TlsTests
{
  static X509Certificate2 SelfSigned(params string[] names)
  {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest($"CN={names[0]}", key, HashAlgorithmName.SHA256);
    var san = new SubjectAlternativeNameBuilder();
    foreach (var name in names)
    {
      if (IPAddress.TryParse(name, out var ip))
        san.AddIpAddress(ip);
      else
        san.AddDnsName(name);
    }
    request.CertificateExtensions.Add(san.Build());
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
    var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    // A key the TLS stack can use on every platform.
    return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
  }

  static async Task<(ZoneTreeSqlServer Server, ZoneTreeSqlDatabase Database, int Port)> Start(X509Certificate2 certificate)
  {
    var database = ZoneTreeSqlDatabase.OpenInMemory();
    var options = new ZoneTreeSqlServerOptions { TlsCertificate = certificate };
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.Databases["main"] = database;
    var server = await ZoneTreeSqlServer.StartAsync(options);
    return (server, database, ((IPEndPoint)server.LocalEndPoints[0]).Port);
  }

  static async Task<long> Query(string host, int port, ZoneTreeSqlTlsMode mode, X509Certificate2 root = null)
  {
    await using var client = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
    {
      Host = host,
      Port = port,
      Tls = mode,
      TlsRootCertificate = root,
      ConnectTimeout = TimeSpan.FromSeconds(5),
    });
    await using var session = await client.OpenSessionAsync();
    return (long)await session.ExecuteScalarAsync("SELECT 41 + 1");
  }

  [Test]
  public async Task AVerifiedConnectionWorks()
  {
    using var certificate = SelfSigned("localhost", "127.0.0.1");
    var (server, database, port) = await Start(certificate);
    await using (server)
    using (database)
    {
      using var root = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
      Assert.That(await Query("localhost", port, ZoneTreeSqlTlsMode.VerifyFull, root), Is.EqualTo(42));
      Assert.That(await Query("127.0.0.1", port, ZoneTreeSqlTlsMode.VerifyFull, root), Is.EqualTo(42));
      Assert.That(await Query("127.0.0.1", port, ZoneTreeSqlTlsMode.Require), Is.EqualTo(42), "Require only encrypts.");
    }
  }

  [Test]
  public async Task AnUntrustedOrMisnamedCertificateIsRefused()
  {
    using var certificate = SelfSigned("db.example.test");
    var (server, database, port) = await Start(certificate);
    await using (server)
    using (database)
    {
      var untrusted = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Query("127.0.0.1", port, ZoneTreeSqlTlsMode.VerifyCA));
      Assert.That(untrusted.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
      using var root = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
      // Trusted, but issued for another name: VerifyCA accepts it, VerifyFull does not.
      Assert.That(await Query("127.0.0.1", port, ZoneTreeSqlTlsMode.VerifyCA, root), Is.EqualTo(42));
      Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Query("127.0.0.1", port, ZoneTreeSqlTlsMode.VerifyFull, root));
    }
  }

  [Test]
  public async Task APlaintextClientCannotTalkToATlsServer()
  {
    using var certificate = SelfSigned("localhost");
    var (server, database, port) = await Start(certificate);
    await using (server)
    using (database)
    {
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Query("127.0.0.1", port, ZoneTreeSqlTlsMode.Disable));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Connection));
    }
  }

  [Test]
  public void APlaintextServerStaysOffTheNetwork()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    var users = new ZoneTreeSqlUserList();
    users.Set(ZoneTreeSqlServerUser.Create("u", "p", null, isAdmin: true));
    var options = new ZoneTreeSqlServerOptions { Users = users };
    options.EndPoints.Add(new IPEndPoint(IPAddress.Any, 0));
    options.Databases["main"] = database;
    var e = Assert.ThrowsAsync<ArgumentException>(async () => await ZoneTreeSqlServer.StartAsync(options));
    Assert.That(e.Message, Does.Contain("unencrypted"));
  }
}
