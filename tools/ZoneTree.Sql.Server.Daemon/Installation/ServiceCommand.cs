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
      // autostart takes on or off, before or after its flags; --name is the one flag with a separate value.
      bool? autostart = null;
      if (command == "autostart")
      {
        var at = -1;
        for (var i = 0; i < args.Length && at < 0; ++i)
        {
          if (args[i] == "--name")
            ++i;
          else if (!args[i].StartsWith('-'))
            at = i;
        }
        if (at >= 0)
        {
          autostart = args[at] switch
          {
            "on" => true,
            "off" => false,
            var other => throw new ArgumentException($"'{other}' is not on or off.")
          };
          args = [.. args[..at], .. args[(at + 1)..]];
        }
      }
      var options = new ServiceOptions(command, args);
      terminal ??= CliTerminal.ConsoleTerminal(options.Batch, noColor || options.Switch("no-color"), environment);
      if (options.Switch("help"))
        return terminal.Help(command, options.Instance);

      var instance = options.Instance;
      if (command == "install")
      {
        terminal.Header(options.DryRun ? "Installation preview" : "Service installation");
        // Ask nothing an installation cannot use: it needs the native executable and root, whatever the name.
        // Run through sudo, the elevated command asks for the name itself.
        if (!options.DryRun && (host ?? HostFor(instance)) is var probe)
        {
          if (probe.Source == null)
            return terminal.NeedsNativeBuild(command, instance);
          if (!probe.IsAdministrator)
            return terminal.NeedsAdministrator(command, args, false);
        }
        if (terminal.Interactive && !options.Batch && options.Get("name") == null)
        {
          instance = terminal.Ask("Service name", ServiceInstance.Default.Name, name => new ServiceInstance(name));
          args = [.. args, "--name", instance.Name];
        }
      }

      host ??= HostFor(instance);
      if (command == "instances")
        return InstanceCatalog.List(host, terminal);
      if (host.Instance != instance)
        throw new ArgumentException("The selected service does not match --name.");
      if (command is "start" or "restart" && host.Read(preview: true) != null && host.Startup == ServiceStartup.Disabled)
        return terminal.Failure(command, $"Instance {instance.Name} is disabled. Enable it, then start it.",
            example: $"{Cli.Elevated} enable {instance.Argument}");
      if (command is "start" or "stop" or "restart" or "logs" or "status")
        return host.Manage(command, options.Switch("follow"), terminal);
      if (command == "autostart" && autostart == null)
        throw new ArgumentException($"Supply on or off: {Cli.Executable} autostart on {instance.Argument}");
      if (command is "enable" or "disable" or "autostart")
        return ChangeStartup(command, autostart ?? false, host, terminal, autostart == null ? args : [autostart.Value ? "on" : "off", .. args]);

      if (command is "install" or "upgrade" && !options.DryRun && host.Source == null)
        return terminal.NeedsNativeBuild(command, instance);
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
        return terminal.Failure(command, $"Instance {host.Instance.Name} is not installed.", example: $"{Cli.Elevated} install {host.Instance.Argument}");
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

  /// <summary>
  /// version's note of each installed instance older than this tool. Discovery reads registrations without privileges;
  /// an instance it cannot read is left for instances and status to explain.
  /// </summary>
  public static void NoteOlderInstances(CliTerminal ui, IServiceHost host = null)
  {
    List<IServiceHost> services;
    try
    {
      services = [.. (host ?? HostFor(ServiceInstance.Default)).Discover().OrderBy(h => h.Instance.Name, StringComparer.Ordinal)];
    }
    catch (Exception e) when (Unreadable(e))
    {
      return;
    }
    var noted = false;
    foreach (var service in services)
    {
      try
      {
        if (service.Read(preview: true, discovery: true) is { } unit && InstanceCatalog.NoteOlder(ui, unit))
          noted = true;
      }
      catch (Exception e) when (Unreadable(e))
      {
      }
    }
    if (noted)
      ui.Blank();
  }

  static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
      or Win32Exception or System.Security.SecurityException;

  static IServiceHost HostFor(ServiceInstance instance) =>
      OperatingSystem.IsLinux() ? new LinuxHost(instance) :
      OperatingSystem.IsWindows() ? new WindowsHost(instance) :
      OperatingSystem.IsMacOS() ? new MacOSHost(instance) :
      throw new IOException("Service management requires Linux with systemd, macOS or Windows. Use ztsqld init and run on this platform.");

  /// <summary>
  /// enable, disable and autostart: the boot setting and whether the server may start at all. Each repeats safely and
  /// prompts for nothing; disable drains a running server as stop does.
  /// </summary>
  static int ChangeStartup(string command, bool on, IServiceHost host, CliTerminal ui, string[] args)
  {
    var instance = host.Instance;
    if (!host.IsAdministrator)
      return ui.NeedsAdministrator(command, args, false);
    using var change = host.BeginChange();
    if (host.Read(preview: false) == null)
      return ui.Failure(command, $"Instance {instance.Name} is not installed.",
          example: $"{Cli.Elevated} install {instance.Argument}");
    var before = host.Startup;
    ui.Title($"{instance.Name}");
    switch (command)
    {
      case "disable" when before == ServiceStartup.Disabled:
        ui.Finish("Already disabled.");
        return 0;
      case "disable":
        ui.Step(host.Active ? "Draining active sessions…" : "Disabling the service…", host.Disable,
            "Disabled the service. Nothing starts it until enable");
        ui.Finish("Service disabled.");
        ui.Command("Enable", $"{Cli.Elevated} enable {instance.Argument}");
        return 0;
      case "enable" when before != ServiceStartup.Disabled:
        ui.Finish($"Already enabled. Startup is {before.ToString().ToLowerInvariant()}.");
        return 0;
      case "enable":
        host.Enable();
        ui.Done($"Enabled the service. Startup is {host.Startup.ToString().ToLowerInvariant()}");
        ui.Finish("Service enabled.");
        if (!host.Active)
          ui.Command("Start", $"{Cli.Elevated} start {instance.Argument}");
        return 0;
      default:
        host.SetAutostart(on);
        ui.Done(before == ServiceStartup.Disabled
            ? $"The service will {(on ? "start at boot" : "start only on demand")} once enabled"
            : on ? "The service starts at boot" : "The service starts only on demand");
        ui.Finish($"Autostart {(on ? "on" : "off")}.");
        return 0;
    }
  }
}

sealed class ServiceOptions
{
  readonly Dictionary<string, List<string>> flags;

  public ServiceOptions(string command, string[] args)
  {
    List<(string Flag, bool IsSwitch, bool IsList)> known = [("no-color", true, false)];
    if (command != "instances")
      known.Add(("name", false, false));
    if (command is "install" or "uninstall" or "upgrade")
      known.AddRange([("dry-run", true, false), ("non-interactive", true, false)]);
    if (command == "install")
      known.AddRange([("bin-dir", false, false), ("data", false, false), ("grant-data-access", true, false),
          ("admin", false, false), ("admin-password-file", false, false), ("listen", false, true),
          ("tls-certificate", false, false), ("tls-key", false, false), ("no-start", true, false), ("no-autostart", true, false)]);
    if (command == "install" && !OperatingSystem.IsWindows())
      known.Add(("take-system-ownership", true, false));
    if (command == "install")
      known.Add(("service-user", false, false));
    if (command == "install" && OperatingSystem.IsWindows())
      known.Add(("service-password-file", false, false));
    if (command == "uninstall")
      known.Add(("purge", true, false));
    if (command == "logs")
      known.Add(("follow", true, false));
    if (args.Count(a => a == "--name" || a.StartsWith("--name=", StringComparison.Ordinal)) > 1)
      throw new ArgumentException("Supply --name only once.");
    if (!Cli.TryParseFlags(args, known, out flags, out var error, allowFlagValues: false))
      throw new ArgumentException(error);
    Instance = Get("name") is { } name ? new ServiceInstance(name) : ServiceInstance.Default;
    foreach (var (flag, isSwitch, _) in known)
    {
      if (isSwitch && Get(flag) is { } value && !bool.TryParse(value, out _))
        throw new ArgumentException($"--{flag} takes true or false.");
    }
  }

  public ServiceInstance Instance { get; }
  public string Get(string flag) => flags.GetValueOrDefault(flag)?.Last();
  public List<string> Listen => flags.GetValueOrDefault("listen");
  public bool Switch(string flag) => bool.TryParse(Get(flag), out var value) && value;
  public bool Batch => Switch("non-interactive");
  public bool DryRun => Switch("dry-run");
}
