using System.Net;
using System.Net.Sockets;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>Peer logins on a Unix socket: the operating system user running the client is the user it logs in as.</summary>
public sealed class PeerLoginTests
{
  const string Other = "peer-other";

  [Test]
  public async Task AUnixSocketLogsInTheUserItsClientRunsAs()
  {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
    {
      Assert.Ignore("Peer credentials require Linux or macOS.");
      return;
    }
    // The user running these tests, by the name the system resolves for its id.
    var me = UnixUsers.NameOf(GetUid());
    Assert.That(me, Is.EqualTo(Environment.UserName));
    var roles = new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Write };
    var users = new ZoneTreeSqlUserList();
    users.Set(ZoneTreeSqlServerUser.Create(me, "my-secret", roles));
    users.Set(ZoneTreeSqlServerUser.Create(Other, "other-secret", roles));
    users.Set(ZoneTreeSqlServerUser.CreateForCertificate("peer-certificate", roles));
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    var socket = Path.Combine(Path.GetTempPath(), $"zt-{Guid.NewGuid():N}"[..11] + ".sock");
    var options = new ZoneTreeSqlServerOptions { Users = users, UnixPeerLogins = true };
    options.EndPoints.Add(new UnixDomainSocketEndPoint(socket));
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.Databases["main"] = database;
    await using var server = await ZoneTreeSqlServer.StartAsync(options);
    var port = ((IPEndPoint)server.LocalEndPoints[1]).Port;
    var unix = new ZoneTreeSqlClientOptions { UnixSocket = socket };
    var tcp = new ZoneTreeSqlClientOptions { Host = "127.0.0.1", Port = port };

    // No password: the kernel says who connects. A password, given, must be right.
    Assert.That(await Count(unix, me, null), Is.EqualTo(1L));
    Assert.That(await Count(unix, me, "my-secret"), Is.EqualTo(1L));
    Assert.That(Refused(unix, me, "wrong"), Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    // Another user's name is refused, password or not; so is a user the server does not have.
    Assert.That(Refused(unix, Other, null), Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    Assert.That(Refused(unix, Other, "other-secret"), Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    Assert.That(Refused(unix, "peer-certificate", null), Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    Assert.That(Refused(unix, "nobody-at-all", null), Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    // TCP goes on with passwords alone.
    Assert.That(await Count(tcp, Other, "other-secret"), Is.EqualTo(1L));
    Assert.That(Refused(tcp, me, null), Is.EqualTo(ZoneTreeSqlErrorCode.Perm));
    File.Delete(socket);
  }

  [Test]
  public void PeerLoginsNeedUsers()
  {
    var options = new ZoneTreeSqlServerOptions { UnixPeerLogins = true };
    options.EndPoints.Add(new UnixDomainSocketEndPoint(Path.Combine(Path.GetTempPath(), "zt-unused.sock")));
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    options.Databases["main"] = database;
    var e = Assert.ThrowsAsync<ArgumentException>(async () => await ZoneTreeSqlServer.StartAsync(options));
    Assert.That(e.Message, Does.Contain("set Users"));
  }

  static async Task<long> Count(ZoneTreeSqlClientOptions where, string user, string password)
  {
    await using var client = await ZoneTreeSqlClient.ConnectAsync(With(where, user, password));
    await using var session = await client.OpenSessionAsync("main");
    return (long)await session.ExecuteScalarAsync("SELECT 1");
  }

  static ZoneTreeSqlErrorCode Refused(ZoneTreeSqlClientOptions where, string user, string password) =>
      Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Count(where, user, password)).Code;

  static ZoneTreeSqlClientOptions With(ZoneTreeSqlClientOptions where, string user, string password) => new()
  {
    UnixSocket = where.UnixSocket,
    Host = where.Host,
    Port = where.Port,
    User = user,
    Password = password,
  };

  [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getuid")]
  static extern uint GetUid();
}
