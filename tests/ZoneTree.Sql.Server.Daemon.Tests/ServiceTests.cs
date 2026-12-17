using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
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
    unit = new ServiceUnit(ServiceInstance.Default, Path.Combine(directory.FullName, "bin"), Path.Combine(directory.FullName, "db"), "zt");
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
        .And.Contain(InstanceCatalog.Suggest(host)).And.Not.Contain("First administrator"));
    Assert.That(output.ToString().Contains('\x1b'), Is.False);
    Assert.That(host.Commands, Is.Empty);
    Assert.That(File.Exists(host.UnitPath), Is.False);
  }

  [Test]
  public void WizardRetriesBadInputAndCancelsBeforeChanges()
  {
    var tty = Script("", "relative", unit.BinDir, unit.Data, "root", unit.User, "bad", "", "y", "n", "",
        "one", "two", Secret, Secret, "n");
    Assert.That(Run("install", [], tty, password: null), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain("\x1b[").And.Contain("Service name").And.Contain("[default]")
        .And.Contain("Passwords differ").And.Contain("Cancelled").And.Contain("Start on demand only").And.Not.Contain(Secret));
    Assert.That(host.Commands.Any(c => c.StartsWith("useradd", StringComparison.Ordinal)), Is.False);
    Assert.That(Directory.Exists(unit.Data), Is.False);
    Assert.That(File.Exists(unit.Executable), Is.False);
  }

  [Test]
  public void WizardValidatesTheServiceNameBeforeLookingUpAnInstallation()
  {
    var selected = unit with { Instance = new ServiceInstance("reports") };
    var reports = new TestHost(directory.FullName, selected);
    var result = ServiceCommand.Run("install", [.. Options, "--admin", "admin", "--no-start", "--no-autostart"],
        key => key == "ZTSQLD_ADMIN_PASSWORD" ? Secret : null, reports, Script("../bad", "Reports", "", "y"));
    Assert.That(result, Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain("Service name").And.Contain("for --name").And.Contain(selected.Instance.UnitName));
    Assert.That(ServiceUnit.Read(selected.Instance, reports.UnitPath), Is.EqualTo(selected));
    Assert.That(File.Exists(host.UnitPath), Is.False);

    output.GetStringBuilder().Clear();
    result = ServiceCommand.Run("install", ["--dry-run", "--no-start", "--no-autostart"], _ => null, reports, Script("reports"));
    Assert.That(result, Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain("Existing data").And.Contain(selected.Data));
  }

  [Test]
  public void FlagsSkipPromptsAndTheWizardUsesTheSameInitAndReadinessChecks()
  {
    Assert.That(Run("install", [.. Options, "--name", "default", "--admin", "dbadmin", "--listen=127.0.0.1:9001", "--no-autostart"],
        Script("", Secret, Secret, ""), password: null), Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Not.Contain("Service name"));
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
    Assert.That(ServiceUnit.Read(unit.Instance, host.UnitPath), Is.EqualTo(unit));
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
    Assert.That(Directory.GetFiles(unit.BinDir), Is.EquivalentTo(new[] { unit.Executable, unit.InfoPath }));
  }

  [Test]
  public void InstancesStatusAndVersionPointOutAnInstanceOlderThanTheTool()
  {
    const string Note = "runs 1.0.0.0, older than this tool's";
    var terminal = new CliTerminal(output, output, null, null, false, false);
    int Notes() => output.ToString().Split(Note).Length - 1;
    Assert.That(Install("--no-start"), Is.Zero, output.ToString());
    // The installation records this tool's release: nothing to point out.
    output.GetStringBuilder().Clear();
    Assert.That(Run("instances", []), Is.Zero);
    Assert.That(Run("status", []), Is.EqualTo(1), "Stopped.");
    ServiceCommand.NoteOlderInstances(terminal, host);
    Assert.That(output.ToString(), Does.Match($@"Version\s+{Regex.Escape(Cli.Version)}\n").And.Not.Contain("older than"));

    // The tool was updated after the installation, which kept its own copy of the executable.
    var info = File.ReadAllLines(unit.InfoPath);
    info[0] = "1.0.0.0";
    File.WriteAllLines(unit.InfoPath, info);
    output.GetStringBuilder().Clear();
    Assert.That(Run("instances", []), Is.Zero);
    Assert.That(Notes(), Is.EqualTo(1), output.ToString());
    Assert.That(output.ToString(), Does.Match(@"default\s+Stopped\s+Automatic\s+-\s+1\.0\.0\.0\s"), "The table keeps a row a line.");
    Assert.That(Run("status", []), Is.EqualTo(1));
    Assert.That(Notes(), Is.EqualTo(2), output.ToString());
    ServiceCommand.NoteOlderInstances(terminal, host);
    Assert.That(Notes(), Is.EqualTo(3), output.ToString());
    Assert.That(output.ToString(), Does.Contain($"{Cli.Elevated} upgrade --name default"));

    Assert.That(Run("upgrade", ["--non-interactive"]), Is.Zero, output.ToString());
    Assert.That(InstanceCatalog.InstalledVersion(unit), Is.EqualTo(Cli.Version));
    output.GetStringBuilder().Clear();
    Assert.That(Run("instances", []), Is.Zero);
    ServiceCommand.NoteOlderInstances(terminal, host);
    Assert.That(output.ToString(), Does.Not.Contain("older than"));

    // A newer instance, or a release that is no version number, is for the user to judge.
    info[0] = "99.0.0.0";
    File.WriteAllLines(unit.InfoPath, info);
    ServiceCommand.NoteOlderInstances(terminal, host);
    info[0] = "1.0.0-preview";
    File.WriteAllLines(unit.InfoPath, info);
    ServiceCommand.NoteOlderInstances(terminal, host);
    Assert.That(output.ToString(), Does.Not.Contain("older than"));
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
    Assert.That(Run("install", ["--non-interactive", .. Options, "--no-start", "--no-autostart"], password: null), Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain("Leave running or stopped").And.Contain("Leave boot setting"));
    Assert.That(host.Started && host.Enabled, Is.True);
  }

  [Test]
  public void DisableBlocksEveryStartUntilEnableRestoresTheBootSetting()
  {
    Assert.That(Install(), Is.Zero, output.ToString());
    Assert.That(host.Started && host.Enabled, Is.True);
    var before = host.Commands.Count;
    Assert.That(Run("disable", []), Is.Zero, output.ToString());
    Assert.That(host.Started, Is.False);
    Assert.That(File.ReadAllText(host.DisabledPath), Does.Contain($"ConditionPathExists=!{host.DisabledPath}"));
    Assert.That(host.Enabled, Is.True, "systemd keeps the boot setting while the drop-in blocks starts");
    var issued = host.Commands.Skip(before).ToList();
    Assert.That(issued.IndexOf("systemctl daemon-reload"), Is.GreaterThanOrEqualTo(0).And.LessThan(issued.IndexOf("systemctl stop ztsqld-default.service")),
        "Blocked before it stops");
    Assert.That(Run("disable", []), Is.Zero);
    Assert.That(output.ToString(), Does.Contain("Already disabled"));

    output.GetStringBuilder().Clear();
    Assert.That(Run("start", []), Is.EqualTo(1));
    Assert.That(Run("restart", []), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain("is disabled").And.Contain("enable"));
    Assert.That(Run("status", []), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain("Disabled"));
    Assert.That(Run("install", ["--non-interactive", .. Options], password: null), Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain("is disabled and stays stopped"));
    Assert.That(host.Started, Is.False);

    // The boot setting changes while disabled and applies once enabled; enable starts nothing.
    Assert.That(Run("autostart", ["off"]), Is.Zero, output.ToString());
    Assert.That(host.Enabled, Is.False);
    Assert.That(Run("enable", []), Is.Zero, output.ToString());
    Assert.That(Directory.Exists(Path.GetDirectoryName(host.DisabledPath)), Is.False);
    Assert.That(host.Started, Is.False);
    Assert.That(output.ToString(), Does.Contain("Startup is manual"));
    Assert.That(Run("enable", []), Is.Zero);
    Assert.That(output.ToString(), Does.Contain("Already enabled"));
    Assert.That(Run("autostart", ["--name", "default", "on"]), Is.Zero, output.ToString());
    Assert.That(host.Enabled && !host.Started, Is.True, "autostart starts nothing");
    Assert.That(Run("start", []), Is.Zero);
    Assert.That(host.Started, Is.True);
    output.GetStringBuilder().Clear();
    Assert.That(Run("instances", []), Is.Zero);
    Assert.That(output.ToString(), Does.Contain("STARTUP").And.Match(@"default\s+Running\s+Automatic"));
  }

  [Test]
  public void UninstallLiftsADisableSoAReinstallStarts()
  {
    Assert.That(Install(), Is.Zero, output.ToString());
    Directory.CreateDirectory(Path.GetDirectoryName(host.DisabledPath));
    var other = Path.Combine(Path.GetDirectoryName(host.DisabledPath), "limits.conf");
    File.WriteAllText(other, "[Service]\n");
    Assert.That(Run("disable", []), Is.Zero, output.ToString());
    Assert.That(Run("uninstall", ["--non-interactive"]), Is.Zero, output.ToString());
    Assert.That(File.Exists(host.DisabledPath), Is.False);
    Assert.That(File.Exists(other), Is.True, "Only its own drop-in is removed.");
    File.Delete(other);
    Assert.That(Install(), Is.Zero, output.ToString());
    Assert.That(host.Started, Is.True);
  }

  [Test]
  public void StartupCommandsNeedAnInstallationRootAndOnOrOff()
  {
    Assert.That(Run("disable", []), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain("not installed"));
    Assert.That(Install("--no-start", "--no-autostart"), Is.Zero, output.ToString());
    Assert.That(host.Enabled, Is.False);
    Assert.That(Run("autostart", []), Is.EqualTo(2));
    Assert.That(Run("autostart", ["maybe"]), Is.EqualTo(2));
    Assert.That(Run("autostart", ["on", "--unknown"]), Is.EqualTo(2));
    Assert.That(host.Enabled, Is.False);
    host.Root = false;
    output.GetStringBuilder().Clear();
    Assert.That(Run("disable", []), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain("Disabling the service requires administrator privileges"));
    Assert.That(Run("autostart", ["on"]), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain("autostart on"));
    Assert.That(File.Exists(host.DisabledPath) || host.Enabled, Is.False);
  }

  [Test]
  public void WithoutRootATerminalOffersToRunTheSameCommandThroughSudo()
  {
    Assert.That(Install("--no-start"), Is.Zero, output.ToString());
    host.Root = false;
    string[] ran = null;
    var tty = Script("", "n");
    tty.Sudo = args =>
    {
      ran = args;
      return 7;
    };
    Assert.That(Run("disable", ["--name", "default"], tty), Is.EqualTo(7), output.ToString());
    Assert.That(ran, Is.EqualTo(new[] { "disable", "--name", "default" }));
    Assert.That(output.ToString(), Does.Contain("Run it with sudo now?"));
    ran = null;
    Assert.That(Run("autostart", ["off"], tty), Is.EqualTo(1));
    Assert.That(ran, Is.Null);
    Assert.That(output.ToString(), Does.Contain($"{Cli.Elevated} autostart off"));
    output.GetStringBuilder().Clear();
    var batch = new CliTerminal(output, output, () => throw new AssertionException("unexpected input"), null, false, false)
    {
      Sudo = _ => throw new AssertionException("sudo without a terminal")
    };
    Assert.That(Run("enable", [], batch), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain($"{Cli.Elevated} enable").And.Not.Contain("sudo now"));
    Assert.That(File.Exists(host.DisabledPath), Is.False);
  }

  [Test]
  public void AnInstallWithoutRootOffersSudoBeforeAskingAnything()
  {
    host.Root = false;
    string[] ran = null;
    var tty = Script("");
    tty.Sudo = args =>
    {
      ran = args;
      return 0;
    };
    Assert.That(Run("install", [], tty), Is.Zero, output.ToString());
    Assert.That(ran, Is.EqualTo(new[] { "install" }), "The elevated install asks for the name itself.");
    Assert.That(output.ToString(), Does.Contain("requires administrator privileges").And.Not.Contain("Service name"));
    Assert.That(File.Exists(host.UnitPath) || Directory.Exists(unit.Data), Is.False);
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

  [Test]
  public void ServiceCanListenOnlyOnAUnixSocket()
  {
    var socket = "unix:" + Path.Combine(unit.Data, "sql.sock");
    Assert.That(Install("--listen", socket), Is.Zero, output.ToString());
    var config = DaemonConfig.Load(new Dictionary<string, List<string>> { ["data"] = [unit.Data] }, _ => null);
    Assert.That(config.Listen, Is.EqualTo(new[] { socket }));
    Assert.That(output.ToString(), Does.Contain("zt+unix://").And.Not.Contain("127.0.0.1"));
  }

  [Test]
  public void WizardOffersAnotherPortAndRetriesInvalidChoices()
  {
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var busy = (IPEndPoint)listener.LocalEndpoint;
    var suggested = InstanceCatalog.Suggest(host);
    var tty = Script("", "y", "99999", busy.Port.ToString(), "", "y");
    Assert.That(Run("install", [.. Options, "--admin", "dbadmin", "--listen", busy.ToString(), "--no-autostart"], tty),
        Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain("in use").And.Contain("New port").And.Contain("65535").And.Contain(suggested));
    var config = DaemonConfig.Load(new Dictionary<string, List<string>> { ["data"] = [unit.Data] }, _ => null);
    Assert.That(config.Listen, Does.Contain(suggested).And.Not.Contain(busy.ToString()));
  }

  [Test]
  public void WizardRechecksExistingSettingsWithoutReplacingThem()
  {
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    Assert.That(Install("--listen", listener.LocalEndpoint.ToString(), "--no-start"), Is.Zero, output.ToString());
    var before = File.ReadAllText(unit.Root.ConfigFile);
    var edited = before.Replace(listener.LocalEndpoint.ToString(), InstanceCatalog.Suggest(host));
    var prompt = 0;
    var tty = new CliTerminal(output, output, () =>
    {
      if (++prompt == 2)
        File.WriteAllText(unit.Root.ConfigFile, edited);
      Assert.That(prompt, Is.LessThanOrEqualTo(3));
      return "y";
    }, null, true, false);
    Assert.That(Run("install", ["--name=default", "--no-autostart"], tty), Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain("Check again"));
    Assert.That(File.ReadAllText(unit.Root.ConfigFile), Is.EqualTo(edited));
    Assert.That(host.Started, Is.True);
  }

  [Test]
  public void CanRegisterWithABusyPortWhenStartIsDeferred()
  {
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    Assert.That(Install("--listen", listener.LocalEndpoint.ToString(), "--no-start"), Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain("in use"));
    Assert.That(host.Started, Is.False);
  }

  [Test]
  public void ActiveTcpPortAndOverlappingWildcardsAreRejectedBeforeCreatingData()
  {
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var endpoint = (IPEndPoint)listener.LocalEndpoint;
    Assert.That(Install("--listen", endpoint.ToString()), Is.EqualTo(2), output.ToString());
    Assert.That(output.ToString(), Does.Contain("in use"));
    var config = new ConfigFileModel { Listen = [endpoint.ToString(), $"0.0.0.0:{endpoint.Port}"] };
    listener.Stop();
    var error = Assert.Throws<ArgumentException>(() => InstanceCatalog.CheckListeners(host, unit, config,
        new CliTerminal(output, output, null, null, false, false), starting: true));
    Assert.That(error.Message, Does.Contain("overlaps"));
    Assert.That(Directory.Exists(unit.Data), Is.False);
  }

  [Test]
  public void DiscoverySkipsUnrelatedUnitsAndRefusesToManageThem()
  {
    File.WriteAllText(host.UnitPath, "[Unit]\nDescription=Manual service\n");
    Assert.That(Run("instances", []), Is.Zero);
    Assert.That(output.ToString(), Does.Contain("No installed ztsqld instances"));
    Assert.That(Install(), Is.EqualTo(1));
    Assert.That(Run("stop", []), Is.EqualTo(1));
    Assert.That(File.ReadAllText(host.UnitPath), Does.Contain("Manual service"));
    File.WriteAllText(host.UnitPath, unit.Render() + "Modified\n");
    Assert.That(Run("instances", []), Is.EqualTo(1), "Changes to a managed unit must remain visible.");
  }

  [Test]
  public void DiscoveryReadsEditedConfigurationAndRefusesLinks()
  {
    Assert.That(Install("--no-start"), Is.Zero, output.ToString());
    File.WriteAllText(unit.Root.ConfigFile, """{"listen":["127.0.0.1:12345"]}""");
    output.GetStringBuilder().Clear();
    Assert.That(Run("instances", []), Is.Zero, output.ToString());
    Assert.That(output.ToString(), Does.Contain("127.0.0.1:12345"));
    var config = Path.Combine(directory.FullName, "outside.json");
    File.Move(unit.Root.ConfigFile, config);
    File.CreateSymbolicLink(unit.Root.ConfigFile, config);
    Assert.That(Run("instances", []), Is.EqualTo(1));
    Assert.That(output.ToString(), Does.Contain("regular configuration file"));
    File.WriteAllText(host.Source, "release 2");
    Assert.That(Run("upgrade", ["--non-interactive"]), Is.Zero, output.ToString());
    Assert.That(File.ReadAllText(unit.Executable), Is.EqualTo("release 2"));
    Assert.That(host.Started, Is.False);
  }

  [Test]
  public void InstallationRechecksTheDirectoryAfterReviewAndReleasesTheLockOnFailure()
  {
    var options = new ServiceOptions("install", ["--non-interactive", .. Options]);
    var terminal = new CliTerminal(output, output, null, null, false, false);
    var plan = InstallPlan.Create(options, null, terminal, _ => null, host);
    Directory.CreateDirectory(unit.Data);
    File.WriteAllText(Path.Combine(unit.Data, "unexpected"), "keep");
    Assert.Throws<IOException>(() => InstanceCatalog.BeginInstall(host, plan, installed: false));
    using var locked = host.BeginChange();
    Assert.That(File.Exists(unit.Executable), Is.False);
  }

  [Test]
  public void NamedServicesKeepIndependentStateAcrossUpgradeRollbackAndPurge()
  {
    var name = new ServiceInstance("analytics");
    var other = new ServiceUnit(name, Path.Combine(directory.FullName, "bin2"), Path.Combine(directory.FullName, "db2"), unit.User);
    var second = new TestHost(directory.FullName, other) { AccountExists = true };
    second.Siblings.Add(host);
    host.Siblings.Add(second);
    var batch = new CliTerminal(output, output, null, null, false, false);
    int Named(string command, params string[] args) =>
        ServiceCommand.Run(command, ["--name", name.Name, .. args], key => key == "ZTSQLD_ADMIN_PASSWORD" ? Secret : null,
            second, batch);
    string[] options = ["--non-interactive", "--data", other.Data, "--bin-dir", other.BinDir, "--service-user", unit.User];
    var firstAddress = InstanceCatalog.Suggest(host);
    Assert.That(Install("--no-start", "--listen", firstAddress), Is.Zero, output.ToString());
    var secondAddress = InstanceCatalog.Suggest(second);
    Assert.That(secondAddress, Is.Not.EqualTo(firstAddress));
    Assert.That(Named("install", [.. options, "--dry-run", "--listen", firstAddress.Replace("127.0.0.1", "localhost")]), Is.Zero);
    Assert.That(output.ToString(), Does.Contain("also uses"));
    Assert.That(Named("install", [.. options, "--listen", secondAddress, "--data", Path.Combine(unit.Data, "nested")]), Is.EqualTo(2));
    Assert.That(Named("install", [.. options, "--listen", secondAddress, "--bin-dir", unit.BinDir]), Is.EqualTo(2));
    Assert.That(File.Exists(second.UnitPath) || Directory.Exists(other.Data), Is.False);
    Assert.That(Named("install", options), Is.Zero, output.ToString());
    Assert.That(second.Commands, Has.None.StartsWith("useradd"));
    Assert.That(second.Started && !host.Started, Is.True);
    Assert.That(ServiceUnit.Read(name, second.UnitPath), Is.EqualTo(other));
    Assert.Throws<IOException>(() => ServiceUnit.Read(unit.Instance, second.UnitPath));
    Assert.That(Named("logs", "--follow"), Is.Zero);
    Assert.That(second.Commands.Last(), Does.Contain("-u ztsqld-analytics.service"));
    output.GetStringBuilder().Clear();
    Assert.That(Run("instances", []), Is.Zero, output.ToString());
    var list = output.ToString().Split('\n');
    Assert.That(list.Single(line => line.StartsWith("analytics", StringComparison.Ordinal)),
        Does.Contain("Running").And.Contain(secondAddress).And.Contain(other.Data).And.Contain(Cli.Version));
    Assert.That(list.Single(line => line.StartsWith("default", StringComparison.Ordinal)),
        Does.Contain("Stopped").And.Contain(firstAddress).And.Contain(unit.Data));
    Assert.That(Run("start", []), Is.Zero);
    Assert.That(Named("install", "--non-interactive"), Is.Zero, output.ToString());
    File.WriteAllText(second.Source, "release 2");
    second.FailStart = true;
    Assert.That(Named("upgrade", "--non-interactive"), Is.EqualTo(1));
    Assert.That(second.Started && host.Started, Is.True);
    Assert.That(File.ReadAllText(other.Executable), Is.EqualTo("release 1"));
    Assert.That(Named("upgrade", "--non-interactive"), Is.Zero, output.ToString());
    Assert.That(File.ReadAllText(other.Executable), Is.EqualTo("release 2"));
    Assert.That(File.ReadAllText(unit.Executable), Is.EqualTo("release 1"));
    Assert.That(ServiceCommand.Run("uninstall", ["--name", name.Name, "--purge"], _ => null, second,
        Script(unit.Data)), Is.EqualTo(1));
    Assert.That(second.Started, Is.True);
    Assert.That(ServiceCommand.Run("uninstall", ["--name", name.Name, "--purge"], _ => null, second,
        Script(other.Data, "y")), Is.Zero, output.ToString());
    Assert.That(Directory.Exists(other.Data) || File.Exists(other.InfoPath) || File.Exists(second.UnitPath), Is.False);
    Assert.That(host.Started && unit.Root.IsInitialized && File.Exists(unit.Executable), Is.True);
  }

  sealed class TestHost(string directory, ServiceUnit unit) : LinuxHost(unit.Instance)
  {
    public List<TestHost> Siblings { get; } = [];
    public override IEnumerable<IServiceHost> Discover() => Siblings.Append(this).Where(h => File.Exists(h.UnitPath));
    public override IDisposable BeginChange() => new FileStream(Path.Combine(directory, "installer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    public override string UnitPath => Path.Combine(directory, Instance.UnitName);
    public override string Source => Path.Combine(directory, "source");
    public override void CheckVisibility(string path) { }
    public override void CheckProtectedPath(string path) { }
    protected override void CreateDataDirectory(ServiceUnit service, string group) => Directory.CreateDirectory(service.Data);
    public List<string> Commands { get; } = [];
    public bool Started, Enabled, FailStart, Root = true;
    public string Password, Undeletable;
    public bool AccountExists;

    protected override (int Code, string Output, string Error) Execute(string tool, string[] args, string input = null, bool stream = false)
    {
      Commands.Add($"{tool} {string.Join(' ', args)}");
      switch (tool)
      {
        case "id": return (0, Root ? "0" : "1000", "");
        case "getent": return AccountExists ? (0, $"{unit.User}:x:123:123:service:/:/usr/sbin/nologin", "") : (2, "", "");
        case "useradd": AccountExists = true; break;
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
              if (args[1] != Instance.UnitName || !File.Exists(UnitPath))
                return (4, "LoadState=not-found", "");
              return (0, $"LoadState=loaded\nFragmentPath={UnitPath}\nActiveState={(Started ? "active" : "inactive")}\n" +
                  $"UnitFileState={(Enabled ? "enabled" : "disabled")}", "");
            // As systemd does, a start whose condition fails is skipped: it succeeds and nothing runs.
            case "start" or "restart" when File.Exists(DisabledPath):
              break;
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
            case "disable":
              Enabled = false;
              Started &= !args.Contains("--now");
              break;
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
