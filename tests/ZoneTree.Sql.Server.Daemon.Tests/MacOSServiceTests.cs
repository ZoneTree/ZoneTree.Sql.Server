using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Server.Tests;

namespace ZoneTree.Sql.Server.Daemon.Tests;

public sealed class MacOSServiceTests
{
  static readonly ServiceInstance Instance = new("integration");
  static readonly LaunchDaemon Job = new(Instance);
  [TestCase("relative")]
  [TestCase("/")]
  [TestCase("/Library/../etc")]
  [TestCase("/Library/unsafe\nname")]
  [TestCase("/Library/unsafe ")]
  public void UnsafeDirectoryNamesAreRejected(string path) =>
      Assert.Throws<ArgumentException>(() => LaunchDaemon.DirectoryPath(path));

  [TestCase("/Library/Application Support/ZoneTree")]
  [TestCase("/library/application support/ZONETREE/integration/Bin/Data")]
  [TestCase("/Library/Logs/ZoneTree")]
  [TestCase("/Library/LaunchDaemons")]
  [TestCase("/private/tmp/example")]
  public void ServiceDataCannotOverlapProtectedPaths(string path) =>
      Assert.Throws<ArgumentException>(() => Job.Validate(new(Instance, Job.DefaultBin, path, LaunchDaemon.Account)));

  [Test]
  public void RegistrationKeepsArgumentsSeparateAndRestartsOnlyFailures()
  {
    if (OperatingSystem.IsWindows())
      Assert.Ignore("The registration uses Unix paths.");
    var unit = new ServiceUnit(Instance, Job.DefaultBin, "/Library/Data & <Other> 'Test'", LaunchDaemon.Account);
    var text = Job.Render(unit);
    Assert.That(Job.Parse(text), Is.EqualTo(unit));
    var custom = unit with { User = "dbsvc" };
    Assert.That(Job.Parse(Job.Render(custom)), Is.EqualTo(custom));
    var dict = XElement.Parse(text).Element("dict");
    XElement Setting(string key) => dict.Elements("key").Single(k => k.Value == key).ElementsAfterSelf().First();
    Assert.That(Setting("ProgramArguments").Elements().Select(x => x.Value),
        Is.EqualTo(new[] { unit.Executable, "--launchd", "--name", Instance.Name, "--data", unit.Data }));
    Assert.That(Setting("UserName").Value, Is.EqualTo(LaunchDaemon.Account));
    Assert.That(Setting("RunAtLoad").Name.LocalName, Is.EqualTo("true"));
    Assert.That(Setting("KeepAlive").Element("key").Value, Is.EqualTo("SuccessfulExit"));
    Assert.That(Setting("KeepAlive").Element("false"), Is.Not.Null);
    Assert.That(Setting("ExitTimeOut").Value, Is.EqualTo(LaunchDaemon.ExitTimeout.ToString()));
    Assert.Throws<IOException>(() => Job.Parse(text.Replace(LaunchDaemon.Account, "root")));
    Assert.Throws<IOException>(() => Job.Parse(text.Replace("SuccessfulExit", "Crashed")));
    Assert.Throws<IOException>(() => Job.Parse("<!DOCTYPE plist>" + text));
    Assert.Throws<IOException>(() => Job.Parse("<broken"));
  }

  [Test]
  public void ServiceLogRotationRetainsOnePreviousGeneration()
  {
    var dir = Directory.CreateTempSubdirectory("zt-log-");
    try
    {
      var path = Path.Combine(dir.FullName, "service.log");
      using (var log = new MacOSLog(path, 4))
      {
        log.WriteLine("first");
        log.WriteLine("second");
        log.WriteLine("third");
      }
      Assert.That(File.ReadAllText(path).Trim(), Is.EqualTo("third"));
      Assert.That(File.ReadAllText(path + ".1").Trim(), Is.EqualTo("second"));
      Assert.That(dir.GetFiles(), Has.Length.EqualTo(2));
    }
    finally
    {
      dir.Delete(recursive: true);
    }
  }

  [Test]
  [SupportedOSPlatform("macos")]
  public void DarwinFilesRejectLinksAndReportCurrentOwner()
  {
    if (!OperatingSystem.IsMacOS())
    {
      Assert.Ignore("Darwin file operations require macOS.");
      return;
    }
    var dir = Directory.CreateTempSubdirectory("zt-fs-");
    try
    {
      var path = dir.FullName;
      if (path.StartsWith("/var/", StringComparison.Ordinal) || path.StartsWith("/tmp/", StringComparison.Ordinal))
        path = "/private" + path;
      var link = Path.Combine(path, "link");
      using var fd = MacOSFiles.Open(path);
      var info = MacOSFiles.Stat(fd);
      Assert.That(info.Directory, Is.True);
      Assert.That(info.Owner, Is.EqualTo(MacOSService.UserId()));
      MacOSFiles.CheckAcl(fd, path);
      var data = new ServiceUnit(Instance, Job.DefaultBin, path, LaunchDaemon.Account);
      var database = Directory.CreateDirectory(data.Root.SystemDatabase, SystemDatabase.OwnerOnly);
      File.WriteAllText(Path.Combine(database.FullName, "entry"), "value");
      var review = MacOSData.Review(data, MacOSService.UserId());
      Assert.That(review.DataAccess || review.SystemAccess, Is.False);
      review = MacOSData.Review(data, null);
      Assert.That(review.DataAccess && review.SystemAccess, Is.True);
      Directory.CreateSymbolicLink(link, path);
      Assert.Throws<IOException>(() => MacOSData.Review(data, null));
      Assert.Throws<IOException>(() => MacOSFiles.Open(link));
      Assert.Throws<IOException>(() => MacOSFiles.Open(Path.Combine(link, "child"), optional: true));
    }
    finally
    {
      dir.Delete(recursive: true);
    }
  }

  [Test]
  [NonParallelizable]
  [SupportedOSPlatform("macos")]
  public async Task PackagedToolManagesNativeLaunchDaemon()
  {
    var executable = Environment.GetEnvironmentVariable("ZTSQLD_TEST_MACOS_SERVICE");
    if (!OperatingSystem.IsMacOS() || string.IsNullOrEmpty(executable))
    {
      Assert.Ignore("Run with a native ztsqld on a disposable macOS host.");
      return;
    }
    var host = new MacOSHost(Instance);
    Assert.That(host.Read(preview: true), Is.Null, "Never modify a pre-existing service.");
    var parent = Path.Combine(Job.Home, $"test {Guid.NewGuid():N}"[..17]);
    var unit = new ServiceUnit(Instance, Path.Combine(parent, "bin"), Path.Combine(parent, "data"), LaunchDaemon.Account);
    var password = Guid.NewGuid().ToString("N");
    var secret = Path.Combine(Path.GetTempPath(), $"ztsqld-{Guid.NewGuid():N}.txt");
    int port;
    using (var socket = new TcpListener(IPAddress.Loopback, 0))
    {
      socket.Start();
      port = ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    async Task<string> Sudo(string[] args, string input = null, int expected = 0)
    {
      var start = new ProcessStartInfo("/usr/bin/sudo")
      {
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
      };
      start.ArgumentList.Add("-n");
      foreach (var arg in args)
        start.ArgumentList.Add(arg);
      using var process = Process.Start(start);
      var output = process.StandardOutput.ReadToEndAsync();
      var error = process.StandardError.ReadToEndAsync();
      if (input != null)
        await process.StandardInput.WriteLineAsync(input);
      process.StandardInput.Close();
      await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
      var text = await output + await error;
      Assert.That(text, Does.Not.Contain(password));
      Assert.That(process.ExitCode, Is.EqualTo(expected), text);
      return text;
    }

    Task<string> Run(params string[] args) => Sudo([executable, .. args, "--name", Instance.Name]);
    Task Write(string name, string text) => Sudo(["-u", unit.User, "/usr/bin/tee", Path.Combine(unit.Data, name)], text);
    using var authority = TestCertificates.Authority("ztsqld launchd");
    using var server = TestCertificates.Server(authority);
    using var trusted = TestCertificates.Public(authority);
    ValueTask<ZoneTreeSqlClient> Connect() => ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
    {
      Host = "127.0.0.1", Port = port, Database = "main", User = "admin", Password = password,
      Tls = ZoneTreeSqlTlsMode.VerifyFull, TlsRootCertificate = trusted
    });
    try
    {
      string[] install = ["install", "--non-interactive", "--data", unit.Data, "--bin-dir", unit.BinDir];
      Assert.That(await Run([.. install, "--dry-run"]), Does.Contain("launchd").And.Not.Contain("systemd"));
      Assert.That(Directory.Exists(parent), Is.False);
      await using (var file = new FileStream(secret, new FileStreamOptions
      {
        Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
      }))
        await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(password));
      await Run([.. install, "--listen", $"127.0.0.1:{port}", "--admin-password-file", secret, "--no-start", "--no-autostart"]);
      Assert.That(host.Read(preview: true), Is.EqualTo(unit));
      Assert.That(host.Automatic || host.Active, Is.False);
      Assert.That(await Sudo([executable, "instances"]), Does.Contain(Instance.Name).And.Contain(unit.Data));
      await Write("server.crt", server.ExportCertificatePem());
      using (var key = server.GetECDsaPrivateKey())
        await Write("server.key", key.ExportPkcs8PrivateKeyPem());
      await Write("ztsqld.json", $$$"""
          {"listen":["127.0.0.1:{{{port}}}"],"tls":{"certificate":"{{{unit.Data}}}/server.crt","key":"{{{unit.Data}}}/server.key"}}
          """);
      await Run("start");
      Assert.That(await Run("status"), Does.Contain("Running").And.Contain("Manual").And.Contain(unit.Data));
      await Run("install", "--non-interactive");
      Assert.That(host.Automatic, Is.True);
      await using (var client = await Connect())
      await using (var session = await client.OpenSessionAsync())
      {
        await session.ExecuteAsync("CREATE TABLE t (n INTEGER)");
        await session.ExecuteAsync("INSERT INTO t VALUES (42)");
      }
      await Run("restart");
      await Run("upgrade", "--non-interactive");
      await Sudo(["/bin/launchctl", "kill", "SIGKILL", "system/" + Job.Label]);
      Assert.That(() => !host.Active, Is.True.After(5000, 50));
      Assert.That(() => MacOSService.Held(Job.Ready), Is.True.After(60000, 200));
      await using (var client = await Connect())
      {
        await using (var session = await client.OpenSessionAsync())
          Assert.That(await session.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(42L));
        await client.Admin.DrainAsync();
      }
      Assert.That(() => !host.Active, Is.True.After(30000, 100));
      await Run("start");
      await Run("stop");
      Assert.That(await Run("logs"), Does.Contain("ready databases").And.Contain("stopped"));
      await Run("uninstall", "--non-interactive");
      Assert.That(File.Exists(unit.Executable), Is.False);
      await Run([.. install, "--no-start"]);
      Assert.That(host.Automatic, Is.True);
      Assert.That(host.Active, Is.False);
      await Run("start");
      await using (var client = await Connect())
      await using (var session = await client.OpenSessionAsync())
        Assert.That(await session.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(42L));
      await Sudo([executable, "uninstall", "--name", Instance.Name, "--non-interactive", "--purge"], expected: 2);
    }
    finally
    {
      File.Delete(secret);
      if (host.Read(preview: true) == unit)
        await Run("uninstall", "--non-interactive");
      if (Directory.Exists(unit.Data))
      {
        await Sudo(["-u", unit.User, "/usr/bin/find", "-x", unit.Data, "-mindepth", "1", "-delete"]);
        await Sudo(["/bin/rmdir", unit.Data]);
      }
      if (Directory.Exists(unit.BinDir))
        await Sudo(["/bin/rmdir", unit.BinDir]);
      if (Directory.Exists(parent))
        await Sudo(["/bin/rmdir", parent]);
    }
  }
}
