using System.Diagnostics;
using System.Runtime.Versioning;
using static ZoneTree.Sql.Server.Daemon.MacOSCommand;

namespace ZoneTree.Sql.Server.Daemon;

[SupportedOSPlatform("macos")]
sealed class MacOSHost(ServiceInstance instance) : IServiceHost
{
  public ServiceInstance Instance { get; } = instance;
  public LaunchDaemon Job { get; } = new(instance);

  public IEnumerable<IServiceHost> Discover()
  {
    static IEnumerable<ServiceInstance> Registrations(string directory) =>
        Directory.Exists(directory) ? InstanceCatalog.Names(Directory.EnumerateFiles(directory,
            LaunchDaemon.Prefix + "*.plist").Select(Path.GetFileName), LaunchDaemon.Prefix, ".plist") : [];
    return Registrations(LaunchDaemon.AutoRoot).Concat(Registrations(LaunchDaemon.Root)).Distinct()
        .Select(name => new MacOSHost(name));
  }

  public (string State, string Pid) Describe()
  {
    if (!Active)
      return ("Stopped", "-");
    using var file = MacOSFiles.Open(Job.Running);
    Span<byte> pid = stackalloc byte[sizeof(int)];
    var id = RandomAccess.Read(file, pid, 0) == pid.Length ? BitConverter.ToInt32(pid).ToString() : "-";
    return (Ready ? "Running" : "Starting or stopping", id);
  }

  const string Launchctl = "/bin/launchctl";
  string Target => "system/" + Job.Label;

  public string ProcessPath => Environment.ProcessPath;
  public string Source => Cli.IsNative ? ProcessPath : null;
  public bool IsAdministrator => MacOSService.UserId() == 0;
  public bool Active => MacOSService.Held(Job.Running);
  bool Ready => MacOSService.Held(Job.Ready);
  public bool Automatic => File.Exists(Job.Automatic);

  public ServiceStartup Startup
  {
    get
    {
      MacOSFiles.Secure(Job.Disabled, file: true);
      return File.Exists(Job.Disabled) ? ServiceStartup.Disabled : Automatic ? ServiceStartup.Automatic : ServiceStartup.Manual;
    }
  }

  /// <summary>Moves the registration in or out of /Library/LaunchDaemons, which launchd loads at boot.</summary>
  public void SetAutostart(bool on)
  {
    if (on == Automatic)
      return;
    var (from, to) = on ? (Job.Manual, Job.Automatic) : (Job.Automatic, Job.Manual);
    MacOSFiles.Secure(from, file: true);
    MacOSFiles.Secure(Path.GetDirectoryName(to), create: true);
    MacOSFiles.Secure(to, file: true);
    File.Move(from, to);
  }

  public void Disable()
  {
    // Disabled before it stops, so launchd neither restarts it nor loads it at boot. launchctl first: if it fails,
    // nothing changed.
    Run(Launchctl, "disable", Target);
    if (!File.Exists(Job.Disabled))
    {
      MacOSFiles.Secure(Job.Home, create: true);
      using var file = new FileStream(Job.Disabled, FileMode.CreateNew, FileAccess.Write, FileShare.None);
      file.Write("Written by ztsqld disable. ztsqld enable removes it.\n"u8);
      File.SetUnixFileMode(file.SafeFileHandle, (UnixFileMode)0x1a4); // 0644
    }
    Stop();
  }

  public void Enable()
  {
    Run(Launchctl, "enable", Target);
    MacOSFiles.Secure(Job.Disabled, file: true);
    File.Delete(Job.Disabled);
  }
  public string Registration => Automatic ? Job.Automatic : Job.Manual;

  // Share one lock across invocations, including a CLI from a different tool version.
  public IDisposable BeginChange()
  {
    MacOSFiles.Secure(LaunchDaemon.Root, create: true);
    var path = LaunchDaemon.Root + "/installer.lock";
    MacOSFiles.Secure(path, file: true);
    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
  }

  // launchctl print's text is explicitly not an API. Only query whether the job is loaded.
  bool Loaded()
  {
    var (code, _) = Execute(Launchctl, ["print", Target], check: false);
    return code switch
    {
      0 => true,
      3 or 113 => false,
      _ => throw new IOException($"Cannot query {Target} (launchctl exit {code}).")
    };
  }

  public ServiceUnit Read(bool preview, bool discovery = false)
  {
    MacOSFiles.Secure(Job.Automatic, file: true);
    MacOSFiles.Secure(Job.Manual, file: true);
    if (File.Exists(Job.Manual) && Automatic)
      throw new IOException($"Found two registrations for {Job.Label}. Review both before continuing.");
    var path = Registration;
    if (!File.Exists(path))
    {
      if (!preview && Loaded())
        throw new IOException($"A different {Target} job is already loaded.");
      return null;
    }
    if (new FileInfo(path).Length > 65536)
      throw new IOException($"Unexpected registration at {path}.");
    var text = File.ReadAllText(path);
    return discovery && !text.Contains(LaunchDaemon.Marker, StringComparison.Ordinal) ? null : Job.Parse(text);
  }

  public void CheckPaths(ServiceUnit unit)
  {
    Job.Validate(unit);
    MacOSFiles.Secure(unit.Executable, file: true);
    MacOSFiles.Secure(Path.GetDirectoryName(unit.Data));
    unit.CheckDataPath();
  }

  public void Install(ServiceOptions options, ServiceUnit installed, CliTerminal ui, Func<string, string> environment) =>
      new MacOSInstaller(this, ui).Install(options, installed, environment);

  public void Uninstall(ServiceUnit unit, bool preview, bool purge, CliTerminal ui) =>
      new MacOSInstaller(this, ui).Uninstall(unit, preview, purge);

  public void Register(ServiceUnit unit, bool automatic)
  {
    var path = automatic ? Job.Automatic : Job.Manual;
    MacOSFiles.Secure(Path.GetDirectoryName(path), create: true);
    var stage = ServiceInstaller.Temporary(path);
    try
    {
      using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      {
        file.Write(System.Text.Encoding.UTF8.GetBytes(Job.Render(unit)));
        file.Flush(flushToDisk: true);
      }
      File.SetUnixFileMode(stage, (UnixFileMode)0x1a4); // 0644
      Run("/usr/bin/plutil", "-lint", stage);
      File.Move(stage, path);
    }
    finally
    {
      File.Delete(stage);
    }
  }

  public void Start()
  {
    var unit = Read(preview: false) ?? throw new IOException("Missing launchd registration.");
    CheckPaths(unit);
    if (MacOSAccount.Find(unit.User) is not { } uid || MacOSFiles.StatOwner(Job.Running) != uid ||
        MacOSFiles.StatOwner(Job.Ready) != uid)
      throw new IOException("Check the service account and reinstall the service.");
    MacOSFiles.CheckPrivateDirectory(unit.Data, uid);
    MacOSFiles.CheckPrivateDirectory(unit.Root.SystemDatabase, uid);
    MacOSFiles.CheckPrivateDirectory(Job.LogDirectory, uid);
    if (!Loaded())
      Run(Launchctl, "bootstrap", "system", Registration);
    else if (!Active)
      Run(Launchctl, "kickstart", Target);
    var timer = Stopwatch.StartNew();
    bool starting = false;
    while (!Active || !Ready)
    {
      if (Active)
        starting = true;
      else if (starting || timer.Elapsed.TotalSeconds > 15)
        throw new IOException($"The service did not start. Check ztsqld logs {Instance.Argument} and macOS background item settings.");
      if (timer.Elapsed.TotalSeconds > 120)
        throw new IOException($"Timed out waiting for the server to report ready. Check ztsqld logs {Instance.Argument}.");
      Thread.Sleep(100);
    }
  }

  public void Stop()
  {
    // Removing the job from this boot prevents a restart while upgrading. Its plist stays on disk.
    if (Loaded())
      Run(Launchctl, "bootout", Target);
    var timer = Stopwatch.StartNew();
    while (Active || Loaded())
    {
      if (timer.Elapsed.TotalSeconds > LaunchDaemon.ExitTimeout + 5)
        throw new IOException("Timed out waiting for launchd to stop ztsqld.");
      Thread.Sleep(100);
    }
  }

  public int Manage(string command, bool follow, CliTerminal ui)
  {
    if (command != "status" && !IsAdministrator)
      return ui.NeedsAdministrator(command, follow ? ["--name", Instance.Name, "--follow"] : ["--name", Instance.Name], false);
    if (command == "logs")
    {
      var user = Read(preview: true)?.User ?? LaunchDaemon.Account;
      if (MacOSAccount.Find(user) == null)
        throw new IOException("No ztsqld service account was found.");
      // Never read a file in a service-writable directory as root.
      AsService(user, follow ? ["/usr/bin/tail", "-n", "50", "-F", Job.LogFile]
          : ["/usr/bin/tail", "-n", "50", Job.LogFile], stream: true);
      return 0;
    }
    var unit = Read(preview: command == "status");
    if (unit == null)
      return ui.Failure(command, $"Instance {Instance.Name} is not installed.");
    if (command == "status")
    {
      var ready = Active && Ready;
      ui.Title(Job.Label);
      ui.Row("Instance", Instance.Name);
      ui.State(ready ? "active" : Active ? "Starting or stopping" : "inactive");
      ui.Row("Startup", Startup.ToString());
      ui.Row("Registration", Registration);
      ui.Row("Executable", unit.Executable);
      ui.Row("Version", InstanceCatalog.InstalledVersion(unit) ?? "unknown");
      ui.Row("Account", unit.User);
      ui.Row("Data", unit.Data);
      ui.Row("Log", Job.LogFile);
      InstanceCatalog.NoteOlder(ui, unit);
      return ready ? 0 : 1;
    }
    using var change = BeginChange();
    if (Read(preview: false) != unit)
      throw new IOException("The service registration changed. Retry the command.");
    if (command is "stop" or "restart")
      ui.Step("Draining active sessions…", Stop, "Stopped the service");
    if (command is "start" or "restart")
      ui.Step("Waiting for the server…", Start, "Server reported ready");
    return 0;
  }
}
