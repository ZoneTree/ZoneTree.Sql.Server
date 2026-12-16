using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Local service paths and permissions. Keep the executable outside the service's writable tree.</summary>
[SupportedOSPlatform("windows")]
static class WindowsPaths
{
  public static string DefaultBin => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ZoneTree.Sql");
  public static string DefaultData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ZoneTree.Sql");

  static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
  static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
  static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

  public static string DirectoryPath(string value)
  {
    if (!Path.IsPathFullyQualified(value) || !char.IsAsciiLetter(value[0]) || value[1] != ':' ||
        value.Contains('%') || value[3..].Split('\\', '/').Any(part => part.EndsWith(' ') || part.EndsWith('.') ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || DataRoot.ReservedWindowsName(part)))
      throw new ArgumentException("Use an absolute local directory without %, trailing spaces, trailing dots or parent references.");
    var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    if (path.Length <= 3)
      throw new ArgumentException("Choose a directory below the drive root.");
    return path;
  }

  public static void Validate(ServiceUnit unit)
  {
    if (unit.BinDir != DirectoryPath(unit.BinDir) || unit.Data != DirectoryPath(unit.Data) ||
        (unit.BinDir + "\\").StartsWith(unit.Data + "\\", StringComparison.OrdinalIgnoreCase) ||
        (unit.Data + "\\").StartsWith(unit.BinDir + "\\", StringComparison.OrdinalIgnoreCase))
      throw new ArgumentException("Use separate directories for the service executable and data.");
  }

  public static void Check(ServiceUnit unit)
  {
    Validate(unit);
    CheckPath(unit.BinDir, executable: true);
    CheckPath(unit.Data, executable: false);
    var credentials = new DirectoryInfo(unit.Root.SystemDatabase);
    if (credentials.LinkTarget != null || credentials.Exists && credentials.Attributes.HasFlag(FileAttributes.ReparsePoint))
      throw new IOException("Refusing to follow a link or junction at _system.");
    CheckExecutable(new FileInfo(unit.Executable));
  }

  public static void CheckExecutable(FileInfo file)
  {
    if (file.LinkTarget != null || Directory.Exists(file.FullName) || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
      throw new IOException($"Expected a regular executable at {file.FullName}.");
    if (file.Exists)
      CheckAccess(file.GetAccessControl(), file.FullName, executable: true);
  }

  static void CheckPath(string path, bool executable)
  {
    var dir = new DirectoryInfo(path);
    for (var current = dir; current != null; current = current.Parent)
    {
      if (current.LinkTarget != null || File.Exists(current.FullName) ||
          current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
        throw new IOException($"Refusing to follow a link, junction or file at {current.FullName}.");
      if (current.Exists)
        CheckAccess(current.GetAccessControl(), current.FullName, executable && current == dir);
    }
  }

  static bool Trusted(IdentityReference sid) => sid.Equals(Administrators) || sid.Equals(SystemAccount) || sid.Equals(TrustedInstaller);

  static void CheckAccess(FileSystemSecurity security, string path, bool executable)
  {
    var rights = FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership |
        FileSystemRights.DeleteSubdirectoriesAndFiles;
    if (executable)
      rights |= FileSystemRights.Write;
    if (!Trusted(security.GetOwner(typeof(SecurityIdentifier))))
      throw new IOException($"Choose an administrator-owned service path. Check {path}.");
    foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
    {
      if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & rights) != 0 &&
          !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) && !Trusted(rule.IdentityReference))
        throw new IOException($"Protect {path} against replacement by other users.");
    }
  }

  static DirectorySecurity PrivateDirectory(SecurityIdentifier user)
  {
    var security = new DirectorySecurity();
    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    void Allow(SecurityIdentifier sid, FileSystemRights rights, PropagationFlags propagation = PropagationFlags.None) =>
        security.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            propagation, AccessControlType.Allow));
    Allow(Administrators, FileSystemRights.FullControl);
    Allow(SystemAccount, FileSystemRights.FullControl);
    // Allow modifying the contents, without permission to replace the protected directory itself.
    Allow(user, FileSystemRights.ReadAndExecute | FileSystemRights.Write);
    Allow(user, FileSystemRights.Modify, PropagationFlags.InheritOnly);
    return security;
  }

  public static void CreateCredentials(string path)
  {
    using var identity = WindowsIdentity.GetCurrent();
    new DirectoryInfo(path).Create(PrivateDirectory(identity.User));
  }

  public static SecurityIdentifier ServiceSid() =>
      (SecurityIdentifier)new NTAccount(WindowsService.Account).Translate(typeof(SecurityIdentifier));

  public static bool HasPrivateAccess(string path, SecurityIdentifier service)
  {
    var security = new DirectoryInfo(path).GetAccessControl();
    if (!security.AreAccessRulesProtected)
      return false;
    var ready = false;
    foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
    {
      if (rule.AccessControlType != AccessControlType.Allow)
        return false;
      if (rule.IdentityReference.Equals(service))
        ready |= !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) &&
            rule.FileSystemRights.HasFlag(FileSystemRights.Write | FileSystemRights.ReadAndExecute);
      else if (!Trusted(rule.IdentityReference))
        return false;
    }
    return ready;
  }

  public static void PrepareData(ServiceUnit unit, SecurityIdentifier service, bool grant)
  {
    var dir = new DirectoryInfo(unit.Data);
    var security = PrivateDirectory(service);
    if (!dir.Exists)
    {
      dir.Create(security);
      Check(unit);
    }
    else if (grant)
    {
      CheckTree(dir);
      // Replace the two directory ACLs only after the operator has reviewed the change.
      dir.SetAccessControl(security);
      if (unit.Root.IsInitialized)
        new DirectoryInfo(unit.Root.SystemDatabase).SetAccessControl(PrivateDirectory(service));
    }
    if (!HasPrivateAccess(unit.Data, service) || unit.Root.IsInitialized && !HasPrivateAccess(unit.Root.SystemDatabase, service))
      throw new IOException("The service needs private access to the data and _system directories.");
  }

  public static void GrantCredentials(string path, SecurityIdentifier service) =>
      new DirectoryInfo(path).SetAccessControl(PrivateDirectory(service));

  public static void CheckTree(DirectoryInfo directory)
  {
    var pending = new Stack<DirectoryInfo>();
    pending.Push(directory);
    while (pending.TryPop(out var dir))
    {
      foreach (var item in dir.EnumerateFileSystemInfos())
      {
        if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
          throw new IOException($"Refusing to change a tree containing a link, junction or mount at {item.FullName}.");
        if (item is DirectoryInfo sub)
          pending.Push(sub);
      }
    }
  }
}
