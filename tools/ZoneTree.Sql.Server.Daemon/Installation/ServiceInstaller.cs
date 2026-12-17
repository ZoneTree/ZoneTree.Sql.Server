namespace ZoneTree.Sql.Server.Daemon;

/// <summary>How a service starts: at boot, only on <c>ztsqld start</c>, or not at all until <c>ztsqld enable</c>.</summary>
enum ServiceStartup { Automatic, Manual, Disabled }

/// <summary>Service management stays outside the server and its request path.</summary>
interface IServiceHost
{
  /// <summary>Disabled whenever every start is blocked; otherwise the boot setting.</summary>
  ServiceStartup Startup { get; }
  /// <summary>Start at boot or only on start. Starts and stops nothing; while disabled, applies once enabled.</summary>
  void SetAutostart(bool on);
  /// <summary>Blocks every start (boot, start, restart after a crash), then stops a running server gracefully.</summary>
  void Disable();
  /// <summary>Lifts the block and restores the boot setting it kept. Starts nothing.</summary>
  void Enable();
  ServiceInstance Instance { get; }
  IEnumerable<IServiceHost> Discover();
  (string State, string Pid) Describe();
  IDisposable BeginChange();
  string Source { get; }
  string ProcessPath { get; }
  bool IsAdministrator { get; }
  bool Active { get; }
  // Discovery skips unrelated registrations with similar names. An explicit command must refuse them.
  ServiceUnit Read(bool preview, bool discovery = false);
  int Manage(string command, bool follow, CliTerminal ui);
  void Install(ServiceOptions options, ServiceUnit installed, CliTerminal ui, Func<string, string> environment);
  void Uninstall(ServiceUnit unit, bool preview, bool purge, CliTerminal ui);
  void CheckPaths(ServiceUnit unit);
  void Start();
  void Stop();
}

static class ServiceInstaller
{
  public static bool Approved(CliTerminal ui, bool preview, string prompt)
  {
    if (preview)
    {
      ui.Finish("Dry run complete. No changes were made.");
      return false;
    }
    if (!ui.Confirm(prompt))
      throw new OperationCanceledException();
    return true;
  }

  public static void Upgrade(IServiceHost host, CliTerminal ui, ServiceUnit unit, bool preview)
  {
    ui.Header("Service upgrade");
    ui.Section("Replace the executable");
    ui.Row("Instance", unit.Instance.Name);
    ui.Row("Target", unit.Executable);
    ui.Row("Data", $"Keep {unit.Data}");
    ui.Row("Service", "Drain and restart if running");
    if (!preview)
    {
      host.CheckPaths(unit);
      if (!File.Exists(unit.Executable))
        throw new IOException($"Missing {unit.Executable}. Run install to repair it.");
      if (SamePath(unit.Executable, host.ProcessPath))
        throw new ArgumentException("Run upgrade from a separate copy of the new release or the updated .NET tool.");
    }
    if (!Approved(ui, preview, "Upgrade this service?"))
      return;
    using var change = host.BeginChange();
    if (host.Read(preview: false) != unit)
      throw new IOException("The service registration changed during upgrade.");
    host.CheckPaths(unit);
    InstanceCatalog.CheckPaths(host, unit);
    var active = host.Active;
    var backup = Temporary(unit.Executable);
    var temp = StageBinary(host, unit);
    try
    {
      if (active)
        ui.Step("Draining active sessions…", host.Stop, "Drained and stopped the server");
      try
      {
        File.Replace(temp, unit.Executable, backup);
        ui.Done("Replaced the executable");
        if (active)
          ui.Step("Waiting for the new server…", host.Start, "Server reported ready");
        InstanceCatalog.WriteInfo(unit);
      }
      catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
          or InvalidOperationException or System.ServiceProcess.TimeoutException)
      {
        if (File.Exists(backup))
        {
          ui.Note($"Restoring the previous executable from {backup}.");
          if (active)
            host.Stop();
          File.Move(backup, unit.Executable, overwrite: true);
        }
        if (active)
          host.Start();
        throw new IOException($"Upgrade failed. The previous executable is in place. {e.Message}", e);
      }
      File.Delete(backup);
    }
    finally
    {
      File.Delete(temp);
    }
    ui.Finish(active ? "Upgraded. Server is ready." : "Upgraded. Service remains stopped.");
  }

  public static bool SamePath(string a, string b) =>
      string.Equals(a, b, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

  public static string Temporary(string path) => $"{path}.{Guid.NewGuid():N}.tmp";

  public static void CopyBinary(IServiceHost host, ServiceUnit unit)
  {
    Directory.CreateDirectory(unit.BinDir);
    host.CheckPaths(unit);
    var stage = StageBinary(host, unit);
    try
    {
      File.Move(stage, unit.Executable);
    }
    finally
    {
      File.Delete(stage);
    }
  }

  static string StageBinary(IServiceHost host, ServiceUnit unit)
  {
    var temp = Temporary(unit.Executable);
    try
    {
      using (var input = File.OpenRead(host.Source))
      using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      {
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
      }
      if (OperatingSystem.IsWindows())
        WindowsPaths.CheckExecutable(new FileInfo(temp));
      else
        File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
      return temp;
    }
    catch
    {
      File.Delete(temp);
      throw;
    }
  }
}
