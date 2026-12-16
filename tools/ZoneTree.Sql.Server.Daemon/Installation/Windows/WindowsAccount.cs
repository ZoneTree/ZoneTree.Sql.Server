using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Supply service logon credentials directly to SCM. Never put a password on a command line.</summary>
static partial class WindowsAccount
{
  const string LocalService = @"NT AUTHORITY\LocalService";
  const string NetworkService = @"NT AUTHORITY\NetworkService";

  public static string Name(string value)
  {
    if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
      throw new ArgumentException("Supply a Windows account for --service-user.");
    if (value.Equals(LocalService, StringComparison.OrdinalIgnoreCase))
      return LocalService;
    if (value.Equals(NetworkService, StringComparison.OrdinalIgnoreCase))
      return NetworkService;
    return value.Contains('\\') || value.Contains('@') ? value : @".\" + value;
  }

  [SupportedOSPlatform("windows")]
  public static SecurityIdentifier Sid(string name) => name switch
  {
    LocalService => new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null),
    NetworkService => new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null),
    _ => (SecurityIdentifier)new NTAccount(name.StartsWith(@".\", StringComparison.Ordinal)
        ? Environment.MachineName + name[1..] : name).Translate(typeof(SecurityIdentifier))
  };

  public static string Password(ServiceUnit unit, bool installed, ServiceOptions options, CliTerminal ui, Func<string, string> env)
  {
    var path = options.Get("service-password-file");
    if (installed || unit.User.Equals(unit.Instance.WindowsAccount, StringComparison.OrdinalIgnoreCase)
        || unit.User is LocalService or NetworkService || unit.User.EndsWith('$'))
    {
      if (path != null)
        throw new ArgumentException("Use --service-password-file only when registering a new service with a Windows user that requires a password.");
      return null;
    }
    if (options.DryRun)
      return null;
    var password = path != null ? File.ReadAllText(path).TrimEnd('\r', '\n') :
        env("ZTSQLD_SERVICE_PASSWORD") ?? ui.ServicePassword(unit.User);
    if (string.IsNullOrEmpty(password) || password.IndexOfAny(['\r', '\n', '\0']) >= 0)
      throw new ArgumentException("Supply the Windows service account password as one nonempty line.");
    return password;
  }

  [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true)]
  private static partial nint OpenManager(nint machine, nint database, uint access);

  [LibraryImport("advapi32.dll", EntryPoint = "CreateServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
  private static partial nint CreateService(nint manager, string name, string display, uint access, uint type, uint start, uint error,
      string binary, nint group, nint tag, nint dependencies, string user, string password);

  [LibraryImport("advapi32.dll", EntryPoint = "CloseServiceHandle")]
  private static partial int Close(nint handle);

  [SupportedOSPlatform("windows")]
  public static void Register(ServiceUnit unit, string password)
  {
    const uint createService = 2, queryConfig = 1, ownProcess = 0x10, demandStart = 3, errorNormal = 1;
    var manager = OpenManager(0, 0, createService);
    if (manager == 0)
      throw new Win32Exception(Marshal.GetLastPInvokeError());
    try
    {
      var service = CreateService(manager, unit.Instance.Id, $"ZoneTree.Sql Server ({unit.Instance.Name})",
          queryConfig, ownProcess, demandStart, errorNormal, WindowsHost.CommandLine(unit), 0, 0, 0, unit.User, password);
      if (service == 0)
        throw new Win32Exception(Marshal.GetLastPInvokeError());
      Close(service);
    }
    finally
    {
      Close(manager);
    }
  }
}
