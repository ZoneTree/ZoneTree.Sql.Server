using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Linux operations used by the installer. No shell expansion, inherited server settings or secrets in argv.</summary>
[SupportedOSPlatform("linux")]
class LinuxHost(ServiceInstance instance) : IServiceHost
{
  public ServiceInstance Instance { get; } = instance;
  public virtual IEnumerable<IServiceHost> Discover()
  {
    var directory = Path.GetDirectoryName(UnitPath);
    if (!Directory.Exists(directory))
      return [];
    var names = Directory.EnumerateFiles(directory, ServiceInstance.Prefix + "*.service").Select(Path.GetFileName);
    return InstanceCatalog.Names(names, ServiceInstance.Prefix, ".service").Select(name => new LinuxHost(name));
  }

  public virtual IDisposable BeginChange()
  {
    CheckProtectedPath("/run/ztsqld-installer.lock");
    return new FileStream("/run/ztsqld-installer.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
  }

  public (string State, string Pid) Describe()
  {
    var values = Properties();
    var state = values.GetValueOrDefault("ActiveState", "unknown");
    return (state switch { "active" => "Running", "inactive" => "Stopped", _ => state },
        values.GetValueOrDefault("MainPID") is { Length: > 0 } pid && pid != "0" ? pid : "-");
  }

  public virtual string UnitPath => "/etc/systemd/system/" + Instance.UnitName;

  /// <summary>
  /// The drop-in of ztsqld disable. systemctl mask cannot hide a unit file in /etc/systemd/system, so its condition
  /// makes systemd skip every start while the file exists. The unit stays enabled or not, which keeps the boot
  /// setting for enable.
  /// </summary>
  public string DisabledPath => UnitPath + ".d/ztsqld-disabled.conf";
  public virtual string Source => Cli.IsNative ? "/proc/self/exe" : null;
  public virtual string ProcessPath => Environment.ProcessPath;

  public bool IsAdministrator => Run("id", ["-u"]) == "0";

  protected virtual (int Code, string Output, string Error) Execute(string tool, string[] args, string input = null, bool stream = false)
  {
    var path = tool is "useradd" or "runuser" ? "/usr/sbin/" : "/usr/bin/";
    var start = new ProcessStartInfo(path + tool)
    {
      UseShellExecute = false,
      RedirectStandardInput = true,
      RedirectStandardOutput = !stream,
      RedirectStandardError = !stream,
      WorkingDirectory = "/"
    };
    start.Environment.Clear();
    start.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
    start.Environment["LANG"] = "C.UTF-8";
    foreach (var arg in args)
      start.ArgumentList.Add(arg);
    using var process = Process.Start(start);
    var stdout = stream ? null : process.StandardOutput.ReadToEndAsync();
    var stderr = stream ? null : process.StandardError.ReadToEndAsync();
    using (var stdin = process.StandardInput)
    {
      if (input != null)
        stdin.WriteLine(input);
    }
    process.WaitForExit();
    return (process.ExitCode, stdout?.GetAwaiter().GetResult().Trim(), stderr?.GetAwaiter().GetResult().Trim());
  }

  string Run(string tool, string[] args, string input = null)
  {
    var (code, output, error) = Execute(tool, args, input);
    if (code != 0)
      throw new IOException($"{tool} failed ({code}). {(string.IsNullOrEmpty(error) ? output : error)}");
    return output;
  }

  public ServiceUnit Read(bool preview, bool discovery = false)
  {
    if (!preview)
      Preflight();
    return ServiceUnit.Read(Instance, UnitPath, discovery: discovery);
  }

  public void Install(ServiceOptions options, ServiceUnit installed, CliTerminal ui, Func<string, string> environment)
  {
    var plan = InstallPlan.Create(options, installed, ui, environment, this);
    new LinuxInstaller(this, ui).Install(plan, installed != null, options, environment);
  }

  public void Uninstall(ServiceUnit unit, bool preview, bool purge, CliTerminal ui) =>
      new LinuxInstaller(this, ui).Uninstall(unit, preview, purge);

  void Preflight()
  {
    CheckProtectedPath(Path.GetDirectoryName(UnitPath));
    if (File.Exists(UnitPath))
      CheckProtectedPath(UnitPath);
    var properties = Properties();
    if (properties.GetValueOrDefault("LoadState") != "not-found" &&
        (properties.GetValueOrDefault("FragmentPath") != UnitPath || !File.Exists(UnitPath)))
      throw new IOException($"Another {Instance.UnitName} is loaded. Check systemctl status {Instance.UnitName} before installing.");
    var socket = Properties(Instance.Id + ".socket");
    if (socket.GetValueOrDefault("ActiveState") == "active" || socket.GetValueOrDefault("UnitFileState") is "enabled" or "enabled-runtime")
      throw new IOException($"Disable and stop {Instance.Id}.socket before managing the service.");
  }

  /// <summary>Trust only paths whose existing ancestors cannot be replaced by an unprivileged user.</summary>
  public virtual void CheckProtectedPath(string path)
  {
    var current = "/";
    foreach (var component in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
    {
      current = Path.Combine(current, component);
      if (new FileInfo(current).LinkTarget != null)
        throw new IOException($"Refusing to follow the symlink {current}.");
      if (!Path.Exists(current))
        break;
      if (Owner(current) != "0" || (File.GetUnixFileMode(current) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
        throw new IOException($"Use a root-owned path without group or public write access. Check {current}.");
    }
  }

  string Owner(string path) => Run("stat", ["-c", "%u", "--", path]);

  public virtual void CheckVisibility(string path)
  {
    foreach (var hidden in new[] { "/home", "/root", "/tmp", "/var/tmp", "/run", "/dev", "/sys", "/proc" })
    {
      if (path == hidden || path.StartsWith(hidden + "/", StringComparison.Ordinal))
        throw new ArgumentException($"Choose a persistent path visible to the service outside {hidden}.");
    }
  }

  public void CheckPaths(ServiceUnit unit)
  {
    CheckProtectedPath(unit.Executable);
    unit.CheckDataPath();
    if (File.Exists(unit.BinDir) || Directory.Exists(unit.Executable))
      throw new IOException($"Cannot install an executable at {unit.Executable}.");
  }

  /// <summary>Returns the service identity, or null if a dedicated account would be created.</summary>
  public ServiceAccount Account(ServiceUnit unit)
  {
    var (code, entry, error) = Execute("getent", ["passwd", unit.User]);
    if (code == 2)
      return null;
    var fields = entry.Split(':');
    if (code != 0 || fields.Length != 7 || fields[0] != unit.User || !uint.TryParse(fields[2], out var uid) || uid == 0 ||
        !uint.TryParse(fields[3], out var gid) || gid == 0)
      throw new IOException($"Cannot use {unit.User}. Choose an unprivileged service account. {error}");
    return new ServiceAccount(uid, gid);
  }

  DirectoryPermissions Permissions(SafeFileHandle directory)
  {
    var fields = Run("stat", ["-c", "%d:%i:%u:%g:%U:%G", "--", DataDirectory.PathOf(directory) + "/."]).Split(':');
    if (fields.Length != 6 || !uint.TryParse(fields[2], out var uid) || !uint.TryParse(fields[3], out var gid))
      throw new IOException("Cannot determine data directory ownership.");
    return new DirectoryPermissions(fields[0], fields[1], uid, gid, fields[4], fields[5], File.GetUnixFileMode(directory));
  }

  public DataAccessChange PlanDataAccess(ServiceUnit unit, bool preview)
  {
    if (!Directory.Exists(unit.Data))
      return null;
    var account = Account(unit);
    var canProbe = account != null && (!preview || IsAdministrator);
    if (canProbe)
    {
      if (HasDirectoryAccess(unit))
        return null;
      CheckAccess(unit, "-x", Path.GetDirectoryName(unit.Data), "traverse");
    }

    using var directory = DataDirectory.OpenExisting(unit.Data);
    var current = Permissions(directory);
    if (!canProbe && current.Allows(account))
      return null;
    if (current.OwnerId == account?.UserId)
      throw new IOException($"{unit.User} owns {unit.Data}. Grant the owner rwx and retry. Group permissions cannot override owner permissions.");
    DataDirectory.CheckGroupPermissions(directory, unit.Data);
    if (current.GroupId == account?.GroupId && current.Mode == current.WithGroupAccess)
      throw new IOException($"{unit.User} already has group rwx on {unit.Data}. Check the filesystem and parent directory access.");
    var group = account == null ? unit.User : GroupName(account.GroupId);
    return new DataAccessChange(current, account, group);
  }

  string GroupName(uint gid)
  {
    var (code, entry, _) = Execute("getent", ["group", gid.ToString()]);
    return code == 0 ? entry.Split(':')[0] : gid.ToString();
  }

  public SystemAccessChange PlanSystemAccess(ServiceUnit unit, bool preview)
  {
    var path = unit.Root.SystemDatabase;
    if (new DirectoryInfo(path).LinkTarget != null)
      throw new IOException($"Refusing to use a symlink for {path}.");
    if (!Directory.Exists(path))
    {
      if (preview)
        return null;
      throw new IOException($"Cannot find the existing system database at {path}.");
    }

    var account = Account(unit);
    if (account != null && Owner(path) == account.UserId.ToString() && File.GetUnixFileMode(path) == SystemDatabase.OwnerOnly)
    {
      // An unprivileged preview cannot inspect another user's private database.
      if ((preview && !IsAdministrator) || Run("find", [path, "-xdev", "!", "-uid", account.UserId.ToString(), "-print", "-quit"]).Length == 0)
        return null;
    }
    if (!preview && Active)
      throw new IOException("Stop the service before transferring the system database.");
    using var tree = SystemDatabaseTree.Open(path);
    return new SystemAccessChange(Permissions(tree.Root), account, account == null ? unit.User : GroupName(account.GroupId),
        tree.Snapshot());
  }

  public void PrepareData(InstallPlan plan, ServiceAccount account, CliTerminal ui)
  {
    var unit = plan.Unit;
    if (Account(unit) != account)
      throw new IOException($"The account {unit.User} changed during setup. Review the installation again.");
    if (account == null)
    {
      Run("useradd", ["--system", "--user-group", "--no-create-home", "--home-dir", "/nonexistent", "--shell", "/usr/sbin/nologin", unit.User]);
      ui.Done($"Created the {unit.User} account");
      account = Account(unit) ?? throw new IOException($"Cannot find the new account {unit.User}.");
    }
    if (plan.Configuration?.Tls is { } tls)
    {
      foreach (var path in new[] { tls.Certificate, tls.Key })
      {
        CheckAccess(unit, "-r", path, "read");
      }
    }
    unit.CheckDataPath();
    if (!Directory.Exists(unit.Data) && plan.Access == null && plan.Configuration != null)
    {
      var parent = Directory.GetParent(unit.Data);
      while (!parent.Exists)
        parent = parent.Parent;
      CheckAccess(unit, "-x", parent.FullName, "traverse");
      CreateDataDirectory(unit, account.GroupId.ToString());
      ui.Done($"Created {unit.Data} for {unit.User}");
    }
    if (plan.Access != null)
      GrantDataAccess(unit, account, plan.Access, ui);
    else
      CheckDataAccess(unit);
    if (plan.Configuration == null)
      PrepareSystemDatabase(unit, account, plan.SystemAccess, ui);
  }

  void PrepareSystemDatabase(ServiceUnit unit, ServiceAccount account, SystemAccessChange change, CliTerminal ui)
  {
    var path = unit.Root.SystemDatabase;
    if (change == null)
    {
      if (new DirectoryInfo(path).LinkTarget != null || Owner(path) != account.UserId.ToString() ||
          File.GetUnixFileMode(path) != SystemDatabase.OwnerOnly)
        throw new IOException($"Access to {path} changed during setup. Review the installation again.");
      CheckDatabaseAccess(unit, path);
      return;
    }

    using var tree = SystemDatabaseTree.Open(path);
    if (Active || Permissions(tree.Root) != change.Before || Account(unit) != account ||
        (change.Account != null ? change.Account != account : GroupName(account.GroupId) != change.Group) ||
        !tree.Snapshot().SequenceEqual(change.Entries))
      throw new IOException("The service, account or system database changed during setup. Review the installation again.");
    tree.Transfer(account, () =>
    {
      CheckDatabaseAccess(unit, path);
      // The data directory can be shared. Confirm the service will open the directory we secured.
      using var current = DataDirectory.OpenExisting(path);
      var after = Permissions(current);
      if (after.Device != change.Before.Device || after.Inode != change.Before.Inode ||
          after.OwnerId != account.UserId || after.GroupId != account.GroupId || after.Mode != SystemDatabase.OwnerOnly)
        throw new IOException($"Cannot verify ownership and private access to {path}. Review the installation again.");
    });
    ui.Done($"Secured _system and its contents for {unit.User}");
  }

  void GrantDataAccess(ServiceUnit unit, ServiceAccount account, DataAccessChange change, CliTerminal ui)
  {
    CheckAccess(unit, "-x", Path.GetDirectoryName(unit.Data), "traverse");
    using var directory = DataDirectory.OpenExisting(unit.Data);
    var before = change.Before;
    if (Permissions(directory) != before || Account(unit) != account ||
        (change.Account != null ? change.Account != account : GroupName(account.GroupId) != change.Group))
      throw new IOException("The data directory or service account changed during setup. Review the installation again.");
    if (HasDirectoryAccess(unit))
    {
      CheckDataAccess(unit);
      return;
    }
    DataDirectory.CheckGroupPermissions(directory, unit.Data);
    var changeGroup = before.GroupId != account.GroupId;
    if (changeGroup)
      DataDirectory.SetGroup(directory, account.GroupId);
    try
    {
      if (File.GetUnixFileMode(directory) != before.WithGroupAccess)
        File.SetUnixFileMode(directory, before.WithGroupAccess);
      CheckDataAccess(unit);
    }
    catch
    {
      if (changeGroup)
        DataDirectory.SetGroup(directory, before.GroupId);
      File.SetUnixFileMode(directory, before.Mode);
      throw;
    }
    ui.Done($"Granted {change.Group} rwx on {unit.Data}");
  }

  protected virtual void CreateDataDirectory(ServiceUnit unit, string group)
  {
    // The parent can be writable by other users. Only give install -d a child of a private,
    // pinned directory, and expose that child at the requested name only if the name is still free.
    using var parent = DataDirectory.OpenParent(unit.Data, create: true);
    var staging = $".ztsqld-{Guid.NewGuid():N}";
    var temporary = Path.Combine(DataDirectory.PathOf(parent), staging);
    Directory.CreateDirectory(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    try
    {
      using var handle = DataDirectory.Open(temporary);
      var pinned = DataDirectory.PathOf(handle);
      if (Owner(pinned + "/.") != "0" || (File.GetUnixFileMode(pinned) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
        throw new IOException($"Could not prepare a private directory for {unit.Data}.");
      var child = Path.Combine(pinned, "data");
      try
      {
        Run("install", ["-d", "-m", "0750", "-o", unit.User, "-g", group, "--", child]);
        DataDirectory.MoveNew(child, Path.Combine(DataDirectory.PathOf(parent), Path.GetFileName(unit.Data)));
      }
      finally
      {
        if (Directory.Exists(child))
          Directory.Delete(child);
      }
    }
    finally
    {
      Directory.Delete(temporary);
    }
  }

  public void CheckDataAccess(ServiceUnit unit)
  {
    CheckDirectoryAccess(unit, unit.Data);
    if (File.Exists(unit.Root.ConfigFile))
      CheckAccess(unit, "-r", unit.Root.ConfigFile, "read");
    if (unit.Root.IsInitialized)
    {
      if (Directory.Exists(unit.Root.Temp))
        CheckDirectoryAccess(unit, unit.Root.Temp);
      if (Directory.Exists(unit.Root.Databases))
        CheckDirectoryAccess(unit, unit.Root.Databases);
      foreach (var database in unit.Root.Scan())
        CheckDatabaseAccess(unit, database.Path);
    }
  }

  void CheckDirectoryAccess(ServiceUnit unit, string path)
  {
    CheckAccess(unit, "-x", path, "traverse");
    CheckAccess(unit, "-r", path, "read");
    CheckAccess(unit, "-w", path, "write to");
  }

  void CheckDatabaseAccess(ServiceUnit unit, string path)
  {
    // Check effective permissions (including ACLs) without opening the database or writing a probe file.
    var (code, denied, error) = Execute("runuser", ["-u", unit.User, "--", "/usr/bin/find", path,
        "(", "!", "-readable", "-o", "!", "-writable", "-o", "-type", "d", "!", "-executable", ")", "-print", "-quit"]);
    if (code != 0 || denied.Length > 0)
      throw new IOException($"{unit.User} needs read and write access to database files and rwx on directories. Check {(denied.Length > 0 ? denied : path)}. {error}".TrimEnd());
  }

  /// <summary>
  /// A purge deletes as the service account, which needs to list and change every directory: checked before
  /// anything stops, so a purge that could not finish never starts.
  /// </summary>
  public void CheckPurgeAccess(ServiceUnit unit)
  {
    var (code, denied, error) = Execute("runuser", ["-u", unit.User, "--", "/usr/bin/find", unit.Data, "-xdev", "-type", "d",
        "(", "!", "-readable", "-o", "!", "-writable", "-o", "!", "-executable", ")", "-print", "-quit"]);
    if (code != 0 || denied.Length > 0)
      throw new IOException($"{unit.User} cannot delete everything in {unit.Data}. Give it rwx on {(denied.Length > 0 ? denied : unit.Data)}, or uninstall without --purge. {error}".TrimEnd());
  }

  bool HasDirectoryAccess(ServiceUnit unit) =>
      HasAccess(unit, "-x", unit.Data) && HasAccess(unit, "-r", unit.Data) && HasAccess(unit, "-w", unit.Data);

  bool HasAccess(ServiceUnit unit, string mode, string path) =>
      Execute("runuser", ["-u", unit.User, "--", "/usr/bin/test", mode, path]).Code == 0;

  void CheckAccess(ServiceUnit unit, string mode, string path, string action)
  {
    if (!HasAccess(unit, mode, path))
      throw new IOException($"The service account {unit.User} cannot {action} {path}. Check directory permissions or ACLs, including search access on the parent directories.");
  }

  public void AsUser(ServiceUnit unit, string[] args, string input = null) =>
      Run("runuser", ["-u", unit.User, "--", .. args], input);

  public void Systemctl(params string[] args) => Run("systemctl", args);

  Dictionary<string, string> Properties(string name = null)
  {
    name ??= Instance.UnitName;
    var (code, output, error) = Execute("systemctl", ["show", name, "--no-pager",
        "--property=LoadState,FragmentPath,ActiveState,UnitFileState,MainPID,ActiveEnterTimestamp,StatusText"]);
    var values = output.Split('\n').Select(line => line.Split('=', 2)).Where(pair => pair.Length == 2)
        .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
    if (!values.ContainsKey("LoadState") || (code != 0 && values["LoadState"] != "not-found"))
      throw new IOException($"Cannot query {name}. Is systemd running? {error}");
    return values;
  }

  public bool Active => Properties().GetValueOrDefault("ActiveState") == "active";

  public ServiceStartup Startup => File.Exists(DisabledPath) ? ServiceStartup.Disabled :
      Properties().GetValueOrDefault("UnitFileState") is "enabled" or "enabled-runtime" ? ServiceStartup.Automatic : ServiceStartup.Manual;

  public void SetAutostart(bool on) => Systemctl(on ? "enable" : "disable", Instance.UnitName);

  public void Disable()
  {
    var directory = Path.GetDirectoryName(DisabledPath);
    CheckProtectedPath(Path.GetDirectoryName(directory));
    Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    CheckProtectedPath(directory);
    var temp = ServiceInstaller.Temporary(DisabledPath);
    try
    {
      File.WriteAllText(temp, $"# Written by ztsqld disable: no start until ztsqld enable removes this file.\n[Unit]\nConditionPathExists=!{DisabledPath}\n");
      File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
      File.Move(temp, DisabledPath, overwrite: true);
    }
    finally
    {
      File.Delete(temp);
    }
    // Blocked before it stops, so nothing restarts it in between.
    Systemctl("daemon-reload");
    if (Active)
      Stop();
  }

  public void Enable()
  {
    RemoveBlock();
    Systemctl("daemon-reload");
  }

  /// <summary>Deletes the drop-in of ztsqld disable, and its directory when nothing else is in it. The caller reloads systemd.</summary>
  public void RemoveBlock()
  {
    var directory = Path.GetDirectoryName(DisabledPath);
    if (!Directory.Exists(directory))
      return;
    CheckProtectedPath(directory);
    File.Delete(DisabledPath);
    if (!Directory.EnumerateFileSystemEntries(directory).Any())
      Directory.Delete(directory);
  }

  public void Stop() => Systemctl("stop", Instance.UnitName);

  public void Start()
  {
    // Type=notify makes the synchronous start job wait for the daemon's READY=1.
    Systemctl("start", Instance.UnitName);
    if (!Active)
      throw new IOException($"The service did not stay active. Check journalctl -u {Instance.UnitName} -n 50.");
  }

  public int Manage(string command, bool follow, CliTerminal ui)
  {
    if (command == "logs")
    {
      if (ui.Interactive)
        ui.Title(follow ? "Service log  ·  Ctrl+C stops following" : "Service log  ·  Last 50 entries");
      return Execute("journalctl", follow ? ["-u", Instance.UnitName, "--no-pager", "--follow"]
          : ["-u", Instance.UnitName, "--no-pager", "-n", "50"], stream: true).Code;
    }
    if (command != "status")
    {
      if (Read(preview: true) == null)
        return ui.Failure(command, $"Instance {Instance.Name} is not installed.");
      try
      {
        Systemctl(command, Instance.UnitName);
      }
      catch (IOException e) when (e.Message.Contains("Access denied", StringComparison.OrdinalIgnoreCase) ||
          e.Message.Contains("authentication required", StringComparison.OrdinalIgnoreCase))
      {
        return ui.NeedsAdministrator(command, ["--name", Instance.Name], false);
      }
      ui.Title($"Linux / systemd  ·  {Instance.Name}");
      ui.Finish(command switch { "start" => "Service started.", "stop" => "Service stopped.", _ => "Service restarted." });
      return 0;
    }
    var values = Properties();
    if (values["LoadState"] == "not-found")
      return ui.Failure("status", $"Instance {Instance.Name} is not installed.", example: $"{Cli.Elevated} install {Instance.Argument}");
    var state = values.GetValueOrDefault("ActiveState", "unknown");
    ui.Title($"Service status  ·  Linux / systemd  ·  {Instance.Name}");
    ui.Row("Instance", Instance.Name);
    ui.Blank();
    ui.State(state);
    ui.Row("Startup", Startup.ToString());
    if (state == "active")
    {
      ui.Row("PID", values.GetValueOrDefault("MainPID"));
      ui.Row("Running since", values.GetValueOrDefault("ActiveEnterTimestamp"));
      if (values.GetValueOrDefault("StatusText") is { Length: > 0 } status)
        ui.Row("Status", status);
    }
    var unit = values.GetValueOrDefault("FragmentPath") == UnitPath ? ServiceUnit.Read(Instance, UnitPath, requireManaged: false) : null;
    if (unit != null)
    {
      ui.Row("Account", unit.User);
      ui.Row("Data", unit.Data);
      ui.Row("Config", unit.Root.ConfigFile);
      ui.Row("Version", InstanceCatalog.InstalledVersion(unit) ?? "unknown");
    }
    ui.Blank();
    if (unit != null && InstanceCatalog.NoteOlder(ui, unit))
      ui.Blank();
    ui.Command("Logs", $"{Cli.Executable} logs {Instance.Argument} --follow");
    ui.Blank();
    return state == "active" ? 0 : 1;
  }
}
