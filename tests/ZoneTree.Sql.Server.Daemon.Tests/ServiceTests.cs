using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using ZoneTree.Sql.Server.Tests;

namespace ZoneTree.Sql.Server.Daemon.Tests;

/// <summary>Exercise the CLI in a temporary directory, including real init, file replacement and rollback.
/// The host simulates users and systemd. The tests never issue privileged commands.</summary>
[Platform("Linux")]
[SupportedOSPlatform("linux")]
public sealed class ServiceTests
{
  const string Secret = "  a space and $hell  ";
  DirectoryInfo directory;
  ServiceUnit unit;
  TestHost host;
  StringWriter output;

  [SetUp]
  public void SetUp()
  {
    directory = Directory.CreateTempSubdirectory("zt-service-");
    unit = new ServiceUnit(Path.Combine(directory.FullName, "bin"), Path.Combine(directory.FullName, "db"), "zt");
    host = new TestHost(directory.FullName, unit);
    File.WriteAllText(host.Source, "release 1");
    output = new StringWriter();
  }

  [TearDown]
  public void TearDown()
  {
    output.Dispose();
    directory.Delete(recursive: true);
  }

  CliTerminal Script(params string[] answers)
  {
    var inputs = new Queue<string>(answers);
    return new CliTerminal(output, output, () => inputs.Dequeue(), _ => inputs.Dequeue(), true, true);
  }

  int Run(string command, string[] args, CliTerminal terminal = null, string password = Secret) =>
      ServiceCommand.Run(command, args, key => key == "ZTSQLD_ADMIN_PASSWORD" ? password : null, host,
          terminal ?? new CliTerminal(output, output, () => throw new AssertionException("unexpected input"),
              _ => throw new AssertionException("unexpected password prompt"), false, false));

  string[] Options => ["--data", unit.Data, "--bin-dir", unit.BinDir, "--service-user", unit.User];
  int Install(params string[] flags) => Run("install", ["--non-interactive", .. Options, .. flags]);

  [Test]
  public void PreviewUsesDefaultsAndDoesNotTouchTheHostOrReadSecrets()
  {
    Assert.That(Run("install", ["--dry-run", .. Options, "--admin-password-file", "/missing"], password: null), Is.Zero);
    Assert.That(output.ToString(), Does.Contain(unit.Executable).And.Contain(Path.Combine(unit.Data, "ztsqld.sock"))
        .And.Contain("127.0.0.1:9663").And.Not.Contain("First administrator"));
    Assert.That(output.ToString().Contains('\x1b'), Is.False);
    Assert.That(host.Commands, Is.Empty);
    Assert.That(File.Exists(host.UnitPath), Is.False);
  }

  [Test]
  public void WizardRetriesBadInputAndCancelsBeforeChanges()
  {
    var tty = Script("relative", unit.BinDir, unit.Data, "root", unit.User, "bad", "", "y", "n", "",
        "one", "two", Secret, Secret, "n");
    Assert.That(Run("install", [], tty, password: null), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain("\x1b[").And.Contain("Passwords differ").And.Contain("Cancelled")
        .And.Contain("Skip enable").And.Not.Contain(Secret));
    Assert.That(host.Commands.Any(c => c.StartsWith("useradd", StringComparison.Ordinal)), Is.False);
    Assert.That(Directory.Exists(unit.Data), Is.False);
    Assert.That(File.Exists(unit.Executable), Is.False);
  }

  [Test]
  public void FlagsSkipPromptsAndTheWizardUsesTheSameInitAndReadinessChecks()
  {
    Assert.That(Run("install", [.. Options, "--admin", "dbadmin", "--listen=127.0.0.1:9001", "--no-enable"],
        Script("", Secret, Secret, ""), password: null), Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain("zt://dbadmin@localhost:9001/main").And.Contain("reported ready").And.Not.Contain(Secret));
    Assert.That(host.Started, Is.True);
    Assert.That(host.Enabled, Is.False);
    Assert.That(host.Password, Is.EqualTo(Secret));
    Assert.That(host.Commands, Has.None.Contains(Secret));
    Assert.That(host.Commands, Has.Some.StartsWith($"runuser -u zt -- {unit.Executable} init"));
    var config = DaemonConfig.Load(new Dictionary<string, List<string>> { ["data"] = [unit.Data] }, _ => null);
    Assert.That(config.Listen, Is.EqualTo(new[] { "127.0.0.1:9001", "unix:" + Path.Combine(unit.Data, "ztsqld.sock") }));
    using var system = SystemDatabase.Open(unit.Root.SystemDatabase);
    Assert.That(system.ListUsers().Single().Name, Is.EqualTo("dbadmin"));
    Assert.That(File.ReadAllText(unit.Root.ConfigFile), Does.Not.Contain(Secret));
    Assert.That(ServiceUnit.Read(host.UnitPath), Is.EqualTo(unit));
    var text = File.ReadAllText(host.UnitPath);
    Assert.That(text, Does.Contain("Type=notify").And.Contain("ProtectSystem=strict").And.Contain("User=zt\n")
        .And.Contain("ReadWritePaths=" + unit.Data).And.Contain($"ExecStart={unit.Executable} run --data {unit.Data}")
        .And.Not.Contain("/var/lib/ztsqld").And.Not.Contain(Secret));
  }

  [Test]
  public void ExternalListenersRequireTlsAndTheConfigRetainsEveryEndpoint()
  {
    var certificate = Path.Combine(directory.FullName, "server.crt");
    var key = Path.Combine(directory.FullName, "server.key");
    using var authority = TestCertificates.Authority("test root");
    using var server = TestCertificates.Server(authority, "db.example.test");
    using var privateKey = server.GetECDsaPrivateKey();
    File.WriteAllText(certificate, server.ExportCertificatePem());
    File.WriteAllText(key, privateKey.ExportPkcs8PrivateKeyPem());
    var socket = "unix:" + Path.Combine(unit.Data, "custom.sock");
    Assert.That(Install("--listen", "0.0.0.0:9000", "--listen", socket, "--tls-certificate", certificate, "--tls-key", key),
        Is.Zero, output.ToString());
    var config = DaemonConfig.Load(new Dictionary<string, List<string>> { ["data"] = [unit.Data] }, _ => null);
    Assert.That(config.Listen, Is.EqualTo(new[] { "0.0.0.0:9000", socket }));
    Assert.That(config.TlsCertificate, Is.EqualTo(certificate));
    Assert.That(config.TlsKey, Is.EqualTo(key));
    Assert.That(config.AllowPlaintextNetworkAccess, Is.False);
    // TCP takes TLS only now, and VerifyFull checks the certificate's name, not the listening address.
    Assert.That(output.ToString(), Does.Contain("zt://admin@db.example.test:9000/main?tls=VerifyFull"));
  }

  [Test]
  public void FilePasswordAndAnOfflineInstallThenStatusAndStartup()
  {
    var file = Path.Combine(directory.FullName, "password");
    File.WriteAllText(file, Secret + "\r\n");
    Assert.That(Run("install", ["--non-interactive", .. Options, "--no-start", "--admin-password-file", file],
        password: "ignored"), Is.Zero, output.ToString());
    Assert.That(host.Password, Is.EqualTo(Secret));
    Assert.That(host.Started, Is.False);
    Assert.That(host.Enabled, Is.True);
    Assert.That(Run("status", []), Is.EqualTo(1));
    Assert.That(Run("start", []), Is.Zero);
    Assert.That(Run("status", []), Is.Zero);
    Assert.That(output.ToString(), Does.Contain("Running").And.Contain(unit.Data));
    Assert.That(Run("logs", ["--follow"]), Is.Zero);
    Assert.That(host.Commands.Last(), Does.Contain("journalctl").And.Contain("--follow"));
  }

  [Test]
  public void InvalidInputAndMissingSecretsCannotMutateTheHost()
  {
    Assert.That(Run("install", [.. Options, "--non-interactive"], password: null), Is.EqualTo(2));
    Assert.That(Run("install", [.. Options]), Is.EqualTo(2));
    Assert.That(Install("--no-start=maybe"), Is.EqualTo(2));
    Assert.That(Install("--listen", "0.0.0.0:9663"), Is.EqualTo(2));
    Assert.That(Install("--listen", "localhost:9663", "--listen", "127.0.0.1:9663"), Is.EqualTo(2));
    Assert.That(Install("--listen", "unix:/elsewhere/server.sock"), Is.EqualTo(2));
    Assert.That(Install("--service-user", "root"), Is.EqualTo(2));
    Assert.That(Install("--data", "/"), Is.EqualTo(2));
    Assert.That(Install("--bin-dir", unit.Data), Is.EqualTo(2));
    Assert.That(Install("--data", "/var/db\nExecStart=/other"), Is.EqualTo(2));
    Assert.That(Install("--data", "--no-start"), Is.EqualTo(2));
    Assert.That(Install("--password", Secret), Is.EqualTo(2));
    Assert.That(output.ToString(), Does.Not.Contain(Secret));
    Assert.That(host.Commands, Has.None.StartsWith("useradd"));
    Assert.That(File.Exists(host.UnitPath), Is.False);
    Assert.That(Directory.Exists(unit.Data), Is.False);
  }

  [Test]
  public void AFailedStartRemovesOnlyNewServiceFilesAndLeavesReusableData()
  {
    host.FailStart = true;
    Assert.That(Install(), Is.EqualTo(1));
    Assert.That(File.Exists(host.UnitPath), Is.False);
    Assert.That(File.Exists(unit.Executable), Is.False);
    Assert.That(unit.Root.IsInitialized, Is.True);
    Assert.That(host.Enabled, Is.False);
    Assert.That(Run("install", ["--non-interactive", .. Options], password: null), Is.Zero, output.ToString());
    Assert.That(host.Started, Is.True);
  }

  [Test]
  public void AnUpgradeRestartsOnlyARunningServerAndRollsBackOnFailure()
  {
    Assert.That(Install(), Is.Zero, output.ToString());
    var config = File.ReadAllText(unit.Root.ConfigFile);
    File.WriteAllText(host.Source, "release 2");
    host.FailStart = true;
    Assert.That(Run("upgrade", ["--non-interactive"]), Is.EqualTo(1));
    Assert.That(File.ReadAllText(unit.Executable), Is.EqualTo("release 1"));
    Assert.That(host.Started, Is.True);
    Assert.That(Run("upgrade", ["--non-interactive"]), Is.Zero);
    Assert.That(File.ReadAllText(unit.Executable), Is.EqualTo("release 2"));
    Assert.That(host.Started, Is.True);
    Assert.That(Run("stop", []), Is.Zero);
    File.WriteAllText(host.Source, "release 3");
    Assert.That(Run("upgrade", ["--non-interactive"]), Is.Zero);
    Assert.That(host.Started, Is.False);
    Assert.That(File.ReadAllText(unit.Root.ConfigFile), Is.EqualTo(config));
    Assert.That(Directory.GetFiles(unit.BinDir), Is.EqualTo(new[] { unit.Executable }));
  }

  [Test]
  public void ReinstallPreservesDataAndPurgeRequiresSeparateConfirmation()
  {
    Assert.That(Install(), Is.Zero);
    File.AppendAllText(unit.Root.ConfigFile, "\n// customized");
    Assert.That(Run("uninstall", ["--non-interactive"]), Is.Zero);
    Assert.That(File.Exists(unit.Executable), Is.False);
    Assert.That(File.Exists(host.UnitPath), Is.False);
    Assert.That(File.ReadAllText(unit.Root.ConfigFile), Does.Contain("customized"));
    Assert.That(Run("install", ["--non-interactive", .. Options], password: null), Is.Zero);
    Assert.That(Install("--admin", "other"), Is.EqualTo(2));
    Assert.That(host.Commands.Count(c => c.Contains(" init ")), Is.EqualTo(1));
    Assert.That(Run("uninstall", ["--purge", "--non-interactive"]), Is.EqualTo(2));
    Assert.That(Run("uninstall", ["--purge"], Script("wrong")), Is.EqualTo(1));
    Assert.That(host.Started, Is.True);
    Assert.That(Run("uninstall", ["--purge"], Script(unit.Data, "y")), Is.Zero);
    Assert.That(Directory.Exists(unit.Data), Is.False);
  }

  [Test]
  public void APurgeTheServiceAccountCannotFinishChangesNothing()
  {
    Assert.That(Install(), Is.Zero, output.ToString());
    host.Undeletable = Path.Combine(unit.Root.Databases, "copied-by-root");
    Assert.That(Run("uninstall", ["--purge"], Script(unit.Data, "y")), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain(host.Undeletable));
    Assert.That(host.Started && host.Enabled, Is.True);
    Assert.That(File.Exists(host.UnitPath) && File.Exists(unit.Executable) && unit.Root.IsInitialized, Is.True);
    Assert.That(host.Commands, Has.None.EndsWith("-delete"));
    host.Undeletable = null;
    Assert.That(Run("uninstall", ["--purge"], Script(unit.Data, "y")), Is.Zero, output.ToString());
    Assert.That(Directory.Exists(unit.Data), Is.False);
  }

  [Test]
  public void ReinstallingLeavesARunningEnabledServiceAsItIs()
  {
    Assert.That(Install(), Is.Zero, output.ToString());
    Assert.That(Run("install", ["--non-interactive", .. Options, "--no-start", "--no-enable"], password: null), Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain("Leave running or stopped").And.Contain("Leave boot setting"));
    Assert.That(host.Started && host.Enabled, Is.True);
  }

  [Test]
  public void WithoutRootPreviewsRunAndChangesAreRefused()
  {
    host.Root = false;
    Assert.That(Run("install", ["--dry-run", .. Options], password: null), Is.Zero, output.ToString());
    Assert.That(Install(), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain("sudo"));
    Assert.That(File.Exists(host.UnitPath) || File.Exists(unit.Executable) || Directory.Exists(unit.Data), Is.False);
    host.Root = true;
    Assert.That(Install(), Is.Zero, output.ToString());
    host.Root = false;
    Assert.That(Run("upgrade", ["--dry-run"]), Is.Zero, output.ToString());
    Assert.That(Run("uninstall", ["--dry-run", "--purge"]), Is.Zero, output.ToString());
    Assert.That(Run("uninstall", ["--non-interactive"]), Is.EqualTo(1));
    Assert.That(File.Exists(host.UnitPath) && host.Started && unit.Root.IsInitialized, Is.True);
  }

  [Test]
  public void ManualEditsAndSymlinksBlockRemovalAndUpgrade()
  {
    Assert.That(Install(), Is.Zero);
    var original = File.ReadAllText(host.UnitPath);
    File.AppendAllText(host.UnitPath, "# local change\n");
    Assert.That(Run("uninstall", ["--non-interactive"]), Is.EqualTo(1));
    Assert.That(Run("upgrade", ["--non-interactive"]), Is.EqualTo(1));
    Assert.That(Run("status", []), Is.Zero);
    Assert.That(host.Started, Is.True);
    File.WriteAllText(host.UnitPath, original);
    var other = Path.Combine(directory.FullName, "other");
    Directory.Move(unit.Data, other);
    Directory.CreateSymbolicLink(unit.Data, other);
    Assert.That(Run("uninstall", ["--purge"], Script(unit.Data, "y")), Is.EqualTo(1));
    Assert.That(new DataRoot(other).IsInitialized, Is.True);
    Assert.That(host.Started, Is.True);
  }

  [Test]
  public void ForeignFilesAreNeverReplaced()
  {
    File.WriteAllText(host.UnitPath, "[Service]\nUser=someone");
    Assert.That(Install(), Is.EqualTo(1));
    Assert.That(Run("uninstall", ["--non-interactive"]), Is.EqualTo(1));
    Assert.That(File.ReadAllText(host.UnitPath), Does.Contain("someone"));
    File.Delete(host.UnitPath);
    Directory.CreateDirectory(unit.BinDir);
    File.WriteAllText(unit.Executable, "someone else");
    Assert.That(Install(), Is.EqualTo(1));
    Assert.That(File.ReadAllText(unit.Executable), Is.EqualTo("someone else"));
    File.Delete(unit.Executable);
    Directory.CreateDirectory(unit.Data);
    File.WriteAllText(Path.Combine(unit.Data, "other"), "keep");
    Assert.That(Install(), Is.EqualTo(1));
    Assert.That(unit.Root.IsInitialized, Is.False);
  }

  sealed class TestHost(string directory, ServiceUnit unit) : LinuxHost
  {
    public override string UnitPath => Path.Combine(directory, ServiceUnit.Name);
    public override string Source => Path.Combine(directory, "source");
    public override void CheckVisibility(string path) { }
    public override void CheckProtectedPath(string path) { }
    protected override void CreateDataDirectory(ServiceUnit service, string group) => Directory.CreateDirectory(service.Data);
    public List<string> Commands { get; } = [];
    public bool Started, Enabled, FailStart, Root = true;
    public string Password, Undeletable;
    bool account;

    protected override (int Code, string Output, string Error) Execute(string tool, string[] args, string input = null, bool stream = false)
    {
      Commands.Add($"{tool} {string.Join(' ', args)}");
      switch (tool)
      {
        case "id": return (0, Root ? "0" : "1000", "");
        case "getent": return account ? (0, $"{unit.User}:x:123:123:service:/:/usr/sbin/nologin", "") : (2, "", "");
        case "useradd": account = true; break;
        case "stat": return (0, "123", "");
        case "find": return (0, "", "");
        case "runuser" when args[3] == unit.Executable:
          Password = input;
          return (Cli.RunAsync(args[4..], key => key == "ZTSQLD_ADMIN_PASSWORD" ? input : null, default).GetAwaiter().GetResult(), "", "");
        case "runuser" when args[3] == "/usr/bin/find" && args[^1] == "-quit":
          return (0, args[4] == unit.Data ? Undeletable ?? "" : "", "");
        case "runuser" when args[3] == "/usr/bin/find" && args[^1] == "-delete":
          Assert.That(args[4], Is.EqualTo(unit.Data));
          foreach (var item in new DirectoryInfo(unit.Data).EnumerateFileSystemInfos())
          {
            if (item is DirectoryInfo sub)
              sub.Delete(recursive: true);
            else
              item.Delete();
          }
          break;
        case "runuser" when args[3] == "/usr/bin/test": break;
        case "systemctl":
          switch (args[0])
          {
            case "show":
              if (args[1] != ServiceUnit.Name || !File.Exists(UnitPath))
                return (4, "LoadState=not-found", "");
              return (0, $"LoadState=loaded\nFragmentPath={UnitPath}\nActiveState={(Started ? "active" : "inactive")}", "");
            case "start" or "restart":
              if (FailStart)
              {
                FailStart = false;
                return (1, "", "start failed");
              }
              Started = true;
              break;
            case "stop": Started = false; break;
            case "enable": Enabled = true; break;
            case "disable": Enabled = Started = false; break;
            case "daemon-reload": break;
            default: throw new AssertionException(Commands.Last());
          }
          break;
        case "journalctl": break;
        default: throw new AssertionException(Commands.Last());
      }
      return (0, "", "");
    }
  }
}
