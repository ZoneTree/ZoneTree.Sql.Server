using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.ServiceProcess;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Daemon.Tests;

[Platform("Win")]
[SupportedOSPlatform("windows")]
public sealed class WindowsServiceTests
{
  static readonly ServiceInstance Instance = new("integration");
  [TestCase(@"C:\")]
  [TestCase(@"\\server\share\data")]
  [TestCase(@"C:\data\..\Windows")]
  [TestCase(@"C:\data\trailing.")]
  [TestCase(@"C:\data:alt")]
  [TestCase("C:\\data\\\" --other")]
  [TestCase(@"C:\CON\server")]
  [TestCase(@"C:\%variable%")]
  [TestCase(@"relative\data")]
  public void UnsafeServicePathsAreRejected(string path) =>
      Assert.Throws<ArgumentException>(() => WindowsPaths.DirectoryPath(path));

  [Test]
  public void ServiceCommandLineQuotesPathsAndKeepsCodeOutsideData()
  {
    var unit = new ServiceUnit(Instance, @"C:\Program Files\ZoneTree.Sql", @"D:\Data Files", Instance.WindowsAccount);
    WindowsPaths.Validate(unit);
    Assert.That(WindowsHost.CommandLine(unit), Is.EqualTo(
        "\"C:\\Program Files\\ZoneTree.Sql\\ztsqld.exe\" --windows-service --name integration --data \"D:\\Data Files\""));
    Assert.Throws<ArgumentException>(() => WindowsPaths.Validate(unit with { BinDir = @"D:\data files\bin" }));
    Assert.Throws<ArgumentException>(() => WindowsPaths.Validate(unit with { Data = unit.BinDir }));
    Assert.That(Cli.Quote(@"D:\Ada's data"), Is.EqualTo(@"'D:\Ada''s data'"));
  }

  [Test]
  public void PreviewAndValidationDoNotChangeTheMachine()
  {
    var output = new StringWriter();
    var ui = new CliTerminal(output, output, null, null, false, false);
    var host = new PreviewHost();
    var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    int Preview(params string[] args) =>
        ServiceCommand.Run("install", ["--name", Instance.Name, "--dry-run", "--data", Path.Combine(root, "data"),
            "--bin-dir", Path.Combine(root, "bin"), .. args], _ => null, host, ui);
    Assert.That(Preview("--admin-password-file", "does-not-exist"), Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain(Instance.WindowsAccount).And.Contain(InstanceCatalog.Suggest(host))
        .And.Contain("ztsqld.exe").And.Not.Contain("systemd").And.Not.Contain("sudo"));
    Assert.That(Preview("--listen", "0.0.0.0:9000"), Is.EqualTo(2));
    Assert.That(Preview("--service-user", @".\dbsvc", "--service-password-file", "does-not-exist"), Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain(@".\dbsvc"));
    Assert.That(Preview("--take-system-ownership"), Is.EqualTo(2));
    Assert.That(ServiceCommand.Run("install", ["--name", Instance.Name, "--non-interactive"], _ => null, host, ui), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain("PowerShell as Administrator"));
    Assert.That(Directory.Exists(root), Is.False);
    Assert.That(Systemd.ListenSockets(_ => throw new AssertionException("unexpected systemd lookup")), Is.Empty);
  }

  sealed class PreviewHost() : WindowsHost(WindowsServiceTests.Instance)
  {
    public override IEnumerable<IServiceHost> Discover() => [];
    public override ServiceUnit Read(bool preview, bool discovery = false) => null;
    public override string Source => "native";
    public override bool IsAdministrator => false;
    public override void CheckPaths(ServiceUnit unit) { }
  }

  /// <summary>Opt in on a disposable, elevated Windows host with a published native ztsqld.exe.</summary>
  [Test]
  [NonParallelizable]
  public async Task NativeServiceStartsDrainsUpgradesAndPreservesData()
  {
    var executable = Environment.GetEnvironmentVariable("ZTSQLD_TEST_WINDOWS_SERVICE");
    if (string.IsNullOrEmpty(executable))
      Assert.Ignore("Set ZTSQLD_TEST_WINDOWS_SERVICE to a native daemon on a disposable Windows runner.");
    var host = new WindowsHost(Instance);
    Assert.That(host.IsAdministrator, Is.True);
    Assert.That(host.Read(preview: true), Is.Null, "Never modify a pre-existing service.");
    var name = $"ztsqld test {Guid.NewGuid():N}";
    var unit = new ServiceUnit(Instance, Path.Combine(Instance.WindowsBin, name),
        Path.Combine(Instance.WindowsData, name), Instance.WindowsAccount);
    var secret = Guid.NewGuid().ToString("N");
    int port;
    using (var socket = new TcpListener(IPAddress.Loopback, 0))
    {
      socket.Start();
      port = ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    async Task<string> Run(params string[] args)
    {
      var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
      if (args[0] == "install")
        start.Environment["ZTSQLD_ADMIN_PASSWORD"] = secret;
      foreach (var arg in args)
        start.ArgumentList.Add(arg);
      if (args[0] != "instances")
      {
        start.ArgumentList.Add("--name");
        start.ArgumentList.Add(Instance.Name);
      }
      using var process = Process.Start(start);
      var output = process.StandardOutput.ReadToEndAsync();
      var error = process.StandardError.ReadToEndAsync();
      await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
      var text = await output + await error;
      Assert.That(text, Does.Not.Contain(secret));
      Assert.That(process.ExitCode, Is.Zero, text);
      return text;
    }

    ValueTask<ZoneTreeSqlClient> Connect() => ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
    {
      Host = "127.0.0.1", Port = port, Database = "main", User = "admin", Password = secret
    });

    try
    {
      string[] install = ["install", "--non-interactive", "--data", unit.Data, "--bin-dir", unit.BinDir,
          "--listen", $"127.0.0.1:{port}", "--no-start", "--no-autostart"];
      await Run([.. install, "--dry-run"]);
      Assert.That(Directory.Exists(unit.Data), Is.False);
      await Run(install);
      Assert.That(host.Read(preview: true), Is.EqualTo(unit));
      Assert.That(host.Active, Is.False);
      Assert.That(await Run("instances"), Does.Contain(Instance.Name).And.Contain(unit.Data));
      Assert.That(WindowsPaths.HasPrivateAccess(unit.Root.SystemDatabase, WindowsAccount.Sid(unit.User)), Is.True);
      await Run("start");
      Assert.That(await Run("status"), Does.Contain("Running").And.Contain("Manual").And.Contain(unit.Data));
      await Run("install", "--non-interactive");
      Assert.That(await Run("status"), Does.Contain("Automatic"));
      await using (var client = await Connect())
      await using (var session = await client.OpenSessionAsync())
      {
        await session.ExecuteAsync("CREATE TABLE t (n INTEGER)");
        await session.ExecuteAsync("INSERT INTO t VALUES (42)");
      }
      await Run("restart");
      await Run("upgrade", "--non-interactive");
      await using (var client = await Connect())
      {
        await using (var session = await client.OpenSessionAsync())
          Assert.That(await session.ExecuteScalarAsync("SELECT n FROM t"), Is.EqualTo(42L));
        await client.Admin.DrainAsync();
      }
      using (var controller = new ServiceController(Instance.Id))
        controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
      await Run("start");
      await Run("stop");
      Assert.That(await Run("logs"), Does.Contain("ready databases").And.Contain("stopped"));
      await Run("uninstall", "--non-interactive");
      Assert.That(File.Exists(unit.Executable), Is.False);
      Assert.That(unit.Root.IsInitialized, Is.True);
    }
    finally
    {
      if (host.Read(preview: true) == unit)
        await Run("uninstall", "--non-interactive");
      if (Directory.Exists(unit.Data))
        Directory.Delete(unit.Data, recursive: true);
      if (Directory.Exists(unit.BinDir))
        Directory.Delete(unit.BinDir, recursive: true);
    }
  }
}
