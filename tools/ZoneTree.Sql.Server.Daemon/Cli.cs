using System.Reflection;
using System.Text;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>The command line: <c>init</c>, <c>run</c> (the default), <c>--version</c> and <c>--help</c>.</summary>
static class Cli
{
  public static string Version { get; } = VersionOf(typeof(Cli).Assembly);

  /// <summary>The command of the arguments: their first word, or <c>run</c>.</summary>
  public static string CommandOf(string[] args) =>
      args.Length > 0 && (!args[0].StartsWith('-') || args[0] is "--version" or "--help" or "-h") ? args[0] : "run";

  /// <summary>Runs a command; returns the exit code: 0 done, 1 failed, 2 a usage or configuration error.</summary>
  /// <param name="args">The arguments.</param>
  /// <param name="environment">Reads an environment variable.</param>
  /// <param name="stop">Stops <c>run</c>, which drains first.</param>
  /// <param name="started">Called once <c>run</c> serves, for tests.</param>
  public static async Task<int> RunAsync(string[] args, Func<string, string> environment, CancellationToken stop, Action<ZoneTreeSqlServer> started = null)
  {
    var command = CommandOf(args);
    var rest = args.Length > 0 && args[0] == command ? args[1..] : args;
    switch (command)
    {
      case "--version":
      case "version":
        Console.WriteLine($"ztsqld {Version} (ZoneTree.Sql.Server {VersionOf(typeof(ZoneTreeSqlServer).Assembly)}, ZoneTree.Sql {VersionOf(typeof(ZoneTreeSqlDatabase).Assembly)})");
        return 0;
      case "--help":
      case "-h":
      case "help":
        Console.WriteLine(Help);
        return 0;
      case "init":
        return Init(rest, environment);
      case "run":
        return await RunCommandAsync(rest, environment, stop, started).ConfigureAwait(false);
      default:
        Console.Error.WriteLine($"ztsqld: unknown command '{command}'. See ztsqld --help.");
        return 2;
    }
  }

  static async Task<int> RunCommandAsync(string[] args, Func<string, string> environment, CancellationToken stop, Action<ZoneTreeSqlServer> started)
  {
    if (!TryParseFlags(args, DaemonConfig.Flags, out var flags, out var error))
    {
      Console.Error.WriteLine($"ztsqld run: {error} See ztsqld --help.");
      return 2;
    }
    DaemonConfig config;
    try
    {
      config = DaemonConfig.Load(flags, environment);
    }
    catch (DaemonConfigException e)
    {
      foreach (var problem in e.Errors)
        Log.Error($"configuration: {problem}");
      return 2;
    }
    return await Daemon.RunAsync(config, environment, stop, started).ConfigureAwait(false);
  }

  /// <summary>
  /// <c>init --data &lt;root&gt; --admin &lt;name&gt;</c>: creates the data root, its <c>_system</c> database with the
  /// administrator, a database named <c>main</c>, and a sample ztsqld.json. The password comes from
  /// ZTSQLD_ADMIN_PASSWORD, or the terminal. A session opens on a database, and <c>main</c> is the one an administrator
  /// first connects to, to make the others with SQL; it is an ordinary database, which DROP DATABASE drops.
  /// </summary>
  static int Init(string[] args, Func<string, string> environment)
  {
    if (!TryParseFlags(args, [("data", false, false), ("admin", false, false)], out var flags, out var error))
    {
      Console.Error.WriteLine($"ztsqld init: {error} See ztsqld --help.");
      return 2;
    }
    var data = flags.TryGetValue("data", out var d) ? d[^1] : environment("ZTSQLD_DATA_ROOT");
    var admin = flags.TryGetValue("admin", out var a) ? a[^1] : null;
    if (string.IsNullOrWhiteSpace(data) || string.IsNullOrWhiteSpace(admin))
    {
      Console.Error.WriteLine("ztsqld init: give the data root (--data or ZTSQLD_DATA_ROOT) and the administrator (--admin).");
      return 2;
    }
    var root = new DataRoot(data);
    if (root.IsInitialized)
    {
      Log.Error($"the data root {root.Path} is initialized already");
      return 1;
    }
    var password = environment("ZTSQLD_ADMIN_PASSWORD") ?? ReadPassword(admin);
    if (string.IsNullOrEmpty(password))
    {
      Log.Error("the administrator needs a password: set ZTSQLD_ADMIN_PASSWORD or type it");
      return 2;
    }
    try
    {
      Directory.CreateDirectory(root.Databases);
      Directory.CreateDirectory(root.Temp);
      var user = ZoneTreeSqlServerUser.Create(admin, password, null, isAdmin: true);
      SystemDatabase.Create(root.SystemDatabase, user).Dispose();
      var main = root.PathOf("main", singleFile: false);
      root.Open(main, singleFile: false).Dispose();
      Log.Info($"initialized root={root.Path} admin={admin} database=main");
      if (!File.Exists(root.ConfigFile))
      {
        File.WriteAllText(root.ConfigFile, DaemonConfig.Sample(root.Path));
        Log.Info($"wrote config={root.ConfigFile}");
      }
      return 0;
    }
    catch (Exception e) when (e is ArgumentException or ZoneTreeSqlException or IOException or UnauthorizedAccessException)
    {
      Log.Error(e.Message);
      return 1;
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

  static string Prompt(string prompt)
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
      out Dictionary<string, List<string>> flags, out string error)
  {
    var kinds = known.ToDictionary(k => k.Flag, k => (k.IsSwitch, k.IsList), StringComparer.Ordinal);
    flags = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    error = null;
    for (var i = 0; i < args.Length; ++i)
    {
      var arg = args[i];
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
      else if (i + 1 < args.Length)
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

  static string Help => $"""
      ztsqld: the ZoneTree.Sql server daemon.

      Usage:
        ztsqld init --data <root> --admin <name>
            Creates a data root: databases/ with a database named main, the _system database of users with
            <name> as its administrator, and a sample ztsqld.json. The password comes from
            ZTSQLD_ADMIN_PASSWORD, or is read from the terminal without echo. Works offline.
        ztsqld [run] [--config <file>] [flags]
            Serves every database of the data root (databases/<name> directories and <name>.ztdb files) to the
            users of _system, until SIGTERM or SIGINT, or an administrator's drain: then it stops accepting
            sessions, lets running statements and transactions finish within the drain timeout, rolls back the
            rest, checkpoints and closes the databases, and exits 0.
        ztsqld --version
        ztsqld --help

      Configuration: ztsqld.json (--config, else ZTSQLD_CONFIG, else ztsqld.json in the data root or the
      current directory), then environment variables, then flags, each overriding the one before.

        ztsqld.json                    environment                                flag
        dataRoot                       ZTSQLD_DATA_ROOT                           --data <dir>
        listen ["host:port",           ZTSQLD_LISTEN (comma-separated)            --listen <endpoint> (repeat)
                "unix:/path"]
        tls.pfx, tls.password          ZTSQLD_TLS_PFX, ZTSQLD_TLS_PASSWORD        --tls-pfx, --tls-password
        tls.certificate, tls.key       ZTSQLD_TLS_CERTIFICATE, ZTSQLD_TLS_KEY     --tls-certificate, --tls-key
        tls.clientCertificates         ZTSQLD_TLS_CLIENT_CERTIFICATES             --tls-client-certificates <none|verify-ca|verify-full>
        tls.clientCa                   ZTSQLD_TLS_CLIENT_CA                       --tls-client-ca <file.pem>
        maxConnections                 ZTSQLD_MAX_CONNECTIONS                     --max-connections <n>
        maxActiveSessionsPerConnection ZTSQLD_MAX_ACTIVE_SESSIONS_PER_CONNECTION  --max-active-sessions-per-connection <n>
        maxQueryMemoryLimit            ZTSQLD_MAX_QUERY_MEMORY_LIMIT              --max-query-memory-limit <bytes|64MiB>
        maxDegreeOfParallelism         ZTSQLD_MAX_DEGREE_OF_PARALLELISM           --max-degree-of-parallelism <n>
        allowPlaintextNetworkAccess    ZTSQLD_ALLOW_PLAINTEXT_NETWORK_ACCESS      --allow-plaintext-network-access
        unixPeerLogins                 ZTSQLD_UNIX_PEER_LOGINS                    --unix-peer-logins
        drainTimeoutSeconds            ZTSQLD_DRAIN_TIMEOUT                       --drain-timeout <seconds>
        slowStatementMs                ZTSQLD_SLOW_STATEMENT_MS                   --slow-statement-ms <ms>
        storage.<setting>              ZTSQLD_STORAGE_<SETTING>                   --storage-<setting> <value>

      Storage, for every database served (ZoneTree.Sql's options; databases.<name>.<setting> in ztsqld.json
      overrides one database's): synchronous <off|normal|full>, autoSyncIntervalMs, checkpointIntervalSeconds,
      writeConcurrency <optimistic|serialized>, busyTimeoutMs, mutableSegmentMaxItemCount, sparseArrayStepSize,
      compressDiskSegments, compressionBlockSize, keyCacheSize, valueCacheSize, rowCacheSize, scanCacheBudget,
      ingestLargeTransactions, outOfRowThreshold, parallelScanThreshold, planBufferLimit; and for a database in
      one file, singleFile.maximumExtentSize, journalSize, rangeSyncLimit, wholeSyncThreshold, truncateThreshold,
      maximumPreallocation, punchThreshold
      (ZTSQLD_STORAGE_SINGLE_FILE_<SETTING>, --storage-single-file-<setting>). What none gives keeps ZoneTree.Sql's
      default; a database takes them when it opens.

      Defaults: listen {DaemonConfig.DefaultListen}; {DaemonConfig.DefaultMaxConnections} connections; {DaemonConfig.DefaultMaxActiveSessionsPerConnection} active sessions per
      connection; no memory or parallelism cap; a {DaemonConfig.DefaultDrainTimeoutSeconds:0} s drain; no slow-statement log
      (its lines carry the SQL, with any values written in it). A network address other than loopback needs TLS, or
      allowPlaintextNetworkAccess.

      Peer logins (unixPeerLogins, Linux): a Unix socket's client logs in only as the user named as its operating
      system user, and needs no password; as PostgreSQL's peer method. Unix sockets take passwords alone without it.

      Client certificates (mutual TLS, on TCP endpoints): verify-ca requires one that tls.clientCa's authorities
      signed (clientCa is required); verify-full requires too that it names the user, as a DNS subject
      alternative name or, without one, as its common name. Users without a password log in with the
      certificate alone, and only under verify-full.

      Under systemd, ztsqld reports readiness (NOTIFY_SOCKET) and takes sockets from socket activation
      (LISTEN_FDS) in place of listen.
      """;
}
