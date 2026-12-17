using System.Runtime.Versioning;
using static ZoneTree.Sql.Server.Daemon.ServiceInstaller;

namespace ZoneTree.Sql.Server.Daemon;

[SupportedOSPlatform("linux")]
sealed class LinuxInstaller(LinuxHost host, CliTerminal ui)
{
  const UnixFileMode Readable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

  public void Install(InstallPlan plan, bool installed, ServiceOptions options, Func<string, string> env)
  {
    var unit = plan.Unit;
    host.CheckVisibility(unit.BinDir);
    if (plan.Configuration?.Tls is { } tls)
    {
      host.CheckVisibility(tls.Certificate);
      host.CheckVisibility(tls.Key);
    }
    var copy = !File.Exists(unit.Executable);
    if (!copy && !installed && unit.Executable != host.ProcessPath)
      throw new IOException($"{unit.Executable} already exists. Run that executable to install it as a service.");
    ServiceAccount account = null;
    if (!options.DryRun)
    {
      host.CheckPaths(unit);
      account = host.Account(unit);
      if (plan.Access == null && account != null && Directory.Exists(unit.Data))
        host.CheckDataAccess(unit);
    }
    var password = plan.Password(options, ui, env);
    if (installed)
      ui.Note("Keeping the current service settings. Use upgrade to replace the executable.");
    plan.Review(ui, installed);
    if (!Approved(ui, options.DryRun, installed ? "Apply these startup settings?" : "Install this service?"))
      return;

    ui.Section("Installing");
    using var change = InstanceCatalog.BeginInstall(host, plan, installed, ui);
    host.CheckPaths(unit);
    host.PrepareData(plan, account, ui);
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
      if (plan.Configuration != null)
      {
        ui.Step("Initializing the database…", () => host.AsUser(unit, plan.InitArguments(), password),
            $"Initialized main and created {plan.Admin}");
      }
      if (!installed)
      {
        var temp = Temporary(host.UnitPath);
        try
        {
          File.WriteAllText(temp, unit.Render());
          File.SetUnixFileMode(temp, Readable);
          File.Move(temp, host.UnitPath);
          registered = true;
        }
        finally
        {
          File.Delete(temp);
        }
        // A disable of a unit removed by hand would otherwise block the new one.
        host.RemoveBlock();
        host.Systemctl("daemon-reload");
        ui.Done($"Registered {unit.Instance.UnitName}");
      }
      if (copy || !installed)
        InstanceCatalog.WriteInfo(unit);
      if (plan.Start)
        ui.Step("Waiting for the server to report ready…", host.Start, "Server reported ready");
      if (plan.Autostart)
      {
        host.SetAutostart(true);
        ui.Done("Turned on automatic startup");
      }
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
    {
      ui.Note($"Keeping the service account and any data at {unit.Data}. Check journalctl -u {unit.Instance.UnitName} -n 50.");
      if (registered)
      {
        if (plan.Start)
          host.Systemctl("stop", unit.Instance.UnitName);
        File.Delete(host.UnitPath);
        host.Systemctl("daemon-reload");
      }
      if (copied || registered)
        File.Delete(unit.InfoPath);
      if (copied)
        File.Delete(unit.Executable);
      throw;
    }
    ui.Finish(plan.Start ? "ZoneTree.Sql Server is running." : "Service installed.");
    plan.NextSteps(ui);
  }

  public void Uninstall(ServiceUnit unit, bool preview, bool purge)
  {
    ui.Header("Service removal");
    ui.Section("Review removal");
    ui.Row("Unit", host.UnitPath);
    ui.Row("Executable", unit.Executable);
    ui.Row("Account", $"Keep {unit.User}");
    ui.Row("Data", $"{(purge ? "ERASE" : "Keep")} {unit.Data}");
    if (purge)
      DataDirectory.CheckPurgeMounts(unit.Data);
    if (!preview)
    {
      host.CheckPaths(unit);
      if (purge)
      {
        if (host.Account(unit) == null || !unit.Root.IsInitialized || !Directory.Exists(unit.Root.Databases))
          throw new IOException("Refusing to erase an unrecognized data directory.");
        host.CheckPurgeAccess(unit);
        ui.Note("Permanently erase all databases, users, configuration and backups in this directory.");
        ui.ConfirmPurge(unit.Data);
      }
    }
    if (!Approved(ui, preview, "Remove this service?"))
      return;
    using var change = host.BeginChange();
    if (host.Read(preview: false) != unit)
      throw new IOException("The service registration changed during removal.");
    host.CheckPaths(unit);
    InstanceCatalog.CheckPaths(host, unit);
    if (purge)
    {
      // The confirmation prompts may have been open while the filesystem changed.
      unit.CheckDataPath();
      DataDirectory.CheckPurgeMounts(unit.Data);
      host.CheckPurgeAccess(unit);
    }
    ui.Step("Draining active sessions…", () => host.Systemctl("disable", "--now", unit.Instance.UnitName), "Stopped and disabled the service");
    if (purge)
    {
      // Only the service account traverses data. Never follow links or cross filesystem boundaries as root.
      DataDirectory.CheckPurgeMounts(unit.Data);
      host.AsUser(unit, ["/usr/bin/find", unit.Data, "-xdev", "-depth", "-mindepth", "1", "-delete"]);
      using var parent = DataDirectory.OpenParent(unit.Data, create: false);
      Directory.Delete(Path.Combine(DataDirectory.PathOf(parent), Path.GetFileName(unit.Data)));
      ui.Done($"Erased {unit.Data}");
    }
    File.Delete(host.UnitPath);
    host.RemoveBlock();
    host.Systemctl("daemon-reload");
    File.Delete(unit.InfoPath);
    File.Delete(unit.Executable);
    ui.Finish("Service removed.");
    if (!purge)
      ui.Row("Data kept", unit.Data);
  }
}
