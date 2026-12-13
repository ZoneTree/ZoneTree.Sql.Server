using System.Runtime.Versioning;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Apply an approved plan. Files installed as root are staged in their destination directory.</summary>
[SupportedOSPlatform("linux")]
sealed class ServiceInstaller(LinuxHost host, CliTerminal ui)
{
  const UnixFileMode Readable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
  const UnixFileMode Executable = Readable | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

  bool Approved(bool preview, string prompt)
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
    if (!Approved(options.DryRun, installed ? "Apply these startup settings?" : "Install this service?"))
      return;

    ui.Section("Installing");
    host.PrepareData(plan, account, ui);
    var copied = false;
    var registered = false;
    try
    {
      if (copy)
      {
        Directory.CreateDirectory(unit.BinDir);
        var stage = StageBinary(unit);
        try
        {
          File.Move(stage, unit.Executable);
        }
        finally
        {
          File.Delete(stage);
        }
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
        host.Systemctl("daemon-reload");
        ui.Done($"Registered {ServiceUnit.Name}");
      }
      if (plan.Start)
        ui.Step("Waiting for the server to report ready…", host.Start, "Server reported ready");
      if (plan.Enable)
      {
        host.Systemctl("enable", ServiceUnit.Name);
        ui.Done("Enabled automatic startup");
      }
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
    {
      ui.Note($"Keeping the service account and any data at {unit.Data}. Check journalctl -u ztsqld -n 50.");
      if (registered)
      {
        if (plan.Start)
          host.Systemctl("stop", ServiceUnit.Name);
        File.Delete(host.UnitPath);
        host.Systemctl("daemon-reload");
      }
      if (copied)
        File.Delete(unit.Executable);
      throw;
    }
    ui.Finish(plan.Start ? "ZoneTree.Sql Server is running." : "Service installed.");
    plan.NextSteps(ui);
  }

  public void Upgrade(ServiceUnit unit, bool preview)
  {
    ui.Header("Service upgrade");
    ui.Section("Replace the executable");
    ui.Row("Target", unit.Executable);
    ui.Row("Data", $"Keep {unit.Data}");
    ui.Row("Service", "Drain and restart if running");
    if (!preview)
    {
      host.CheckPaths(unit);
      if (!File.Exists(unit.Executable))
        throw new IOException($"Missing {unit.Executable}. Run install to repair it.");
      if (unit.Executable == host.ProcessPath)
        throw new ArgumentException("Run sudo ./ztsqld upgrade from the extracted new release.");
    }
    if (!Approved(preview, "Upgrade this service?"))
      return;
    var active = host.Active;
    var backup = Temporary(unit.Executable);
    var temp = StageBinary(unit);
    try
    {
      if (active)
        ui.Step("Draining active sessions…", () => host.Systemctl("stop", ServiceUnit.Name), "Drained and stopped the server");
      try
      {
        File.Replace(temp, unit.Executable, backup);
        ui.Done("Replaced the executable");
        if (active)
          ui.Step("Waiting for the new server…", host.Start, "Server reported ready");
      }
      catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
      {
        if (File.Exists(backup))
        {
          ui.Note($"Restoring the previous executable from {backup}.");
          if (active)
            host.Systemctl("stop", ServiceUnit.Name);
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
    if (!Approved(preview, "Remove this service?"))
      return;
    if (purge)
    {
      // The confirmation prompts may have been open while the filesystem changed.
      unit.CheckDataPath();
      DataDirectory.CheckPurgeMounts(unit.Data);
      host.CheckPurgeAccess(unit);
    }
    ui.Step("Draining active sessions…", () => host.Systemctl("disable", "--now", ServiceUnit.Name), "Stopped and disabled the service");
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
    host.Systemctl("daemon-reload");
    File.Delete(unit.Executable);
    ui.Finish("Service removed.");
    if (!purge)
      ui.Row("Data kept", unit.Data);
  }

  static string Temporary(string path) => $"{path}.{Guid.NewGuid():N}.tmp";

  string StageBinary(ServiceUnit unit)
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
      File.SetUnixFileMode(temp, Executable);
      return temp;
    }
    catch
    {
      File.Delete(temp);
      throw;
    }
  }
}
