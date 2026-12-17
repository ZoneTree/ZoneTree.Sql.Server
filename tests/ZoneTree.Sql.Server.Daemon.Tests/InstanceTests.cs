using System.Net;
using System.Net.Sockets;

namespace ZoneTree.Sql.Server.Daemon.Tests;

public sealed class InstanceTests
{
  [TestCase("")]
  [TestCase("../sales")]
  [TestCase("two words")]
  [TestCase("com1")]
  [TestCase("nul")]
  [TestCase("a/b")]
  [TestCase("a\\b")]
  [TestCase("ab\nc")]
  [TestCase("sales.")]
  [TestCase("--no-start")]
  public void InvalidNamesAreRejectedBeforeDiscovery(string name) =>
      Assert.Throws<ArgumentException>(() => new ServiceOptions("install", ["--name", name]));

  [Test]
  public void EveryServiceCommandSelectsOneExplicitOrDefaultInstance()
  {
    Assert.That(new ServiceInstance("7.App_1").Name, Is.EqualTo("7.app_1"));
    var selected = new ServiceInstance("sales-2");
    foreach (var command in new[] { "install", "upgrade", "uninstall", "start", "stop", "restart", "status", "logs" })
    {
      Assert.That(new ServiceOptions(command, []).Instance, Is.EqualTo(ServiceInstance.Default));
      Assert.That(new ServiceOptions(command, ["--name=default"]).Instance, Is.EqualTo(ServiceInstance.Default));
      Assert.That(new ServiceOptions(command, ["--name", "sales-2"]).Instance, Is.EqualTo(selected));
      Assert.Throws<ArgumentException>(() => new ServiceOptions(command, ["--name=a", "--name", "b"]));
    }
    Assert.Throws<ArgumentException>(() => new ServiceOptions("instances", ["--name", "sales-2"]));
    Assert.That(selected.UnitName, Is.EqualTo("ztsqld-sales-2.service"));
    Assert.That(selected.WindowsAccount, Is.EqualTo(@"NT SERVICE\ztsqld-sales-2"));
    var job = new LaunchDaemon(selected);
    Assert.That(LaunchDaemon.Account, Is.EqualTo("_ztsqld"));
    Assert.That(job.Label, Is.EqualTo("dev.zonetree.ztsqld.sales-2"));
    var other = new LaunchDaemon(ServiceInstance.Default);
    static string[] Paths(LaunchDaemon service) =>
        [service.Home, service.Automatic, service.Manual, service.LogFile, service.Running, service.Ready, service.Disabled, service.DefaultBin, service.DefaultData];
    Assert.That(Paths(job).Intersect(Paths(other), StringComparer.OrdinalIgnoreCase), Is.Empty);
  }

  const string Store = "/.store/zonetree.sql.server.daemon/1.0.8/zonetree.sql.server.daemon.linux-x64/1.0.8/tools/any/linux-x64/ztsqld";

  // sudo searches only its secure_path, never a per-user directory such as ~/.dotnet/tools.
  [TestCase("ztsqld", "/home/u/.dotnet/tools" + Store, "/home/u/.dotnet/tools/ztsqld", ExpectedResult = "/home/u/.dotnet/tools/ztsqld")]
  [TestCase("ztsqld", "/opt/my tools" + Store, "/opt/my tools/ztsqld", ExpectedResult = "'/opt/my tools/ztsqld'")]
  [TestCase("ztsqld", "/home/u/.dotnet/tools" + Store, null, ExpectedResult = "/home/u/.dotnet/tools" + Store)]
  [TestCase("ztsqld", "/home/u/bin/ztsqld", null, ExpectedResult = "/home/u/bin/ztsqld")]
  [TestCase("ztsqld", "/usr/local/bin/ztsqld", null, ExpectedResult = "ztsqld")]
  [TestCase("./ztsqld", "/srv/release/ztsqld", null, ExpectedResult = "./ztsqld")]
  [TestCase("ztsqld", "/usr/lib/dotnet/dotnet", null, ExpectedResult = "ztsqld")]
  [TestCase("ztsqld", null, null, ExpectedResult = "ztsqld")]
  [Platform(Exclude = "Win")]
  public string SudoRunsTheToolThroughAPathItFinds(string executable, string processPath, string link) =>
      Cli.SudoInvocation(executable, processPath, path => path == link);

  [Test]
  public void InstallHelpShowsDefaultsForTheSelectedInstance()
  {
    using var output = new StringWriter();
    var ui = new CliTerminal(output, output, null, null, false, false);
    Assert.That(ServiceCommand.Run("install", ["--name", "sales", "--help"], _ => null, terminal: ui), Is.Zero);
    var instance = new ServiceInstance("sales");
    var path = OperatingSystem.IsWindows() ? instance.WindowsData :
        OperatingSystem.IsMacOS() ? new LaunchDaemon(instance).DefaultData : instance.LinuxData;
    var help = string.Join(' ', output.ToString().Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
    Assert.That(help, Does.Contain(path).And.Contain("--name").And.Contain("--listen"));
  }

  [Test]
  public void WindowsServiceCredentialsAreIndependentOfSqlCredentials()
  {
    var instance = new ServiceInstance("reports");
    var unit = new ServiceUnit(instance, @"C:\Program Files\reports", @"C:\data", WindowsAccount.Name("dbsvc"));
    Assert.That(unit.User, Is.EqualTo(@".\dbsvc"));
    var options = new ServiceOptions("install", ["--service-user", unit.User, "--name", instance.Name]);
    using var output = new StringWriter();
    var batch = new CliTerminal(output, output, null, null, false, false);
    var tty = new CliTerminal(output, output, null, _ => "service-only", true, false);
    string Env(string key) => key == "ZTSQLD_ADMIN_PASSWORD" ? "sql-only" : null;
    Assert.Throws<ArgumentException>(() => WindowsAccount.Password(unit, false, options, batch, Env));
    Assert.That(WindowsAccount.Password(unit, false, options, tty, Env), Is.EqualTo("service-only"));
    Assert.That(WindowsAccount.Password(unit, false, options, batch, key =>
        key == "ZTSQLD_SERVICE_PASSWORD" ? "from-environment" : null), Is.EqualTo("from-environment"));
    Assert.That(WindowsAccount.Password(unit, true, options, batch, Env), Is.Null);
    foreach (var user in new[] { instance.WindowsAccount, @"NT AUTHORITY\LocalService", @"NT AUTHORITY\NetworkService", @"CORP\dbsvc$" })
      Assert.That(WindowsAccount.Password(unit with { User = user }, false, options, batch, Env), Is.Null);
    Assert.That(output.ToString(), Does.Not.Contain("service-only").And.Not.Contain("from-environment").And.Not.Contain("sql-only"));
  }

  [Test]
  public void OnlyRecognizedServiceNamesAreDiscovered()
  {
    string[] units = ["ztsqld-one.service", "unrelated.service", "ztsqld-@.service", "ztsqld-two.socket",
        "ztsqld-.service", "ztsqld-three.service.tmp", "ztsqld-default.service"];
    Assert.That(InstanceCatalog.Names(units, ServiceInstance.Prefix, ".service").Select(x => x.Name),
        Is.EqualTo(new[] { "one", "default" }));
    Assert.That(InstanceCatalog.Names(["ztsqld-one"], ServiceInstance.Prefix, "").Single().Name, Is.EqualTo("one"));
  }

  [Test]
  public void ConflictsRespectAddressFamiliesAndDirectoryBoundaries()
  {
    var tcp = new IPEndPoint(IPAddress.Loopback, 9663);
    Assert.That(InstanceCatalog.Conflict(tcp, new IPEndPoint(IPAddress.Any, tcp.Port)), Is.True);
    Assert.That(InstanceCatalog.Conflict(tcp, new IPEndPoint(IPAddress.IPv6Any, tcp.Port)), Is.True);
    Assert.That(InstanceCatalog.Conflict(tcp, new IPEndPoint(IPAddress.Loopback.MapToIPv6(), tcp.Port)), Is.True);
    Assert.That(InstanceCatalog.Conflict(tcp, new IPEndPoint(IPAddress.IPv6Loopback, tcp.Port)), Is.False);
    Assert.That(InstanceCatalog.Conflict(tcp, new IPEndPoint(IPAddress.Any, 9664)), Is.False);
    Assert.That(InstanceCatalog.Conflict(tcp, new UnixDomainSocketEndPoint("/test.sock")), Is.False);
    var root = Path.GetFullPath("sales");
    Assert.That(InstanceCatalog.Overlap(root, Path.Combine(root, "data")), Is.True);
    Assert.That(InstanceCatalog.Overlap(root, root + "-2"), Is.False);
  }
}
