using System.ComponentModel;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Service commands keep their own flags. A redirected invocation never implicitly confirms changes.</summary>
static class ServiceCommand
{
  public static int Run(string command, string[] args, Func<string, string> environment, IServiceHost host = null,
      CliTerminal terminal = null, bool noColor = false)
  {
    try
    {
      var options = new ServiceOptions(command, args);
      terminal ??= CliTerminal.ConsoleTerminal(options.Batch, noColor || options.Switch("no-color"), environment);
      if (options.Switch("help"))
        return terminal.Help(command);
      host ??= OperatingSystem.IsLinux() ? new LinuxHost() :
          OperatingSystem.IsWindows() ? new WindowsHost() :
          OperatingSystem.IsMacOS() ? new MacOSHost() :
          throw new IOException("Service management requires Linux with systemd, macOS or Windows. Use ztsqld init and run on this platform.");
      if (command is "start" or "stop" or "restart" or "logs" or "status")
        return host.Manage(command, options.Switch("follow"), terminal);

      if (command is "install" or "upgrade" && !options.DryRun && host.Source == null)
        return terminal.NeedsNativeBuild(command);
      if (!options.DryRun && !host.IsAdministrator)
        return terminal.NeedsAdministrator(command, args, options.Switch("purge"));
      if (!terminal.Interactive && !options.Batch && !options.DryRun)
        throw new ArgumentException("Run in a terminal or use --non-interactive to apply changes without prompting.");
      if (options.Switch("purge") && !terminal.Interactive && !options.DryRun)
        throw new ArgumentException("--purge requires an interactive terminal to confirm the data directory.");
      var installed = host.Read(options.DryRun);
      if (command == "install")
        host.Install(options, installed, terminal, environment);
      else if (installed == null)
        return terminal.Failure(command, "No installer-managed ztsqld service was found.", example: $"{Cli.Elevate}{Cli.Executable} install");
      else if (command == "upgrade")
        ServiceInstaller.Upgrade(host, terminal, installed, options.DryRun);
      else
        host.Uninstall(installed, options.DryRun, options.Switch("purge"), terminal);
      return 0;
    }
    catch (OperationCanceledException)
    {
      terminal.Note("Cancelled. No changes were made.");
      return 1;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or DaemonConfigException or ZoneTreeSqlException or Win32Exception
        or InvalidOperationException or System.Security.SecurityException or System.Diagnostics.Eventing.Reader.EventLogException
        or System.Security.Principal.IdentityNotMappedException or System.ServiceProcess.TimeoutException)
    {
      terminal ??= CliTerminal.ConsoleTerminal(false, noColor, environment);
      return terminal.Failure(command, e.Message, e is ArgumentException or DaemonConfigException ? 2 : 1);
    }
  }
}

sealed class ServiceOptions
{
  readonly Dictionary<string, List<string>> flags;

  public ServiceOptions(string command, string[] args)
  {
    List<(string Flag, bool IsSwitch, bool IsList)> known = [("no-color", true, false)];
    if (command is "install" or "uninstall" or "upgrade")
      known.AddRange([("dry-run", true, false), ("non-interactive", true, false)]);
    if (command == "install")
      known.AddRange([("bin-dir", false, false), ("data", false, false), ("grant-data-access", true, false),
          ("admin", false, false), ("admin-password-file", false, false), ("listen", false, true),
          ("tls-certificate", false, false), ("tls-key", false, false), ("no-start", true, false), ("no-enable", true, false)]);
    if (command == "install" && !OperatingSystem.IsWindows())
      known.Add(("take-system-ownership", true, false));
    if (command == "install" && OperatingSystem.IsLinux())
      known.Add(("service-user", false, false));
    if (command == "uninstall")
      known.Add(("purge", true, false));
    if (command == "logs")
      known.Add(("follow", true, false));
    if (!Cli.TryParseFlags(args, known, out flags, out var error, allowFlagValues: false))
      throw new ArgumentException(error);
    foreach (var (flag, isSwitch, _) in known)
    {
      if (isSwitch && Get(flag) is { } value && !bool.TryParse(value, out _))
        throw new ArgumentException($"--{flag} takes true or false.");
    }
  }

  public string Get(string flag) => flags.GetValueOrDefault(flag)?.Last();
  public List<string> Listen => flags.GetValueOrDefault("listen");
  public bool Switch(string flag) => bool.TryParse(Get(flag), out var value) && value;
  public bool Batch => Switch("non-interactive");
  public bool DryRun => Switch("dry-run");
}
