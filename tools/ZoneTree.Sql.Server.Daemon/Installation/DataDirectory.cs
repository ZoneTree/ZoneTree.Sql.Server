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

  // Linux statx has the same layout on x64 and arm64.
  [StructLayout(LayoutKind.Explicit, Size = 256)]
  public struct FileStatus
  {
    [FieldOffset(0)] public uint Mask;
    [FieldOffset(16)] public uint Links;
    [FieldOffset(20)] public uint Owner;
    [FieldOffset(24)] public uint Group;
    [FieldOffset(28)] public ushort Mode;
    [FieldOffset(32)] public ulong Inode;
    [FieldOffset(144)] public ulong Mount;
  }

  [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
  private static partial int Stat(SafeFileHandle fd, string path, int flags, uint mask, out FileStatus status);

  public static FileStatus Status(SafeFileHandle handle, uint required = 0x111f)
  {
    // AT_EMPTY_PATH. By default verify the mount, inode, owner, group, link count, mode and type.
    if (Stat(handle, "", 0x1000, required, out var status) != 0 || (status.Mask & required) != required)
      throw new IOException("Cannot verify file identity.");
    return status;
  }

  // The data directory is writable by the service account. Pin and identify the file before
  // reading it as an administrator so a replacement link or pipe cannot redirect the open.
  public static FileStream OpenConfiguration(string path)
  {
    using var parent = OpenExisting(Path.GetDirectoryName(path));
    using var file = Open(Path.Combine(PathOf(parent), Path.GetFileName(path)), metadataOnly: true);
    var info = Status(file, 0x5); // STATX_TYPE | STATX_NLINK
    if ((info.Mode & 0xf000) != 0x8000 || info.Links != 1)
      throw new IOException($"Expected a regular configuration file at {path}.");
    return File.OpenRead(PathOf(file));
  }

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
