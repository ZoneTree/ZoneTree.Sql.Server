using System.Runtime.Versioning;
using static ZoneTree.Sql.Server.Daemon.ServiceInstaller;

namespace ZoneTree.Sql.Server.Daemon;

[SupportedOSPlatform("macos")]
sealed class MacOSInstaller(MacOSHost host, CliTerminal ui)
{
  public void Install(ServiceOptions options, ServiceUnit installed, Func<string, string> env)
  {
    string Setting(string flag, string label, string current, string fallback) =>
        options.Get(flag) is { } value ? LaunchDaemon.DirectoryPath(value) :
            current ?? ui.Ask(label, fallback, LaunchDaemon.DirectoryPath);
    var bin = Setting("bin-dir", "Install directory", installed?.BinDir, host.Job.DefaultBin);
    var data = Setting("data", "Data directory", installed?.Data, env("ZTSQLD_DATA_ROOT") ?? host.Job.DefaultData);
    var user = options.Get("service-user") ?? installed?.User ?? ui.Ask("Service account", LaunchDaemon.Account, value =>
    {
      MacOSAccount.Find(value);
      return value;
    });
    var unit = new ServiceUnit(host.Instance, bin, data, user);
    if (installed != null && unit != installed)
      throw new ArgumentException("Uninstall the existing service before changing paths or the service account.");
    host.CheckPaths(unit);
    InstanceCatalog.CheckPaths(host, unit);
    var copy = !File.Exists(unit.Executable);
    if (!copy && installed == null)
      throw new IOException($"A file already exists at {unit.Executable}. Choose a separate executable directory.");
    var reuse = InstallPlan.Reuse(unit, installed != null, options, ui);
    var logs = host.Job.LogDirectory;
    var archiveLogs = installed == null && Directory.Exists(logs) && MacOSFiles.StatOwner(logs) != MacOSAccount.Find(user);
    if (archiveLogs)
      ui.Note($"The previous logs belong to another account. Keep them in a separate directory beside {logs}.");
    MacOSData access = null;
    if (Directory.Exists(data) && !(installed != null && (options.DryRun || host.Active)))
    {
      access = MacOSData.Review(unit, MacOSAccount.Find(user));
      if (access.DataAccess)
        Consent("grant-data-access", $"Transfer the existing data under {data} except _system to {unit.User} with private permissions.");
      if (access.SystemAccess)
        Consent("take-system-ownership", $"Transfer {unit.Root.SystemDatabase} and its contents to {unit.User} with private permissions.");
    }
    void Consent(string flag, string message)
    {
      ui.Note(message);
      if (options.DryRun || options.Switch(flag))
        return;
      if (!ui.Interactive)
        throw new ArgumentException($"Review the ownership change and pass --{flag} to allow it.");
      if (!ui.Confirm("Allow this ownership change?", yes: false))
        throw new OperationCanceledException();
    }

    if (installed != null)
      ui.Note("Keeping the current service settings. Use upgrade to replace the executable.");
    var plan = InstallPlan.Complete(host, unit, installed != null, options, ui, env, reuse);
    var password = plan.Password(options, ui, env);
    plan.Review(ui, installed != null);
    if (!Approved(ui, options.DryRun, installed == null ? "Install this service?" : "Apply these startup settings?"))
      return;

    ui.Section("Installing");
    using var change = InstanceCatalog.BeginInstall(host, plan, installed != null, ui);
    host.CheckPaths(unit);
    if (copy && File.Exists(unit.Executable))
      throw new IOException($"The executable path changed during setup. Check {unit.Executable}.");
    var uid = MacOSAccount.Ensure(user);
    MacOSFiles.Secure(host.Job.Home, create: true);
    MacOSFiles.Secure(bin, create: true);
    if (archiveLogs)
    {
      // Retain the previous account's logs without granting the new account access to them.
      MacOSFiles.Secure(LaunchDaemon.LogRoot);
      var owner = MacOSFiles.StatOwner(logs);
      MacOSFiles.CheckPrivateDirectory(logs, owner);
      var archive = Path.Combine(LaunchDaemon.LogRoot, $".previous-{host.Instance.Name}-{Guid.NewGuid():N}");
      Directory.Move(logs, archive);
      ui.Done($"Kept previous logs at {archive}");
    }
    MacOSFiles.PrivateDirectory(logs, uid);
    PrepareLock(host.Job.Running, uid);
    PrepareLock(host.Job.Ready, uid);
    if (access != null && (access.DataAccess || access.SystemAccess))
    {
      if (host.Active)
        throw new IOException("Stop the service before changing ownership.");
      access.Apply(uid);
    }
    MacOSFiles.PrivateDirectory(data, uid);
    var copied = false;
    var registered = false;
    var enabled = false;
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
        ui.Step("Initializing the database…", () => MacOSCommand.AsService(user, plan.InitArguments(), password),
            $"Initialized main and created {plan.Admin}");
      }
      if (installed == null)
      {
        // A disable left by a registration removed by hand would otherwise block the new job.
        if (File.Exists(host.Job.Disabled))
          host.Enable();
        host.Register(unit, plan.Autostart);
        registered = true;
        ui.Done($"Registered {host.Job.Label}");
      }
      else if (plan.Autostart && !host.Automatic)
      {
        File.Move(host.Job.Manual, host.Job.Automatic);
        enabled = true;
        ui.Done("Enabled automatic startup");
      }
      if (copy)
        InstanceCatalog.WriteInfo(unit);
      if (plan.Start)
        ui.Step("Waiting for the server…", host.Start, "Server reported ready");
    }
    catch
    {
      ui.Note($"Keeping the service account and any data at {unit.Data}. Check ztsqld logs {unit.Instance.Argument}.");
      if (registered)
      {
        if (plan.Start)
          host.Stop();
        File.Delete(host.Registration);
      }
      if (enabled)
        File.Move(host.Job.Automatic, host.Job.Manual);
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

  static void PrepareLock(string path, uint uid)
  {
    if (!File.Exists(path))
    {
      using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
      MacOSFiles.MakePrivate(file.SafeFileHandle, uid, false);
      File.SetUnixFileMode(file.SafeFileHandle, (UnixFileMode)0x1a4);
    }
    using var fd = MacOSFiles.Open(path);
    var info = MacOSFiles.Stat(fd);
    if (!info.File || info.Owner != uid)
      throw new IOException($"Unexpected service state file at {path}.");
  }

  public void Uninstall(ServiceUnit unit, bool preview, bool purge)
  {
    ui.Header("Service removal");
    ui.Row("Registration", host.Registration);
    ui.Row("Executable", unit.Executable);
    ui.Row("Account", $"Keep {unit.User}");
    ui.Row("Data", $"{(purge ? "ERASE" : "Keep")} {unit.Data}");
    host.CheckPaths(unit);
    if (purge && !preview)
    {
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
    // Lift a disable, so a later installation under this name is not blocked by launchd.
    if (File.Exists(host.Job.Disabled))
      host.Enable();
    if (purge)
    {
      MacOSData.CheckPurge(unit);
      MacOSCommand.AsService(unit.User, ["/usr/bin/find", "-x", unit.Data, "-mindepth", "1", "-delete"]);
      Directory.Delete(unit.Data);
      ui.Done($"Erased {unit.Data}");
    }
    File.Delete(host.Registration);
    File.Delete(host.Job.Ready);
    File.Delete(host.Job.Running);
    File.Delete(unit.InfoPath);
    File.Delete(unit.Executable);
    ui.Finish("Service removed.");
    if (!purge)
      ui.Row("Data kept", unit.Data);
  }
}
