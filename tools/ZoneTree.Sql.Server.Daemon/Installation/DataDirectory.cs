using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Anchor privileged filesystem operations to open directories, even if a parent is renamed.</summary>
[SupportedOSPlatform("linux")]
static partial class DataDirectory
{
  const int CurrentDirectory = -100;
  const uint NoReplace = 1;

  [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
  private static partial int OpenFile(string path, int flags);

  [LibraryImport("libc", EntryPoint = "renameat2", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
  private static partial int Rename(int oldDir, string source, int newDir, string target, uint flags);

  [LibraryImport("libc", EntryPoint = "fchown", SetLastError = true)]
  private static partial int ChangeOwner(SafeFileHandle fd, uint owner, uint group);

  [LibraryImport("libc", EntryPoint = "fgetxattr", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
  private static partial nint AttributeSize(SafeFileHandle fd, string name, nint value, nuint size);

  // The installer and the install/stat child processes must see the same directory.
  public static string PathOf(SafeFileHandle directory) => $"/proc/{Environment.ProcessId}/fd/{directory.DangerousGetHandle()}";

  // find -xdev cannot detect a bind mount on the same filesystem. Check the mount
  // table before stopping the service or deleting anything, including the root itself.
  public static void CheckPurgeMounts(string data)
  {
    var prefix = data + "/";
    foreach (var line in File.ReadLines("/proc/self/mountinfo"))
    {
      // Field five is the mount point. Validated service paths contain no escaped characters.
      var fields = line.Split(' ', 6);
      if (fields.Length != 6)
        throw new IOException("Cannot verify mount points. Refusing to purge.");
      var mount = fields[4];
      if (mount == data || mount.StartsWith(prefix, StringComparison.Ordinal))
        throw new IOException($"Cannot purge {data}. Mount point {mount} must be kept. Use uninstall without --purge.");
    }
  }

  public static SafeFileHandle Open(string path, bool metadataOnly = false)
  {
    // O_DIRECTORY | O_NOFOLLOW have different values on Linux ARM and x86.
    const int closeOnExec = 0x80000, pathOnly = 0x200000;
    var arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm;
    var noFollow = arm ? 0x8000 : 0x20000;
    var directory = arm ? 0x4000 : 0x10000;
    var fd = OpenFile(path, closeOnExec | noFollow | (metadataOnly ? pathOnly : directory));
    if (fd < 0)
      throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot open {path} without following symlinks.");
    return new SafeFileHandle(fd, ownsHandle: true);
  }

  public static SafeFileHandle OpenExisting(string data)
  {
    using var parent = OpenParent(data, create: false);
    return Open(Path.Combine(PathOf(parent), Path.GetFileName(data)));
  }

  public static void CheckGroupPermissions(SafeFileHandle directory, string data)
  {
    // On a directory with an access ACL, chmod g+rwx also expands the mask for named users.
    if (AttributeSize(directory, "system.posix_acl_access", 0, 0) >= 0)
      throw new IOException($"An access ACL controls {data}. Grant the service account rwx in that ACL and retry.");
    const int noData = 61, notSupported = 95;
    if (Marshal.GetLastPInvokeError() is not (noData or notSupported))
      throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot check the access ACL on {data}.");
  }

  public static void SetGroup(SafeFileHandle directory, uint group)
  {
    // The sentinel UID leaves the owner unchanged.
    if (ChangeOwner(directory, uint.MaxValue, group) != 0)
      throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot change the data directory group.");
  }

  public static SafeFileHandle OpenParent(string data, bool create)
  {
    var current = Open("/");
    try
    {
      foreach (var name in Path.GetDirectoryName(data).Split('/', StringSplitOptions.RemoveEmptyEntries))
      {
        var path = Path.Combine(PathOf(current), name);
        if (create && !Directory.Exists(path))
          Directory.CreateDirectory(path);
        var next = Open(path);
        current.Dispose();
        current = next;
      }
      return current;
    }
    catch
    {
      current.Dispose();
      throw;
    }
  }

  public static void MoveNew(string source, string destination)
  {
    if (Rename(CurrentDirectory, source, CurrentDirectory, destination, NoReplace) != 0)
      throw new IOException($"Could not create the data directory. {Marshal.GetLastPInvokeErrorMessage()}");
  }
}
