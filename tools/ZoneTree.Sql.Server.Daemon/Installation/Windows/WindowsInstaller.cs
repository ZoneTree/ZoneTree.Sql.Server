using System.Runtime.Versioning;
using System.Security.Principal;
using static ZoneTree.Sql.Server.Daemon.ServiceInstaller;

namespace ZoneTree.Sql.Server.Daemon;

[SupportedOSPlatform("windows")]
sealed class WindowsInstaller(WindowsHost host, CliTerminal ui)
{
  public void Install(ServiceOptions options, ServiceUnit installed, Func<string, string> env)
  {
    ui.Header(options.DryRun ? "Installation preview" : "Service installation");
    string Setting(string flag, string label, string current, string fallback) =>
        options.Get(flag) is { } value ? WindowsPaths.DirectoryPath(value) : current ?? ui.Ask(label, fallback, WindowsPaths.DirectoryPath);
    var bin = Setting("bin-dir", "Install directory", installed?.BinDir, host.Instance.WindowsBin);
    var data = Setting("data", "Data directory", installed?.Data, env("ZTSQLD_DATA_ROOT") ?? host.Instance.WindowsData);
    var user = options.Get("service-user") is { } selected ? WindowsAccount.Name(selected) : installed?.User ??
        ui.Ask("Service account", host.Instance.WindowsAccount, WindowsAccount.Name);
    var unit = installed ?? new ServiceUnit(host.Instance, bin, data, user);
    if (!SamePath(bin, unit.BinDir) || !SamePath(data, unit.Data) || !user.Equals(unit.User, StringComparison.OrdinalIgnoreCase))
      throw new ArgumentException("Uninstall the existing service before changing paths or the service account.");
    WindowsPaths.Validate(unit);
    InstanceCatalog.CheckPaths(host, unit);
    if (!options.DryRun || installed == null)
      host.CheckPaths(unit);
    var copy = !File.Exists(unit.Executable);
    if (!copy && installed == null)
      throw new IOException($"{unit.Executable} already exists. Choose a separate service installation directory.");
    var reuse = InstallPlan.Reuse(unit, installed != null, options, ui);
    var grant = !(installed != null && options.DryRun) && Directory.Exists(data) && NeedsAccess(unit);
    if (grant)
    {
      if (!options.DryRun && installed != null && host.Active)
        throw new IOException("Stop the service before changing data directory permissions.");
      ui.Note($"Restrict {data} and _system to Administrators, SYSTEM and {unit.User}. Contents inherit these permissions.");
      if (!options.DryRun && !options.Switch("grant-data-access"))
      {
        if (!ui.Interactive)
          throw new ArgumentException("Review the existing data permissions and pass --grant-data-access to replace the directory ACLs.");
        if (!ui.Confirm("Change directory permissions?", yes: false))
          throw new OperationCanceledException();
      }
    }
    var plan = InstallPlan.Complete(host, unit, installed != null, options, ui, env, reuse);
    var servicePassword = WindowsAccount.Password(unit, installed != null, options, ui, env);
    var password = plan.Password(options, ui, env);
    if (installed != null)
      ui.Note("Keeping the current service settings. Use upgrade to replace the executable.");
    plan.Review(ui, installed != null);
    if (!Approved(ui, options.DryRun, installed == null ? "Install this service?" : "Apply these settings?"))
      return;

    ui.Section("Installing");
    using var change = InstanceCatalog.BeginInstall(host, plan, installed != null, ui);
    host.CheckPaths(unit);
    var copied = false;
    var registered = false;
    try
    {
      if (copy)
      {
        CopyBinary(host, unit);
        copied = true;
        ui.Done($"Installed {unit.Executable}");
      }
      if (installed == null)
      {
        // Register for manual start first so Windows can resolve the virtual service account.
        host.Register(unit, servicePassword);
        registered = true;
        ui.Done($"Registered {host.Instance.Id}");
      }
      host.PrepareData(unit, grant, plan, password);
      if (plan.Configuration != null)
        ui.Done($"Initialized main and created {plan.Admin}");
      if (copy)
        InstanceCatalog.WriteInfo(unit);
      if (plan.Start)
        ui.Step("Waiting for the server to report ready…", host.Start, "Server reported ready");
      if (plan.Enable)
      {
        host.Enable();
        ui.Done("Enabled automatic startup");
      }
    }
    catch
    {
      ui.Note($"Keeping any data at {unit.Data}. Check ztsqld logs {unit.Instance.Argument}.");
      if (registered)
      {
        if (plan.Start)
          host.Stop();
        host.Remove();
      }
      if (copied)
      {
        File.Delete(unit.InfoPath);
        File.Delete(unit.Executable);
      }
      throw;
    }
    ui.Finish(plan.Start ? "ZoneTree.Sql Server is running." : "Service installed.");
    plan.NextSteps(ui);
  }

  static bool NeedsAccess(ServiceUnit unit)
  {
    try
    {
      var service = WindowsAccount.Sid(unit.User);
      return !WindowsPaths.HasPrivateAccess(unit.Data, service) ||
          unit.Root.IsInitialized && !WindowsPaths.HasPrivateAccess(unit.Root.SystemDatabase, service);
    }
    catch (IdentityNotMappedException)
    {
      return true;
    }
  }

  static void CheckPurge(ServiceUnit unit)
  {
    if (!unit.Root.IsInitialized || !Directory.Exists(unit.Root.Databases) || NeedsAccess(unit))
      throw new IOException("Refusing to erase an unrecognized or unprotected data directory.");
  }

  public void Uninstall(ServiceUnit unit, bool preview, bool purge)
  {
    ui.Header("Service removal");
    ui.Row("Service", host.Instance.Id);
    ui.Row("Executable", unit.Executable);
    ui.Row("Data", $"{(purge ? "ERASE" : "Keep")} {unit.Data}");
    if (!preview)
      host.CheckPaths(unit);
    if (!preview && SamePath(unit.Executable, host.ProcessPath))
      throw new ArgumentException("Run uninstall from the .NET tool or a separate copy of ztsqld.exe.");
    if (purge && !preview)
    {
      CheckPurge(unit);
      ui.Note("Permanently erase all databases, users, configuration and backups in this directory.");
      ui.ConfirmPurge(unit.Data);
    }
    if (!Approved(ui, preview, "Remove this service?"))
      return;
    using var change = host.BeginChange();
    InstanceCatalog.CheckPaths(host, unit);
    if (host.Read(preview: false) != unit)
      throw new IOException("The service registration changed during removal.");
    host.CheckPaths(unit);
    ui.Step("Draining active sessions…", host.Stop, "Stopped the service");
    if (purge)
    {
      host.CheckPaths(unit);
      CheckPurge(unit);
      WindowsPaths.CheckTree(new DirectoryInfo(unit.Data));
      Directory.Delete(unit.Data, recursive: true);
      ui.Done($"Erased {unit.Data}");
    }
    host.Remove();
    File.Delete(unit.InfoPath);
    File.Delete(unit.Executable);
    ui.Finish("Service removed.");
    if (!purge)
      ui.Row("Data kept", unit.Data);
  }
}
