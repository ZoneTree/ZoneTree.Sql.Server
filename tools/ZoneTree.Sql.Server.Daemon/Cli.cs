using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Without a command, run the configured server or welcome a first-time terminal user.</summary>
static class Cli
{
  public static string Version { get; } = VersionOf(typeof(Cli).Assembly);

  // PublishAot also disables dynamic code in a normal build, whose launcher still needs ztsqld.dll.
  public static bool IsNative
  {
    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty Location identifies the standalone executable.")]
    get => !RuntimeFeature.IsDynamicCodeSupported && typeof(Cli).Assembly.Location.Length == 0;
  }

  // Use the same executable for copyable examples. A PATH invocation may be from any working directory.
  public static string Executable { get; } = Invocation();

  public static string Elevate => OperatingSystem.IsWindows() ? "" : "sudo ";

  // sudo replaces PATH with its secure_path, which holds system directories only. A name found through a per-user
  // directory, such as ~/.dotnet/tools, needs its full path.
  static readonly string[] SudoPath = ["/usr/local/sbin", "/usr/local/bin", "/usr/sbin", "/usr/bin", "/sbin", "/bin", "/snap/bin"];

  /// <summary>
  /// This executable for a command that needs administrator rights: on Linux and macOS, sudo and the executable as
  /// sudo finds it.
  /// </summary>
  public static string Elevated { get; } = OperatingSystem.IsWindows() ? Executable : "sudo " +
      SudoInvocation(Executable, Environment.ProcessPath, File.Exists);

  public static string SudoInvocation(string executable, string processPath, Func<string, bool> exists)
  {
    if (executable != "ztsqld" || processPath == null)
      return executable;
    // A .NET tool runs from its store. Its command is the link beside the store, which tool updates keep.
    var store = processPath.IndexOf("/.store/zonetree.sql.server.daemon/", StringComparison.OrdinalIgnoreCase);
    var file = store > 0 && exists(processPath[..store] + "/ztsqld") ? processPath[..store] + "/ztsqld" : processPath;
    if (Path.GetFileName(file) != "ztsqld")
      return executable;
    return SudoPath.Contains(Path.GetDirectoryName(file)) ? executable : Quote(file);
  }

  /// <summary>Whether a command that needs root can offer to run this executable again through sudo.</summary>
  public static bool CanRunWithSudo => !OperatingSystem.IsWindows() && IsNative && Environment.ProcessPath != null &&
      File.Exists("/usr/bin/sudo");

  /// <summary>
  /// Runs this executable again with the same arguments through sudo, on this terminal: sudo asks for the password,
  /// then the command and its prompts continue as root. Returns its exit code.
  /// </summary>
  public static int RunWithSudo(string[] args)
  {
    var start = new ProcessStartInfo("/usr/bin/sudo") { UseShellExecute = false };
    start.ArgumentList.Add("--");
    start.ArgumentList.Add(Environment.ProcessPath);
    foreach (var arg in args)
      start.ArgumentList.Add(arg);
    // Ctrl+C reaches both processes. The elevated one handles it; this one waits for it to end.
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => context.Cancel = true);
    using var quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, context => context.Cancel = true);
    using var process = Process.Start(start);
    process.WaitForExit();
    return process.ExitCode;
  }

  static string Invocation()
  {
    var file = Environment.ProcessPath;
    // A native .NET tool may be a symlink into a version-specific package directory.
    var separator = Path.DirectorySeparatorChar;
    if (file?.Contains($"{separator}.store{separator}zonetree.sql.server.daemon{separator}", StringComparison.OrdinalIgnoreCase) == true)
      return "ztsqld";
    if (OperatingSystem.IsWindows())
    {
      if (file == null || !Path.GetFileName(file).Equals("ztsqld.exe", StringComparison.OrdinalIgnoreCase))
        return "ztsqld";
      if (file.Equals(Path.GetFullPath("ztsqld.exe"), StringComparison.OrdinalIgnoreCase))
        return @".\ztsqld.exe";
      if (Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
          .Contains(Path.GetDirectoryName(file), StringComparer.OrdinalIgnoreCase) == true)
        return "ztsqld";
      return "& " + Quote(file);
    }
    if (file == null || Path.GetFileName(file) != "ztsqld")
      return "ztsqld";
    if (file == Path.GetFullPath("ztsqld"))
      return "./ztsqld";
    if (Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator).Contains(Path.GetDirectoryName(file)) == true)
      return "ztsqld";
    var relative = Path.GetRelativePath(Environment.CurrentDirectory, file);
    return Quote(relative.StartsWith("../", StringComparison.Ordinal) ? file : "./" + relative);
  }

  public static string Quote(string value) =>
      value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || "-_./:@=".Contains(c))
          ? value : OperatingSystem.IsWindows() ? "'" + value.Replace("'", "''") + "'" : "'" + value.Replace("'", "'\\''") + "'";

  /// <summary>The command of the arguments: their first word, or <c>run</c>.</summary>
  public static string CommandOf(string[] args)
  {
    var first = args.FirstOrDefault(arg => arg != "--no-color");
    return first != null && (!first.StartsWith('-') || first is "--version" or "--help" or "-h") ? first : "run";
  }

  /// <summary>Runs a command; returns the exit code: 0 done, 1 failed, 2 a usage or configuration error.</summary>
  /// <param name="args">The arguments.</param>
  /// <param name="environment">Reads an environment variable.</param>
  /// <param name="stop">Stops <c>run</c>, which drains first.</param>
  /// <param name="started">Called once <c>run</c> serves, for tests.</param>
  public static async Task<int> RunAsync(string[] args, Func<string, string> environment, CancellationToken stop, Action<ZoneTreeSqlServer> started = null)
  {
    var noColor = args is ["--no-color", ..];
    if (noColor)
      args = args.SkipWhile(arg => arg == "--no-color").ToArray();
    var command = CommandOf(args);
    var rest = args.Length > 0 && args[0] == command ? args[1..] : args;
    if (command is "init" or "run")
    {
      IEnumerable<(string Flag, bool IsSwitch, bool IsList)> options = command == "init"
          ? [("data", false, false), ("admin", false, false), ("listen", false, true),
              ("tls-certificate", false, false), ("tls-key", false, false)]
          : DaemonConfig.Flags;
      var parsed = TryParseFlags(rest, options.Append(("no-color", true, false)), out var flags, out var error);
      var terminal = CliTerminal.ConsoleTerminal(false, noColor || flags.ContainsKey("no-color"), environment);
      if (!parsed)
        return terminal.Failure(command, error, 2);
      if (flags.ContainsKey("help"))
        return terminal.Help(command);
      if (command == "init")
        return Init(flags, environment, terminal);
      if (args.Length == 0 && terminal.Interactive && !File.Exists("ztsqld.json") && !DaemonConfig.Variables.Any(v => environment(v) != null))
      {
        terminal.Welcome();
        return 0;
      }
      return await RunCommandAsync(flags, environment, stop, started, terminal).ConfigureAwait(false);
    }

    noColor |= rest.Contains("--no-color");
    var ui = CliTerminal.ConsoleTerminal(false, noColor, environment);
    switch (command)
    {
      case "--version":
      case "version":
        if (rest.Any(arg => arg is "-h" or "--help"))
          return ui.Help("version");
        ui.VersionInfo(VersionOf(typeof(ZoneTreeSqlServer).Assembly), VersionOf(typeof(ZoneTreeSqlDatabase).Assembly));
        // Updating the tool leaves installed instances as they were: point out those it would upgrade.
        if (ui.Interactive)
          ServiceCommand.NoteOlderInstances(ui);
        return 0;
      case "--help":
      case "-h":
      case "help":
        return ui.Help(rest.FirstOrDefault(arg => arg != "--no-color"));
      case "instances" or "install" or "uninstall" or "upgrade" or "start" or "stop" or "restart" or "status" or "logs"
          or "enable" or "disable" or "autostart":
        return ServiceCommand.Run(command, rest, environment, noColor: noColor);
      default:
        return ui.Failure(null, $"Unknown command '{command}'.", 2);
    }
  }

  static async Task<int> RunCommandAsync(Dictionary<string, List<string>> flags, Func<string, string> environment, CancellationToken stop,
      Action<ZoneTreeSqlServer> started, CliTerminal ui)
  {
    DaemonConfig config;
    try
    {
      config = DaemonConfig.Load(flags, environment);
    }
    catch (DaemonConfigException e)
    {
      if (ui.Interactive)
        return e.Errors is [DaemonConfig.MissingDataRoot]
            ? ui.Failure("run", "Set --data, ZTSQLD_DATA_ROOT or dataRoot in ztsqld.json.", 2,
                $"{Executable} run --data ./data")
            : ui.Failure("run", e.Message, 2);
      foreach (var problem in e.Errors)
        Log.Error($"configuration: {problem}");
      return 2;
    }
    if (ui.Interactive)
      Log.Terminal = ui;
    return await Daemon.RunAsync(config, environment, stop, started).ConfigureAwait(false);
  }

  /// <summary>
  /// <c>init --data &lt;root&gt; --admin &lt;name&gt;</c>: creates the data root, its <c>_system</c> database with the
  /// administrator, a database named <c>main</c>, and a sample ztsqld.json. The password comes from
  /// ZTSQLD_ADMIN_PASSWORD, or the terminal. A session opens on a database, and <c>main</c> is the one an administrator
  /// first connects to, to make the others with SQL; it is an ordinary database, which DROP DATABASE drops.
  /// </summary>
  static int Init(Dictionary<string, List<string>> flags, Func<string, string> environment, CliTerminal ui)
  {
    var data = flags.TryGetValue("data", out var d) ? d[^1] : environment("ZTSQLD_DATA_ROOT");
    var admin = flags.TryGetValue("admin", out var a) ? a[^1] : null;
    if (string.IsNullOrWhiteSpace(data) || string.IsNullOrWhiteSpace(admin))
      return ui.Failure("init", "Supply --data or ZTSQLD_DATA_ROOT and an administrator with --admin.",
          2, $"{Executable} init --data ./data --admin admin");
    var root = new DataRoot(data);
    if (root.IsInitialized)
      return ui.Failure("init", $"{root.Path} is already initialized.", example: $"{Executable} run --data {Quote(data)}");
    string sample;
    try
    {
      sample = DaemonConfig.Sample(root.Path, flags.GetValueOrDefault("listen"),
          flags.GetValueOrDefault("tls-certificate")?.Last(), flags.GetValueOrDefault("tls-key")?.Last());
    }
    catch (DaemonConfigException e)
    {
      return ui.Failure("init", e.Message, 2);
    }
    if (ui.Interactive)
    {
      ui.Title("Initialize a data directory");
      ui.Blank();
      ui.Row("Data", root.Path);
      ui.Row("Administrator", admin);
    }
    var password = environment("ZTSQLD_ADMIN_PASSWORD");
    if (password == null)
    {
      if (ui.Interactive)
        ui.Blank();
      password = ui.Interactive ? ui.Password(admin) : ReadPassword(admin);
    }
    if (string.IsNullOrEmpty(password))
      return ui.Failure("init", "Enter an administrator password or set ZTSQLD_ADMIN_PASSWORD.", 2);
    try
    {
      Initialize(root, admin, password, sample, !ui.Interactive);
      if (ui.Interactive)
      {
        ui.Finish("Database main is ready.");
        ui.Row("Config", root.ConfigFile);
        ui.Command("Start", $"{Executable} run --data {Quote(data)}");
        ui.Blank();
      }
      return 0;
    }
    catch (Exception e) when (e is ArgumentException or ZoneTreeSqlException or IOException or UnauthorizedAccessException)
    {
      return ui.Failure("init", e.Message);
    }
  }

  internal static void Initialize(DataRoot root, string admin, string password, string sample, bool log)
  {
    Directory.CreateDirectory(root.Databases);
    Directory.CreateDirectory(root.Temp);
    var user = ZoneTreeSqlServerUser.Create(admin, password, null, isAdmin: true);
    SystemDatabase.Create(root.SystemDatabase, user).Dispose();
    var main = root.PathOf("main", singleFile: false);
    root.Open(main, singleFile: false).Dispose();
    if (log)
      Log.Info($"initialized root={root.Path} admin={admin} database=main");
    if (!File.Exists(root.ConfigFile))
    {
      File.WriteAllText(root.ConfigFile, sample);
      if (log)
        Log.Info($"wrote config={root.ConfigFile}");
    }
  }

  /// <summary>The administrator's password from the terminal, without echo, typed twice; or a line of redirected input.</summary>
  static string ReadPassword(string user)
  {
    if (Console.IsInputRedirected)
      return Console.ReadLine();
    var first = Prompt($"Password for {user}: ");
    var second = Prompt("Again: ");
    if (first == second)
      return first;
    Console.Error.WriteLine("The passwords differ.");
    return null;
  }

  internal static string Prompt(string prompt)
  {
    Console.Write(prompt);
    var password = new StringBuilder();
    while (true)
    {
      var key = Console.ReadKey(intercept: true);
      if (key.Key == ConsoleKey.Enter)
        break;
      if (key.Key == ConsoleKey.Backspace)
      {
        if (password.Length > 0)
          --password.Length;
      }
      else if (!char.IsControl(key.KeyChar))
        password.Append(key.KeyChar);
    }
    Console.WriteLine();
    return password.ToString();
  }

  /// <summary>
  /// Reads <c>--name value</c> and <c>--name=value</c>; a switch stands alone (true) or takes <c>=false</c>; a list
  /// flag may repeat. Unknown flags and stray words are errors.
  /// </summary>
  public static bool TryParseFlags(string[] args, IEnumerable<(string Flag, bool IsSwitch, bool IsList)> known,
      out Dictionary<string, List<string>> flags, out string error, bool allowFlagValues = true)
  {
    var kinds = known.ToDictionary(k => k.Flag, k => (k.IsSwitch, k.IsList), StringComparer.Ordinal);
    flags = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    error = null;
    for (var i = 0; i < args.Length; ++i)
    {
      var arg = args[i];
      // Values are consumed by their option below, so a literal -h or --help stays a value.
      if (arg is "-h" or "--help")
      {
        flags["help"] = ["true"];
        continue;
      }
      if (!arg.StartsWith("--", StringComparison.Ordinal) || arg.Length == 2)
      {
        error = $"'{arg}' is not a flag.";
        return false;
      }
      var equals = arg.IndexOf('=');
      var name = equals < 0 ? arg[2..] : arg[2..equals];
      if (!kinds.TryGetValue(name, out var kind))
      {
        error = $"unknown flag --{name}.";
        return false;
      }
      string value;
      if (equals >= 0)
        value = arg[(equals + 1)..];
      else if (kind.IsSwitch)
        value = "true";
      else if (i + 1 < args.Length && (allowFlagValues || !args[i + 1].StartsWith("--", StringComparison.Ordinal)))
        value = args[++i];
      else
      {
        error = $"--{name} needs a value.";
        return false;
      }
      if (!flags.TryGetValue(name, out var values))
        flags[name] = values = [];
      if (!kind.IsList)
        values.Clear();
      values.Add(value);
    }
    return true;
  }

  static string VersionOf(Assembly assembly)
  {
    var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? assembly.GetName().Version?.ToString() ?? "unknown";
    // The commit the build adds after '+' says more than a user needs here.
    var plus = version.IndexOf('+');
    return plus < 0 ? version : version[..plus];
  }
}
