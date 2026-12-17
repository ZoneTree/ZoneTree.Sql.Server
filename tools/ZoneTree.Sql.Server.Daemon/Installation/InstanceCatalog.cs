using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Discover installed instances from the native registrations, including stopped services.
/// The small file beside each executable only supplies display metadata, never management paths.</summary>
static class InstanceCatalog
{
  public static IEnumerable<ServiceInstance> Names(IEnumerable<string> names, string prefix, string suffix)
  {
    foreach (var value in names)
    {
      if (!value.StartsWith(prefix, StringComparison.Ordinal) || !value.EndsWith(suffix, StringComparison.Ordinal) ||
          value.Length <= prefix.Length + suffix.Length)
        continue;
      var name = value[prefix.Length..^suffix.Length];
      if (ServiceInstance.Valid(name))
        yield return new ServiceInstance(name);
    }
  }

  static IEnumerable<ServiceUnit> Others(IServiceHost host)
  {
    foreach (var other in host.Discover())
      if (other.Instance != host.Instance && other.Read(preview: true, discovery: true) is { } unit)
        yield return unit;
  }

  public static void CheckPaths(IServiceHost host, ServiceUnit unit)
  {
    foreach (var other in Others(host))
    {
      if (ServiceInstaller.SamePath(unit.Executable, other.Executable))
        throw new ArgumentException($"Instance {other.Instance.Name} uses {unit.Executable}. Choose a different --bin-dir for independent upgrades.");
      if (Overlap(unit.Data, other.Data) || Within(other.Executable, unit.Data) || Within(unit.Executable, other.Data))
        throw new ArgumentException($"The directories overlap instance {other.Instance.Name}. Keep each data tree separate so a purge cannot erase another instance.");
    }
  }

  static bool Within(string path, string parent)
  {
    var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    if (OperatingSystem.IsMacOS())
    {
      path = path.Normalize();
      parent = parent.Normalize();
    }
    return (path + Path.DirectorySeparatorChar).StartsWith(parent + Path.DirectorySeparatorChar, comparison);
  }

  internal static bool Overlap(string a, string b) => Within(a, b) || Within(b, a);

  // Recheck the registration and all shared resources under the machine-wide installer lock.
  public static IDisposable BeginInstall(IServiceHost host, InstallPlan plan, bool installed, CliTerminal ui = null)
  {
    var change = host.BeginChange();
    try
    {
      var unit = plan.Unit;
      if (host.Read(preview: false) != (installed ? unit : null))
        throw new IOException("The service registration changed during setup.");
      CheckPaths(host, unit);
      if (plan.Start && (!installed || !host.Active))
        CheckActive(host, unit, plan.Configuration, ui, starting: true);
      if (plan.Configuration != null && Directory.Exists(unit.Data) && Directory.EnumerateFileSystemEntries(unit.Data).Any())
        throw new IOException($"The data directory {unit.Data} is no longer empty.");
      if (!installed && (File.Exists(unit.InfoPath) || File.Exists(unit.Executable) &&
          !(OperatingSystem.IsLinux() && unit.Executable == host.ProcessPath)))
        throw new IOException($"Refusing to overwrite an existing installation under {unit.BinDir}. Choose a separate executable directory.");
      return change;
    }
    catch
    {
      change.Dispose();
      throw;
    }
  }

  static string[] Info(ServiceUnit unit)
  {
    var file = new FileInfo(unit.InfoPath);
    if (!file.Exists || file.Length is 0 or > 65536 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
      return [];
    var lines = File.ReadAllLines(file.FullName);
    return lines.Length > 0 && lines.All(line => !line.Any(char.IsControl)) ? lines : [];
  }

  /// <summary>The release an instance's executable came from, as the file beside it records; null when unknown.</summary>
  public static string InstalledVersion(ServiceUnit unit) => Info(unit).FirstOrDefault();

  /// <summary>
  /// Points out an instance installed from an older release than this tool. An installation copies the executable,
  /// so updating the tool leaves the instance as it was until upgrade replaces it.
  /// </summary>
  public static bool NoteOlder(CliTerminal ui, ServiceUnit unit)
  {
    var installed = InstalledVersion(unit);
    if (!Older(installed))
      return false;
    ui.Note($"Instance {unit.Instance.Name} runs {installed}, older than this tool's {Cli.Version}. " +
        "Updating the tool does not upgrade an installed instance.");
    ui.Command("Upgrade", $"{Cli.Elevated} upgrade {unit.Instance.Argument}");
    return true;
  }

  static bool Older(string installed) =>
      Version.TryParse(installed, out var version) && Version.TryParse(Cli.Version, out var tool) && version < tool;

  public static void WriteInfo(ServiceUnit unit)
  {
    var listeners = KnownListeners(unit);
    var stage = ServiceInstaller.Temporary(unit.InfoPath);
    try
    {
      using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      using (var writer = new StreamWriter(stream))
      {
        writer.WriteLine(Cli.Version);
        foreach (var endpoint in listeners)
          writer.WriteLine(DaemonConfig.Describe(endpoint));
      }
      if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
      File.Move(stage, unit.InfoPath, overwrite: true);
    }
    finally
    {
      File.Delete(stage);
    }
  }

  static List<string> ReadListeners(string path)
  {
    // File.Exists also returns false for private data directories. Only a genuinely
    // missing configuration means the daemon will use its default listener.
    if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
      throw new IOException($"Expected a regular configuration file at {path}.");
    using var macFile = OperatingSystem.IsMacOS() ? MacOSFiles.Open(path) : null;
    if (OperatingSystem.IsMacOS() && !MacOSFiles.Stat(macFile).File)
      throw new IOException($"Expected a regular configuration file at {path}.");
    using var stream = macFile != null ? new FileStream(macFile, FileAccess.Read) :
        OperatingSystem.IsLinux() ? DataDirectory.OpenConfiguration(path) : File.OpenRead(path);
    using var reader = new StreamReader(stream);
    return JsonSerializer.Deserialize(reader.ReadToEnd(), ConfigJson.Default.ConfigFileModel)?.Listen;
  }

  static List<EndPoint> Listeners(ServiceUnit unit, ConfigFileModel model = null, bool allowSnapshot = false)
  {
    List<string> addresses = model?.Listen;
    if (model == null)
    {
      try
      {
        addresses = ReadListeners(unit.Root.ConfigFile);
      }
      catch (FileNotFoundException) { }
      catch (DirectoryNotFoundException) { }
      catch (UnauthorizedAccessException) when (allowSnapshot)
      {
        addresses = Info(unit).Skip(1).ToList();
        if (addresses.Count == 0)
          throw;
      }
      catch (JsonException)
      {
        throw new IOException($"Cannot read listeners in {unit.Root.ConfigFile}. Check the JSON configuration.");
      }
    }
    // The wizard checks where it can create sockets. An existing configuration can use
    // any endpoint supported by the daemon, including a separately provisioned socket directory.
    var result = new List<EndPoint>();
    foreach (var address in addresses ?? [DaemonConfig.DefaultListen])
    {
      if (!DaemonConfig.TryParseEndPoint(address, out var endpoint, out _) || address.Any(char.IsControl))
        throw new IOException($"Invalid listener in {unit.Root.ConfigFile}.");
      result.Add(endpoint);
    }
    return result;
  }

  public static bool Conflict(EndPoint a, EndPoint b)
  {
    if (a is IPEndPoint x && b is IPEndPoint y)
    {
      var left = x.Address.IsIPv4MappedToIPv6 ? x.Address.MapToIPv4() : x.Address;
      var right = y.Address.IsIPv4MappedToIPv6 ? y.Address.MapToIPv4() : y.Address;
      return x.Port != 0 && x.Port == y.Port && (left.Equals(right) ||
          left.Equals(IPAddress.IPv6Any) || right.Equals(IPAddress.IPv6Any) ||
          left.AddressFamily == right.AddressFamily && (left.Equals(IPAddress.Any) || right.Equals(IPAddress.Any)));
    }
    return a is UnixDomainSocketEndPoint && b is UnixDomainSocketEndPoint && ServiceInstaller.SamePath(a.ToString(), b.ToString());
  }

  static IPEndPoint[] InUse()
  {
    try
    {
      return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
    }
    catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
    {
      // The service still has to bind and report ready.
      return [];
    }
  }

  // A stopped or misconfigured sibling should not prevent an independent installation.
  static List<EndPoint> KnownListeners(ServiceUnit unit, CliTerminal ui = null)
  {
    try
    {
      return Listeners(unit, allowSnapshot: true);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
    {
      ui?.Note($"Could not check the listeners for {unit.Instance.Name}. {e.Message}");
      return [];
    }
  }

  static int FreePort(IServiceHost host, IPAddress address, IEnumerable<EndPoint> selected)
  {
    var used = Others(host).SelectMany(unit => KnownListeners(unit)).Concat(InUse()).Concat(selected).ToList();
    for (int port = DaemonConfig.DefaultPort; port <= IPEndPoint.MaxPort; port++)
    {
      var candidate = new IPEndPoint(address, port);
      if (!used.Any(other => Conflict(candidate, other)))
        return port;
    }
    throw new IOException($"No free port found for {address}. Specify --listen.");
  }

  public static string Suggest(IServiceHost host, CliTerminal ui = null)
  {
    var port = FreePort(host, IPAddress.Loopback, []);
    if (ui?.Interactive == true && port != DaemonConfig.DefaultPort)
      ui.Note($"{DaemonConfig.DefaultListen} is in use or configured for another instance. Try port {port}.");
    return new IPEndPoint(IPAddress.Loopback, port).ToString();
  }

  public static void CheckListeners(IServiceHost host, ServiceUnit unit, ConfigFileModel config, CliTerminal ui, bool starting)
  {
    var endpoints = CheckActive(host, unit, config, ui, starting);
    foreach (var other in Others(host))
      foreach (var address in KnownListeners(other, ui))
        if (endpoints.Any(endpoint => Conflict(address, endpoint)))
          ui.Note($"Instance {other.Instance.Name} also uses {address}. Choose separate listeners to run both at once.");
  }

  // Recheck at commit time too. Only change the port on a new configuration, keeping the
  // chosen interface, TLS settings, other listeners and credentials intact.
  static List<EndPoint> CheckActive(IServiceHost host, ServiceUnit unit, ConfigFileModel config, CliTerminal ui, bool starting)
  {
    var endpoints = config == null ? KnownListeners(unit, ui) : Listeners(unit, config);
    if (!endpoints.Any(endpoint => endpoint is IPEndPoint))
      return endpoints;
    var active = InUse();
    for (int i = 0; i < endpoints.Count; i++)
    {
      while (endpoints[i] is IPEndPoint tcp)
      {
        var duplicate = endpoints.Take(i).Any(other => Conflict(tcp, other));
        if (!duplicate && !active.Any(other => Conflict(tcp, other)))
          break;
        var problem = duplicate ? $"{tcp} overlaps another listener." : $"Listener {tcp} is in use.";
        if (!starting && !duplicate)
        {
          ui?.Note(problem);
          break;
        }
        if (ui?.Interactive != true)
          throw new ArgumentException(problem + (duplicate ? " Choose separate endpoints." : " Choose another endpoint or use --no-start."));
        ui.Note(problem);
        if (config == null)
        {
          ui.Note($"This instance keeps its existing settings. Edit the listener in {unit.Root.ConfigFile} or free the port.");
          if (!ui.Confirm("Check again after making the change?"))
            throw new OperationCanceledException();
          endpoints = Listeners(unit);
          active = InUse();
          i = -1;
          break;
        }
        var next = FreePort(host, tcp.Address, endpoints);
        var port = ui.Ask($"New port for {tcp.Address}", next.ToString(), value =>
            int.TryParse(value, out var number) && number is > 0 and <= IPEndPoint.MaxPort
                ? number.ToString() : throw new ArgumentException("Enter a port from 1 to 65535."));
        var replacement = new IPEndPoint(tcp.Address, int.Parse(port));
        endpoints[i] = replacement;
        config.Listen[i] = replacement.ToString();
        active = InUse();
      }
    }
    return endpoints;
  }

  public static int List(IServiceHost host, CliTerminal ui)
  {
    var count = 0;
    var failed = false;
    var older = new List<ServiceUnit>();
    foreach (var service in host.Discover().OrderBy(h => h.Instance.Name, StringComparer.Ordinal))
    {
      try
      {
        if (service.Read(preview: true, discovery: true) is not { } unit)
          continue;
        var (state, pid) = service.Describe();
        var startup = service.Startup.ToString();
        var version = InstalledVersion(unit) ?? "-";
        var listen = string.Join(", ", Listeners(unit, allowSnapshot: true).Select(DaemonConfig.Describe));
        if (count++ == 0)
          ui.InstanceRow("INSTANCE", "STATUS", "STARTUP", "PID", "VERSION", "LISTEN", "DATA");
        ui.InstanceRow(unit.Instance.Name, state, startup, pid, version, listen, unit.Data);
        if (Older(version))
          older.Add(unit);
      }
      catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
      {
        ui.Failure("instances", $"{service.Instance.Name}: {e.Message}");
        failed = true;
      }
    }
    if (!failed && count == 0)
      ui.Note("No installed ztsqld instances.");
    // After the table, so each row stays on one line.
    if (older.Count > 0)
      ui.Blank();
    foreach (var unit in older)
      NoteOlder(ui, unit);
    return failed ? 1 : 0;
  }
}
