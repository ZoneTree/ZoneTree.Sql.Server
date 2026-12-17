using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>A reviewed install. A null configuration means keep the whole existing root, including its users.</summary>
sealed record InstallPlan(ServiceUnit Unit, ConfigFileModel Configuration, string Admin, bool Start, bool Autostart,
    DataAccessChange Access, SystemAccessChange SystemAccess)
{
  [SupportedOSPlatform("linux")]
  public static InstallPlan Create(ServiceOptions options, ServiceUnit installed, CliTerminal ui, Func<string, string> env,
      LinuxHost host)
  {
    if (ui.Interactive && installed == null &&
        (options.Get("bin-dir") == null || options.Get("data") == null || options.Get("service-user") == null))
      ui.Section("Service");
    string Setting(string flag, string label, string current, string fallback, Func<string, string> validate) =>
        options.Get(flag) is { } value ? validate(value) : current ?? ui.Ask(label, fallback, validate);
    var bin = Setting("bin-dir", "Install directory", installed?.BinDir, host.Instance.LinuxBin, ServiceUnit.DirectoryPath);
    var data = Setting("data", "Data directory", installed?.Data, env("ZTSQLD_DATA_ROOT") ?? host.Instance.LinuxData, ServiceUnit.DirectoryPath);
    var user = Setting("service-user", "Service account", installed?.User, ServiceUnit.LinuxUser, ServiceUnit.UserName);
    var unit = new ServiceUnit(host.Instance, bin, data, user);
    unit.Validate();
    if (installed != null && unit != installed)
      throw new ArgumentException($"A service already uses {installed.Data}. Uninstall it before changing paths or the service account.");

    InstanceCatalog.CheckPaths(host, unit);
    unit.CheckDataPath();
    var reuse = Reuse(unit, installed != null, options, ui);
    var access = host.PlanDataAccess(unit, options.DryRun);
    if (access != null && !options.DryRun && !options.Switch("grant-data-access"))
    {
      if (!ui.Interactive)
        throw new IOException($"{user} needs access to {data}. Run the wizard or pass --grant-data-access to allow the group and permission changes.");
      ui.Section("Directory access");
      ui.Note($"{user} needs read, write and search access to {data}.");
      access.Review(ui);
      if (!ui.Confirm("Grant access to the service group?"))
        throw new OperationCanceledException();
    }
    var systemAccess = reuse ? host.PlanSystemAccess(unit, options.DryRun) : null;
    if (systemAccess != null && !options.DryRun && !options.Switch("take-system-ownership"))
    {
      if (!ui.Interactive)
        throw new IOException($"The existing _system database needs private access for {user}. Run the wizard or explicitly pass --take-system-ownership.");
      ui.Section("System database access");
      ui.Note("The service account needs exclusive access to the user and credential database.");
      systemAccess.Review(unit, ui);
      if (!ui.Confirm("Transfer _system and its contents to the service account?"))
        throw new OperationCanceledException();
    }
    return Complete(host, unit, installed != null, options, ui, env, reuse, access, systemAccess);
  }

  public static bool Reuse(ServiceUnit unit, bool installed, ServiceOptions options, CliTerminal ui)
  {
    var data = unit.Data;
    var reuse = unit.Root.IsInitialized || installed && options.DryRun;
    if (reuse)
    {
      ui.Note("Existing data found. Keep all users, databases and current settings.");
      if (options.Listen != null || options.Get("tls-certificate") != null || options.Get("tls-key") != null ||
          options.Get("admin") != null || options.Get("admin-password-file") != null)
        throw new ArgumentException("Admin and listener options only apply to new data. Omit them to reuse the existing directory.");
    }
    else if (installed || Directory.Exists(data) && Directory.EnumerateFileSystemEntries(data).Any())
      throw new IOException($"No _system database in {data}. Refusing to initialize an existing installation or a non-empty directory.");

    return reuse;
  }

  public static InstallPlan Complete(IServiceHost host, ServiceUnit unit, bool installed, ServiceOptions options, CliTerminal ui,
      Func<string, string> env, bool reuse, DataAccessChange access = null, SystemAccessChange systemAccess = null)
  {
    ConfigFileModel config = null;
    string admin = null;
    var data = unit.Data;
    if (!reuse)
    {
      if (ui.Interactive && options.Listen == null)
      {
        ui.Section("Connections");
        var socket = "unix:" + Path.Combine(data, "ztsqld.sock");
        if (DaemonConfig.TryParseEndPoint(socket, out _, out _))
          ui.Note($"For a Unix socket without TCP, enter {socket}");
      }
      var listen = options.Listen ?? [ui.Ask("Listen address", InstanceCatalog.Suggest(host, ui), value => DaemonConfig.Describe(ParseEndpoint(value, data)))];
      var needsTls = false;
      var seen = new HashSet<EndPoint>();
      foreach (var address in listen)
      {
        var endpoint = ParseEndpoint(address, data);
        if (!seen.Add(endpoint) && (!ui.Interactive || endpoint is not IPEndPoint))
          throw new ArgumentException($"Duplicate listen endpoint {address}.");
        needsTls |= DaemonConfig.ExposureError(endpoint, false, false) != null;
      }
      var certificate = options.Get("tls-certificate");
      var key = options.Get("tls-key");
      if (ui.Interactive && (needsTls || certificate != null || key != null))
      {
        if (needsTls)
          ui.Note("Network connections require TLS. Choose PEM files readable by the service account.");
        var dir = OperatingSystem.IsWindows() ? Path.Combine(Path.GetPathRoot(data), "Certificates") : "/etc/ztsqld";
        certificate ??= ui.Ask("Certificate", Path.Combine(dir, "server.crt"), PemFile);
        key ??= ui.Ask("Private key", Path.Combine(dir, "server.key"), PemFile);
      }
      config = DaemonConfig.SampleModel(data, listen, certificate == null ? null : PemFile(certificate), key == null ? null : PemFile(key));
    }
    if (ui.Interactive && (!options.Switch("no-start") || !options.Switch("no-autostart")))
      ui.Section("Startup");
    // An installed service keeps its state when the answer is no: nothing here stops it or turns autostart off.
    // A disabled one stays stopped until ztsqld enable.
    var disabled = installed && host.Startup == ServiceStartup.Disabled;
    if (disabled)
      ui.Note($"Instance {unit.Instance.Name} is disabled and stays stopped. Run enable, then start.");
    var start = !disabled && !options.Switch("no-start") && ui.Confirm(!installed ? "Start now?" : "Start it now if it is stopped?");
    if (!installed || start && !options.DryRun && !host.Active)
      InstanceCatalog.CheckListeners(host, unit, config, ui, start);
    var autostart = !options.Switch("no-autostart") &&
        ui.Confirm(!installed ? "Start automatically at boot?" : "Start it automatically at boot?");
    if (config != null)
    {
      if (ui.Interactive && (options.Get("admin") == null ||
          !options.DryRun && options.Get("admin-password-file") == null && env("ZTSQLD_ADMIN_PASSWORD") == null))
        ui.Section("First administrator");
      admin = options.Get("admin") is { } name ? ValidateAdmin(name) : ui.Ask("Database user", "admin", ValidateAdmin);
    }
    return new InstallPlan(unit, config, admin, start, autostart, access, systemAccess);
  }

  static string PemFile(string value)
  {
    if (!Path.IsPathFullyQualified(value) || !File.Exists(value) || value.Any(char.IsControl))
      throw new ArgumentException("Supply an absolute path to an existing PEM file.");
    return Path.GetFullPath(value);
  }

  static string ValidateAdmin(string value) =>
      string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)
          ? throw new ArgumentException("Choose a non-empty administrator name without control characters.") : value;

  internal static EndPoint ParseEndpoint(string value, string data)
  {
    if (!DaemonConfig.TryParseEndPoint(value, out var endpoint, out var error))
      throw new ArgumentException(error);
    if (value.Any(char.IsControl) || endpoint is UnixDomainSocketEndPoint && !Path.IsPathFullyQualified(value[5..]))
      throw new ArgumentException("Use an IP address and port, or unix:/absolute/path.");
    if (endpoint is UnixDomainSocketEndPoint unix && !unix.ToString().StartsWith(data + Path.DirectorySeparatorChar,
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
      throw new ArgumentException($"Place the Unix socket under {data} so the service can write it.");
    return endpoint;
  }

  public string Password(ServiceOptions options, CliTerminal ui, Func<string, string> env)
  {
    if (Configuration == null || options.DryRun)
      return null;
    var password = options.Get("admin-password-file") is { } file
        ? File.ReadAllText(file).TrimEnd('\r', '\n') : env("ZTSQLD_ADMIN_PASSWORD") ?? ui.Password(Admin);
    if (string.IsNullOrEmpty(password) || password.Contains('\r') || password.Contains('\n'))
      throw new ArgumentException("The administrator password must be a single non-empty line.");
    return password;
  }

  public void Review(CliTerminal ui, bool installed = false)
  {
    ui.Section("Review installation");
    ui.Row("Instance", Unit.Instance.Name);
    ui.Row("Executable", Unit.Executable);
    ui.Row("Account", Unit.User);
    ui.Row("Data", Unit.Data);
    Access?.Review(ui);
    ui.Row("Config", Unit.Root.ConfigFile);
    if (Configuration == null)
      ui.Row("Database", "Keep existing data, users and configuration");
    else
    {
      foreach (var address in Configuration.Listen)
      {
        if (address.StartsWith("unix:", StringComparison.Ordinal))
          ui.Row("Unix socket", address[5..]);
        else
          ui.Row("Listen", address);
      }
      if (Configuration.Tls != null)
        ui.Row("TLS", Configuration.Tls.Certificate);
      ui.Row("Database", "main");
      ui.Row("Administrator", Admin);
    }
    ui.Row("Service", Unit.Instance.ServiceName);
    ui.Row("Startup", installed
        ? (Start ? "Start if stopped" : "Leave running or stopped") + (Autostart ? "  ·  Start at boot" : "  ·  Leave boot setting")
        : (Start ? "Start now" : "Skip start") + (Autostart ? "  ·  Start at boot" : "  ·  Start on demand only"));
    if (SystemAccess != null)
    {
      ui.Section("System database access");
      SystemAccess.Review(Unit, ui);
    }
  }

  public string[] InitArguments()
  {
    List<string> args = [Unit.Executable, "init", "--data", Unit.Data, "--admin", Admin];
    foreach (var address in Configuration.Listen)
      args.AddRange(["--listen", address]);
    if (Configuration.Tls is { } tls)
      args.AddRange(["--tls-certificate", tls.Certificate, "--tls-key", tls.Key]);
    return [.. args];
  }

  public void NextSteps(CliTerminal ui)
  {
    var exe = Cli.Executable;
    var name = Unit.Instance.Argument;
    if (!Start)
      ui.Command("Start", $"{Cli.Elevate}{exe} start {name}");
    if (Configuration != null)
    {
      var user = Uri.EscapeDataString(Admin);
      var address = Configuration.Listen[0];
      DaemonConfig.TryParseEndPoint(address, out var endpoint, out _);
      if (endpoint is IPEndPoint ip && ip.Port != 0)
      {
        // TCP is TLS only once there is a certificate, and VerifyFull checks the name it holds, not this address.
        var host = Configuration.Tls is { } certificate && CertificateHost(certificate.Certificate) is { } named ? named :
            ip.Address.Equals(IPAddress.Any) || ip.Address.Equals(IPAddress.Loopback) ? "localhost" :
            ip.Address.Equals(IPAddress.IPv6Any) ? "[::1]" :
            ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip.Address}]" : ip.Address.ToString();
        var port = ip.Port == DaemonConfig.DefaultPort ? "" : $":{ip.Port}";
        var tls = Configuration.Tls == null ? "" : "?tls=VerifyFull";
        ui.Command("Connect", $"ztsql 'zt://{user}@{host}{port}/main{tls}'");
      }
      else if (endpoint is UnixDomainSocketEndPoint socket)
        ui.Command("Connect", $"ztsql 'zt+unix://{user}@{Uri.EscapeDataString(socket.ToString()).Replace("%2F", "/")}?database=main'");
    }
    ui.Command("Status", $"{exe} status {name}");
    ui.Command("Logs", $"{(OperatingSystem.IsMacOS() ? Cli.Elevate : "")}{exe} logs {name} --follow");
    ui.Row("Config", Unit.Root.ConfigFile);
  }

  /// <summary>The certificate's first DNS name, or its common name; null for none, a wildcard, or a file that does not load.</summary>
  static string CertificateHost(string file)
  {
    try
    {
      using var certificate = X509Certificate2.CreateFromPem(File.ReadAllText(file));
      var name = certificate.GetNameInfo(X509NameType.DnsName, forIssuer: false);
      if (string.IsNullOrEmpty(name) || name.Contains('*') || Uri.CheckHostName(name) == UriHostNameType.Unknown)
        return null;
      return IPAddress.TryParse(name, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : name;
    }
    catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }
}
