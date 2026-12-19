using System.Runtime.InteropServices;
using System.Text.Json;

namespace ZoneTree.Sql.Server.Daemon;

sealed partial class CliTerminal
{
  int Width => !Console.IsOutputRedirected && Console.WindowWidth > 0 ? Math.Min(Console.WindowWidth, 100) : 88;

  void Example(string command) => output.WriteLine($"     {Accent(command)}");

  void Text(string text, int indent = 5)
  {
    var width = Math.Max(24, Width - indent - 1);
    var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    var line = "";
    foreach (var word in words)
    {
      if (line.Length > 0 && line.Length + 1 + word.Length > width)
      {
        output.WriteLine(line);
        line = "";
        output.Write(new string(' ', indent));
      }
      line = line.Length == 0 ? word : line + " " + word;
    }
    output.WriteLine(line);
  }

  void Detail(string text)
  {
    output.Write("     ");
    Text(text);
  }

  void Item(string name, string description, int column = 22)
  {
    // On narrow terminals keep the flag intact and put its argument with the description.
    var space = name.IndexOf(' ');
    if (name.Length + 5 > Width && space > 0)
    {
      description = name[(space + 1)..] + " " + description;
      name = name[..space];
    }
    output.Write($"     {Accent(name)}");
    var minWidth = description.Contains(' ') ? Math.Min(description.Length, 29) : description.Length;
    if (name.Length + 2 > column || Width < column + 6 + minWidth)
    {
      output.Write("\n       ");
      Text(description, 7);
    }
    else
    {
      output.Write(new string(' ', column - name.Length));
      Text(description, column + 5);
    }
  }

  public void Welcome()
  {
    var exe = Cli.Executable;
    Title();
    if ((OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) && Cli.IsNative)
    {
      Section(OperatingSystem.IsWindows() ? "Windows service" : "macOS service");
      Example($"{exe} install --dry-run");
      Example($"{exe} status");
      Example($"{(OperatingSystem.IsMacOS() ? Cli.Elevated : exe)} logs --follow");
    }
    else if (OperatingSystem.IsLinux() && Cli.IsNative)
    {
      if (File.Exists(new LinuxHost(ServiceInstance.Default).UnitPath))
      {
        Section("Manage the service");
        Example($"{exe} status");
        Example($"{(OperatingSystem.IsMacOS() ? Cli.Elevated : exe)} logs --follow");
      }
      else
      {
        Section("Install as a service");
        Example($"{Cli.Elevated} install");
      }
    }
    if (Cli.IsNative)
      Example($"{exe} instances");
    Section("Run locally");
    if (!new DataRoot("./data").IsInitialized)
      Example($"{exe} init --data ./data --admin admin");
    Example($"{exe} run --data ./data");
    Blank();
    Command("All commands", $"{exe} --help");
    Blank();
  }

  public void VersionInfo(string server, string engine)
  {
    if (Console.IsOutputRedirected)
    {
      output.WriteLine($"ztsqld {Cli.Version} (ZoneTree.Sql.Server {server}, ZoneTree.Sql {engine})");
      return;
    }
    var build = Cli.IsNative ? "Native AOT" : RuntimeInformation.FrameworkDescription;
    Title($"ztsqld  {Muted("·")}  {RuntimeInformation.RuntimeIdentifier}  {Muted("·")}  {build}");
    Blank();
    Item("ZoneTree.Sql.Server", server);
    Item("ZoneTree.Sql", engine);
    Blank();
  }

  public int Help(string topic, ServiceInstance selected = null)
  {
    var exe = Cli.Executable;
    var windows = OperatingSystem.IsWindows();
    var mac = OperatingSystem.IsMacOS();
    var instance = selected ?? ServiceInstance.Default;
    var job = new LaunchDaemon(instance);
    var service = windows ? "Windows service" : mac ? "launchd service" : "systemd service";
    switch (topic)
    {
      case null or "help" or "--help" or "-h":
        Title($"{exe} {Accent("<command>")} {Muted("[options]")}");
        Section("Local server");
        Item("init", "Create a database and its first administrator.");
        Item("run", "Start the server in the foreground.");
        Section(windows ? "Windows service" : mac ? "macOS service" : "Linux service");
        Item("instances", "List installed instances, their status, listeners and paths.");
        Item("install", $"Set up a {service} with the wizard or flags.");
        Item("status", windows || mac ? "Show service state, startup and data paths." : "Show the service state and listening addresses.");
        Item("logs [--follow]", "Read recent log entries or follow them live.");
        Item("start, stop, restart", "Control the service.");
        Item("autostart on|off", "Start the service at boot, or only on start.");
        Item("disable, enable", "Block every start of the service, or allow it again.");
        Item("upgrade", "Install a new release and restart a running server.");
        Item("uninstall", "Remove the service and keep the data.");
        Detail("Use --name <name> on service commands to select an instance. The default name is default.");
        Section("Help and output");
        Item("-h, --help", "List commands or use <command> --help for details.");
        Item("--version", "Show daemon, server and engine versions.");
        Item("--no-color", "Disable colors. Also honors NO_COLOR.");
        Blank();
        Command("Setup", $"{exe} install --help");
        Command("Configuration", $"{exe} run --help");
        break;

      case "instances":
        Title("Installed instances");
        Example($"{exe} instances");
        Detail("List running and stopped installations. Each has its own process, executable, data and listeners.");
        break;

      case "init":
        Title("Initialize a data directory");
        Section("Usage");
        Example($"{exe} init --data <dir> --admin <name>");
        Blank();
        Detail("Creates main, the _system user database and ztsqld.json offline. Refuses an already initialized directory.");
        Section("Options");
        Item("--data <dir>", "Data directory. Defaults to ZTSQLD_DATA_ROOT.", 27);
        Item("--admin <name>", "First administrator. Use the hidden password prompt or set ZTSQLD_ADMIN_PASSWORD.", 27);
        ListenerHelp();
        Section("Example");
        Example($"{exe} init --data ./data --admin admin");
        Example($"{exe} run --data ./data");
        break;

      case "run":
        RunHelp();
        break;

      case "install":
        Title($"Install a {service}");
        Section("Interactive setup");
        if (windows)
          Detail("Open PowerShell as Administrator.");
        Example($"{Cli.Elevated} install");
        Example($"{Cli.Elevated} install --name analytics --listen 127.0.0.1:9664");
        Blank();
        Detail("At the service name prompt, press Enter for default or type a name. Pass --name to skip this prompt.");
        Detail("Omit --listen to select an available loopback port automatically.");
        Detail("Supply any settings you already know. The wizard asks for the rest and shows a plan before applying changes.");
        Section("Service");
        if (OperatingSystem.IsWindows())
        {
          Item("--bin-dir <dir>", $"Protected executable directory [{instance.WindowsBin}]", 27);
          Item("--data <dir>", $"Local data directory [{instance.WindowsData}]", 27);
          Item("--grant-data-access", "Replace the data and _system directory permissions to allow only the service, Administrators and SYSTEM.", 27);
          Item("--service-user <user>", $"Existing Windows account [{instance.WindowsAccount}]. A local or domain user needs Log on as a service.", 27);
          Item("--service-password-file <file>", "Windows account password for a new registration. Also accepts ZTSQLD_SERVICE_PASSWORD or a hidden prompt.", 27);
          Detail("Grant the selected Windows account read access to any TLS files.");
        }
        else if (mac)
        {
          Item("--bin-dir <dir>", $"Root-owned executable directory [{job.DefaultBin}]", 27);
          Item("--data <dir>", $"Private data directory [{job.DefaultData}]", 27);
          Item("--service-user <user>", $"Existing non-root macOS account [{LaunchDaemon.Account}].", 27);
          Item("--grant-data-access", "Transfer existing data except _system to the selected account with private permissions.", 27);
          Item("--take-system-ownership", "Transfer _system and its contents to the selected account with private permissions.", 27);
        }
        else
        {
          Item("--bin-dir <dir>", $"Executable directory [{instance.LinuxBin}]. Use a root-owned path without group or public write access.", 27);
          Item("--data <dir>", $"Absolute path [{instance.LinuxData}]. The wizard asks before changing directory access.", 27);
          Item("--service-user <user>", $"Linux service account [{ServiceUnit.LinuxUser}]. Instances may share a non-root account and its file permissions.", 27);
          Item("--grant-data-access", "Allow changing this directory's group to the service account's primary group and granting it rwx when needed. Keeps the owner, parents and contents unchanged.", 27);
          Item("--take-system-ownership", "Transfer an existing _system directory and its contents to the service account and make _system private (0700). Application databases are checked separately and left unchanged.", 27);
        }
        Item("--no-start", "Skip starting the service now.", 27);
        Item("--no-autostart", "Start only on demand, not at boot.", 27);
        Section("New data directory");
        Item("--admin <name>", "First database administrator [admin]", 27);
        Item("--admin-password-file <file>", "One line in a protected file. Takes precedence over ZTSQLD_ADMIN_PASSWORD.", 27);
        ListenerHelp(install: true);
        if (windows)
        {
          Detail("Omit administrator and listener options when reusing existing data. Choose a separate executable directory outside the data directory.");
          Section("Unattended setup");
          Example($@"{exe} install --non-interactive --admin-password-file C:\secrets\ztsqld.txt");
        }
        else if (mac)
        {
          Detail("Use root-owned parent directories. The account needs read access to TLS files.");
          Detail("Omit administrator and listener options when reusing an existing data directory.");
          Section("Unattended setup");
          Example($"{Cli.Elevated} install --non-interactive --admin-password-file /private/etc/ztsqld.password");
        }
        else
        {
          Detail("A new data directory uses mode 0750. The account needs access through parent directories, read and write access to the data, and readable TLS files.");
          Detail("To reuse existing data, omit administrator and listener options. For socket activation, use the manual systemd units.");
          Section("Unattended setup");
          Example($"{Cli.Elevated} install --non-interactive \\");
          Example("  --admin-password-file /run/secrets/ztsqld");
        }
        break;

      case "upgrade":
        Title($"Upgrade the {service}");
        Section("From the new release");
        Example($"{Cli.Elevated} upgrade");
        Blank();
        Detail("Drain a running server, replace its executable and wait for it to report ready. A stopped service stays stopped.");
        Detail("Back up the data first. If startup fails, rollback restores the previous executable only.");
        break;

      case "uninstall":
        Title($"Remove the {service}");
        Section("Keep your data");
        Example($"{Cli.Elevated} uninstall");
        Blank();
        Detail(windows ? "Remove the service registration and executable. Keep databases, configuration and backups."
            : "Stop the service and remove the registration and executable. Keep the service account, databases, configuration and backups.");
        Section("Erase the data directory");
        Example($"{Cli.Elevated} uninstall --purge");
        Blank();
        Note("Permanently deletes all data, including backups.");
        Detail(windows ? "Type the exact directory path to confirm. Purge refuses links, junctions and mounted directories."
            : "Type the exact directory path to confirm. Purge refuses mount points, directories containing mounts, and data the service account cannot delete.");
        break;

      case "start" or "stop" or "restart" or "status" or "logs":
        Title(ServicePlatform);
        Section("Usage");
        Example($"{(topic == "status" || topic == "logs" && !mac ? exe : Cli.Elevated)} {topic}");
        Blank();
        Detail(topic switch
        {
          "start" => "Start the server and wait for it to report ready.",
          "stop" => "Drain active sessions, checkpoint databases and stop the server.",
          "restart" => "Stop the server gracefully, then start with the current configuration.",
          "status" => "Show the service state, startup setting and process details. Returns zero when running.",
          _ => windows ? "Show the last 50 ztsqld entries in the Windows Application log." :
              mac ? $"Show the last 50 entries in {job.LogFile}." : "Show the last 50 journal entries for the selected systemd unit."
        });
        if (topic == "logs")
        {
          Section("Follow live");
          Example($"{(OperatingSystem.IsMacOS() ? Cli.Elevated : exe)} logs --follow");
          Detail("Press Ctrl+C to stop following.");
        }
        break;

      case "autostart":
        Title(ServicePlatform);
        Section("Usage");
        Example($"{Cli.Elevated} autostart on");
        Example($"{Cli.Elevated} autostart off");
        Blank();
        Detail("Start the server at boot, or only on start. A running server keeps running. For a disabled service, the setting applies once it is enabled.");
        break;

      case "disable" or "enable":
        Title(ServicePlatform);
        Section("Usage");
        Example($"{Cli.Elevated} {topic}");
        Blank();
        Detail(topic == "disable"
            ? "Block every start until enable: at boot, by start or restart, and after a crash. A running server drains and stops as with stop. Data and settings stay."
            : "Allow the service to start again, with the autostart setting it had. Enable starts nothing; run start next.");
        break;

      case "version" or "--version":
        Title("Version information");
        Blank();
        Example($"{exe} --version");
        Detail("Show the daemon, server and engine versions.");
        break;

      default:
        return Failure(null, $"Unknown command '{topic}'.", 2);
    }
    if (topic is "install" or "upgrade" or "uninstall" or "status" or "logs" or "start" or "stop" or "restart"
        or "autostart" or "disable" or "enable")
    {
      Section("Instance");
      Item("--name <name>", "Select a service [default]. Names are case-insensitive. Use letters A-Z, digits, dots, underscores or hyphens. Start with a letter or digit.");
      Example($"{(topic == "status" || topic == "logs" && !mac ? exe : Cli.Elevated)} {topic}{(topic == "autostart" ? " on" : "")} --name analytics");
    }
    if (topic is "install" or "upgrade" or "uninstall")
    {
      Section("Options");
      Item("--dry-run", "Preview without changes or passwords.");
      Item("--non-interactive", "Use supplied options and defaults without prompts. Required to apply changes with redirected input or output.");
      Item("--no-color", "Disable colors.");
    }
    Blank();
    return 0;
  }

  void ListenerHelp(bool install = false)
  {
    Item("--listen <endpoint>", install
        ? "Repeat for multiple addresses. Omit for a free loopback port starting at 9663. Supply only unix:/absolute/path for a socket without TCP."
        : "Repeat for multiple addresses. Defaults to loopback TCP on port 9663 and a Unix socket.", 27);
    Item("--tls-certificate <pem>", "Server certificate for TCP. Required outside loopback.", 27);
    Item("--tls-key <pem>", "Private key for the server certificate.", 27);
  }

  void RunHelp()
  {
    Title("Run a foreground server");
    Section("Usage");
    Example($"{Cli.Executable} run --data ./data");
    Example($"{Cli.Executable} run --config " + (OperatingSystem.IsWindows() ? @".\data\ztsqld.json" :
        OperatingSystem.IsMacOS() ? "./data/ztsqld.json" : "/etc/ztsqld.json"));
    Blank();
    Detail("With a configuration, run is optional. The server opens databases/<name> directories and <name>.ztdb files for users in _system.");
    Detail("Set --config or ZTSQLD_CONFIG, or use ztsqld.json in the data directory or current directory. Flags override environment variables, which override the file.");
    Section("Connections");
    Item("--config <file>", "Configuration file [ZTSQLD_CONFIG]", 27);
    Option("data <dir>", "dataRoot", "Initialized data directory.");
    Option("listen <endpoint>", "listen", $"Repeat for host:port or unix:/path [{DaemonConfig.DefaultListen}]. Separate environment values with commas.");
    Option("unix-peer-logins", "unixPeerLogins", "On Linux and macOS, use the OS user name for passwordless Unix socket login. By default sockets require a password.");
    Section("TLS");
    Option("tls-certificate <pem>", "tls.certificate", "Server certificate for TCP.");
    Option("tls-key <pem>", "tls.key", "Private key for the PEM certificate.");
    Option("tls-pfx <file>", "tls.pfx", "PKCS#12 certificate and key instead of PEM files.");
    Option("tls-password <password>", "tls.password", "PFX password. Prefer the environment variable.");
    Option("tls-client-certificates", "tls.clientCertificates", "none (default), verify-ca or verify-full.");
    Option("tls-client-ca <pem>", "tls.clientCa", "Required signing authorities for both verification modes.");
    Option("allow-plaintext-network-access", "allowPlaintextNetworkAccess", "Allow non-loopback TCP without TLS.");
    Blank();
    Detail("Both modes verify the client certificate against the trusted CA. Only verify-full allows certificate-only login. It also checks the user name against the certificate's DNS names, falling back to the common name if none are present.");
    Section("Limits and monitoring");
    Option("max-connections <n>", "maxConnections", $"Connection limit [{DaemonConfig.DefaultMaxConnections}]", 34);
    Option("max-active-sessions-per-connection <n>", "maxActiveSessionsPerConnection", $"Active session limit per connection [{DaemonConfig.DefaultMaxActiveSessionsPerConnection}]", 34);
    Option("max-query-memory-limit <size>", "maxQueryMemoryLimit", "Bytes or a size such as 64MiB [unlimited]", 34);
    Option("max-degree-of-parallelism <n>", "maxDegreeOfParallelism", "Query parallelism [unlimited]", 34);
    Option("drain-timeout <seconds>", "drainTimeoutSeconds", $"Graceful shutdown timeout [{DaemonConfig.DefaultDrainTimeoutSeconds:0}]", 34);
    Option("slow-statement-ms <ms>", "slowStatementMs", "Log slow SQL including literal values [off]", 34);
    Section("Storage");
    Detail("Set defaults in storage and overrides in databases.<name>. Settings apply when a database opens. Omitted values keep the engine defaults.");
    Detail("For environment variables, uppercase the flag name, replace hyphens with underscores and prefix ZTSQLD_.");
    Example("ZTSQLD_STORAGE_ROW_CACHE_SIZE=65536");
    StorageOptions(typeof(StorageModel), "storage");
    Section("Single-file storage");
    Example("ZTSQLD_STORAGE_SINGLE_FILE_JOURNAL_SIZE=4MiB");
    StorageOptions(typeof(SingleFileModel), "storage.singleFile");
    Section("ZoneTree disk segments");
    Detail("ZoneTree's DiskSegmentOptions, under ZoneTree's names: ZoneTree's documentation describes them. Times are hh:mm:ss.");
    Example("ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_KEY_CACHE_SIZE=4096");
    StorageOptions(typeof(DiskSegmentOptionsModel), "storage.diskSegmentOptions");
    Section("ZoneTree maintainer");
    Detail("ZoneTree's maintainer settings, under ZoneTree's names: merges, cache cleanup and periodic compaction.");
    Example("ZTSQLD_STORAGE_MAINTAINER_OPTIONS_PERIODIC_COMPACTION_INTERVAL=00:30:00");
    StorageOptions(typeof(MaintainerOptionsModel), "storage.maintainerOptions");
    Section("Service and shutdown");
    if (OperatingSystem.IsWindows())
      Detail("A Windows service reports ready once listening. Stopping the service drains active sessions.");
    else if (OperatingSystem.IsMacOS())
      Detail("Under launchd, start waits for SQL readiness. A service stop sends SIGTERM to drain sessions.");
    else
      Detail("Under systemd, NOTIFY_SOCKET receives readiness and LISTEN_FDS supplies sockets in place of listen.");
    var signals = OperatingSystem.IsWindows() ? "Ctrl+C" : "Ctrl+C, SIGTERM";
    Detail($"{signals} or an administrator's drain stops new sessions. Running work gets the drain timeout to finish. The server rolls back unfinished transactions, checkpoints and closes databases, then exits with code 0.");
  }

  void Option(string option, string json, string description, int column = 27)
  {
    Item("--" + option, description, column);
    var variable = DaemonConfig.VariableFor(option.Split(' ')[0]);
    var separator = json.Length + variable.Length + 12 <= Width ? "  ·  " : "\n       ";
    output.WriteLine($"       {Muted(json + separator + variable)}");
  }

  void StorageOptions(Type model, string section)
  {
    Blank();
    var prefix = JsonNamingPolicy.KebabCaseLower.ConvertName(section.Replace('.', '-')) + "-";
    foreach (var property in ConfigJson.Default.GetTypeInfo(model).Properties)
    {
      // Nested settings have sections of their own.
      if (property.PropertyType == typeof(SingleFileModel) || property.PropertyType == typeof(DiskSegmentOptionsModel)
          || property.PropertyType == typeof(MaintainerOptionsModel))
        continue;
      var flag = prefix + JsonNamingPolicy.KebabCaseLower.ConvertName(property.Name);
      Item($"--{flag} <{ValueOf(flag, property)}>", section + "." + property.Name, 46);
    }
  }

  /// <summary>What a flag takes: its words, else what its type takes.</summary>
  static string ValueOf(string flag, System.Text.Json.Serialization.Metadata.JsonPropertyInfo property) => flag switch
  {
    "storage-synchronous" => "off|normal|full",
    "storage-write-concurrency" => "optimistic|serialized",
    "storage-disk-segment-options-mode" => string.Join('|', Enum.GetNames<ZoneTree.Options.DiskSegmentMode>()),
    "storage-disk-segment-options-compression-method" => string.Join('|', Enum.GetNames<ZoneTree.Options.CompressionMethod>()),
    _ when property.CustomConverter is ByteSize => "size",
    _ when property.PropertyType == typeof(bool?) => "true|false",
    _ when property.PropertyType == typeof(TimeSpan?) => "hh:mm:ss",
    _ when property.PropertyType == typeof(int?) || property.PropertyType == typeof(long?) => "n",
    _ when property.Name.EndsWith("Ms", StringComparison.Ordinal) => "ms",
    _ when property.Name.EndsWith("Seconds", StringComparison.Ordinal) => "seconds",
    _ => "number",
  };
}
