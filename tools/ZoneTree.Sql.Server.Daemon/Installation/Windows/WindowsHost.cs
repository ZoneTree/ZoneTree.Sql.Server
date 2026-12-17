using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>SCM owns the registration. Never infer the paths to replace or remove from an arbitrary command line.</summary>
[SupportedOSPlatform("windows")]
partial class WindowsHost(ServiceInstance instance) : IServiceHost
{
  public ServiceInstance Instance { get; } = instance;
  const string Services = @"SYSTEM\CurrentControlSet\Services";
  string Name => Instance.Id;
  string Key => Services + @"\" + Name;

  public virtual IEnumerable<IServiceHost> Discover()
  {
    using var services = Registry.LocalMachine.OpenSubKey(Services) ?? throw new IOException("Cannot read service registrations.");
    return InstanceCatalog.Names(services.GetSubKeyNames(), ServiceInstance.Prefix, "").Select(name => new WindowsHost(name));
  }

  public IDisposable BeginChange()
  {
    var directory = Path.GetDirectoryName(Instance.WindowsBin);
    WindowsPaths.CheckPath(directory, executable: true);
    Directory.CreateDirectory(directory);
    WindowsPaths.CheckPath(directory, executable: true);
    var file = new FileInfo(Path.Combine(directory, "installer.lock"));
    WindowsPaths.CheckExecutable(file);
    return new FileStream(file.FullName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
  }

  public (string State, string Pid) Describe()
  {
    using var service = new ServiceController(Name);
    var state = service.Status;
    using var process = state == ServiceControllerStatus.Running && IsAdministrator ? ServiceProcess(service) : null;
    return (state.ToString(), process?.Id.ToString() ?? "-");
  }

  static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

  public virtual string ProcessPath => Environment.ProcessPath;
  public virtual string Source => Cli.IsNative ? ProcessPath : null;
  public virtual bool IsAdministrator
  {
    get
    {
      using var identity = WindowsIdentity.GetCurrent();
      return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
  }

  public static string CommandLine(ServiceUnit unit) => $"\"{unit.Executable}\" --windows-service {unit.Instance.Argument} --data \"{unit.Data}\"";

  public virtual ServiceUnit Read(bool preview, bool discovery = false)
  {
    using var key = Registry.LocalMachine.OpenSubKey(Key);
    if (key == null || discovery && key.GetValue("ZtsqldBinDir") == null && key.GetValue("ZtsqldData") == null)
      return null;
    if (key.GetValue("Type") is 0x10 && key.GetValue("ZtsqldBinDir") is string bin && key.GetValue("ZtsqldData") is string data &&
        key.GetValue("ZtsqldUser") is string account && key.GetValue("ObjectName") is string actual &&
        account.Equals(actual, StringComparison.OrdinalIgnoreCase))
    {
      var unit = new ServiceUnit(Instance, bin, data, account);
      WindowsPaths.Validate(unit);
      if (key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string == CommandLine(unit))
        return unit;
    }
    throw new IOException($"The {Name} service was installed manually or edited. Check its registration in Services.");
  }

  // sc.exe is only used for configuration. State and readiness come from SCM, independent of display language.
  static void Configure(params string[] args)
  {
    var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
    {
      UseShellExecute = false,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      WorkingDirectory = Environment.SystemDirectory
    };
    start.Environment.Remove("ZTSQLD_ADMIN_PASSWORD");
    start.Environment.Remove("ZTSQLD_SERVICE_PASSWORD");
    foreach (var arg in args)
      start.ArgumentList.Add(arg);
    using var process = Process.Start(start);
    var error = process.StandardError.ReadToEndAsync();
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    if (process.ExitCode != 0)
      throw new IOException($"sc.exe {args[0]} failed ({process.ExitCode}). {output} {error.GetAwaiter().GetResult()}".TrimEnd());
  }

  public virtual void PrepareData(ServiceUnit unit, bool grant, InstallPlan plan, string password)
  {
    var service = WindowsAccount.Sid(unit.User);
    WindowsPaths.PrepareData(unit, service, grant);
    if (plan.Configuration != null)
    {
      var sample = System.Text.Json.JsonSerializer.Serialize(plan.Configuration, ConfigJson.Default.ConfigFileModel) + Environment.NewLine;
      Cli.Initialize(unit.Root, plan.Admin, password, sample, log: false);
      WindowsPaths.GrantCredentials(unit.Root.SystemDatabase, service);
    }
  }

  public virtual void Register(ServiceUnit unit, string password)
  {
    WindowsAccount.Register(unit, password);
    try
    {
      using var key = Registry.LocalMachine.OpenSubKey(Key, writable: true) ?? throw new IOException("Missing service registration.");
      key.SetValue("ZtsqldBinDir", unit.BinDir);
      key.SetValue("ZtsqldData", unit.Data);
      key.SetValue("ZtsqldUser", key.GetValue("ObjectName") as string ?? unit.User);
      Configure("failure", Name, "reset=", "86400", "actions=", "restart/5000/restart/30000");
      if (!EventLog.SourceExists(Name))
        EventLog.CreateEventSource(Name, "Application");
      else if (!EventLog.LogNameFromSourceName(Name, ".").Equals("Application", StringComparison.OrdinalIgnoreCase))
        throw new IOException($"Another Windows event log already uses the {Name} source.");
    }
    catch
    {
      Remove();
      throw;
    }
  }

  public virtual void Remove() => Configure("delete", Name);

  // SCM keeps one start type, so Disabled would forget whether the service started at boot. Keep that beside it.
  const string AutostartValue = "ZtsqldAutostart";

  public ServiceStartup Startup
  {
    get
    {
      using var service = new ServiceController(Name);
      return service.StartType switch
      {
        ServiceStartMode.Automatic => ServiceStartup.Automatic,
        ServiceStartMode.Disabled => ServiceStartup.Disabled,
        _ => ServiceStartup.Manual
      };
    }
  }

  public void SetAutostart(bool on)
  {
    if (Startup == ServiceStartup.Disabled)
      RememberAutostart(on);
    else
      Configure("config", Name, "start=", on ? "auto" : "demand");
  }

  public void Disable()
  {
    var startup = Startup;
    if (startup != ServiceStartup.Disabled)
    {
      RememberAutostart(startup == ServiceStartup.Automatic);
      // Disabled before it stops, so neither a recovery action nor a start runs it in between.
      Configure("config", Name, "start=", "disabled");
    }
    Stop();
  }

  public void Enable()
  {
    using var key = Registry.LocalMachine.OpenSubKey(Key, writable: true) ?? throw new IOException("Missing service registration.");
    // A service disabled outside ztsqld has no remembered setting and starts on demand.
    Configure("config", Name, "start=", key.GetValue(AutostartValue) is 1 ? "auto" : "demand");
    key.DeleteValue(AutostartValue, throwOnMissingValue: false);
  }

  void RememberAutostart(bool on)
  {
    using var key = Registry.LocalMachine.OpenSubKey(Key, writable: true) ?? throw new IOException("Missing service registration.");
    key.SetValue(AutostartValue, on ? 1 : 0, RegistryValueKind.DWord);
  }

  public virtual void CheckPaths(ServiceUnit unit) => WindowsPaths.Check(unit);

  public void Install(ServiceOptions options, ServiceUnit installed, CliTerminal ui, Func<string, string> environment) =>
      new WindowsInstaller(this, ui).Install(options, installed, environment);

  public void Uninstall(ServiceUnit unit, bool preview, bool purge, CliTerminal ui) =>
      new WindowsInstaller(this, ui).Uninstall(unit, preview, purge);

  public virtual bool Active
  {
    get
    {
      using var service = new ServiceController(Name);
      return service.Status switch
      {
        ServiceControllerStatus.Running => true,
        ServiceControllerStatus.Stopped => false,
        var state => throw new IOException($"Service state is {state}. Wait until it is running or stopped.")
      };
    }
  }

  public virtual void Start()
  {
    using var service = new ServiceController(Name);
    if (service.Status == ServiceControllerStatus.Running)
      return;
    if (service.Status == ServiceControllerStatus.Stopped)
    {
      try
      {
        service.Start();
      }
      catch (InvalidOperationException e) when (e.InnerException is Win32Exception { NativeErrorCode: 1069 })
      {
        throw new IOException("Windows service logon failed. Check the service password and the Log on as a service right.", e);
      }
    }
    var watch = Stopwatch.StartNew();
    do
    {
      service.Refresh();
      if (service.Status == ServiceControllerStatus.Running)
        return;
      if (service.Status == ServiceControllerStatus.Stopped)
        break;
      Thread.Sleep(150);
    } while (watch.Elapsed < Timeout);
    throw new IOException($"The server did not report ready. Check ztsqld logs {Instance.Argument}.");
  }

  // SCM can report Stopped before Windows releases the executable. Wait for this exact process before upgrading.
  public virtual void Stop()
  {
    using var service = new ServiceController(Name);
    if (service.Status == ServiceControllerStatus.Stopped)
      return;
    if (service.Status == ServiceControllerStatus.StartPending)
      service.WaitForStatus(ServiceControllerStatus.Running, Timeout);
    using var process = ServiceProcess(service);
    if (service.Status != ServiceControllerStatus.StopPending)
      service.Stop(stopDependentServices: false);
    service.WaitForStatus(ServiceControllerStatus.Stopped, Timeout);
    if (process != null && !process.WaitForExit(10000))
      throw new IOException("The service process has not exited.");
  }

  [StructLayout(LayoutKind.Sequential)]
  struct ServiceStatus
  {
    public uint Type, State, Controls, ExitCode, ServiceExitCode, Checkpoint, WaitHint;
    public int ProcessId;
    public uint Flags;
  }

  [LibraryImport("advapi32.dll", SetLastError = true)]
  private static partial int QueryServiceStatusEx(SafeHandle service, int level, out ServiceStatus status, int size, out int needed);

  static Process ServiceProcess(ServiceController service)
  {
    using var handle = service.ServiceHandle;
    if (QueryServiceStatusEx(handle, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _) == 0)
      throw new Win32Exception(Marshal.GetLastPInvokeError());
    if (status.ProcessId == 0)
      return null;
    try
    {
      return Process.GetProcessById(status.ProcessId);
    }
    catch (ArgumentException)
    {
      return null;
    }
  }

  public int Manage(string command, bool follow, CliTerminal ui)
  {
    if (command == "logs")
    {
      WindowsLog.Read(Instance, follow);
      return 0;
    }
    if (Read(preview: true) is not { } unit)
      return ui.Failure(command, $"Instance {Instance.Name} is not installed.", example: $"{Cli.Executable} install {Instance.Argument}");
    if (command == "status")
    {
      using var service = new ServiceController(Name);
      var state = service.Status;
      ui.Title("Service status  ·  Windows");
      ui.Row("Instance", Instance.Name);
      ui.Blank();
      ui.State(state switch
      {
        ServiceControllerStatus.Running => "active",
        ServiceControllerStatus.Stopped => "inactive",
        _ => state.ToString()
      });
      ui.Row("Startup", Startup.ToString());
      if (state == ServiceControllerStatus.Running && IsAdministrator)
      {
        using var process = ServiceProcess(service);
        if (process != null)
        {
          ui.Row("PID", process.Id.ToString());
          ui.Row("Running since", process.StartTime.ToUniversalTime().ToString("u"));
        }
      }
      ui.Row("Account", unit.User);
      ui.Row("Data", unit.Data);
      ui.Row("Config", unit.Root.ConfigFile);
      ui.Row("Version", InstanceCatalog.InstalledVersion(unit) ?? "unknown");
      InstanceCatalog.NoteOlder(ui, unit);
      ui.Command("Logs", $"{Cli.Executable} logs {Instance.Argument} --follow");
      return state == ServiceControllerStatus.Running ? 0 : 1;
    }
    if (!IsAdministrator)
      return ui.NeedsAdministrator(command, ["--name", Instance.Name], false);
    if (command is "stop" or "restart")
      Stop();
    if (command is "start" or "restart")
      Start();
    ui.Finish(command switch { "start" => "Service started.", "stop" => "Service stopped.", _ => "Service restarted." });
    return 0;
  }
}
