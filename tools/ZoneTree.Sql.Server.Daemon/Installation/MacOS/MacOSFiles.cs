using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Darwin file identities and permissions. Never follow a link at any level of a privileged open.</summary>
[SupportedOSPlatform("macos")]
static partial class MacOSFiles
{
  // Darwin's 64-bit struct stat. Intel retains a second ABI for 32-bit inode numbers.
  [StructLayout(LayoutKind.Explicit, Size = 144)]
  internal struct Status
  {
    [FieldOffset(0)] public int Device;
    [FieldOffset(4)] public ushort Mode;
    [FieldOffset(6)] public ushort Links;
    [FieldOffset(8)] public ulong Inode;
    [FieldOffset(16)] public uint Owner;
    [FieldOffset(20)] public uint Group;
    public readonly bool Directory => (Mode & 0xf000) == 0x4000;
    public readonly bool File => (Mode & 0xf000) == 0x8000 && Links == 1;
    public readonly bool Same(Status other) => Device == other.Device && Inode == other.Inode;
  }

  [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
  private static partial int OpenFile(string path, int flags);

  [LibraryImport("libc", EntryPoint = "fstat64", SetLastError = true)]
  private static partial int StatIntel(SafeFileHandle fd, out Status stat);

  [LibraryImport("libc", EntryPoint = "fstat", SetLastError = true)]
  private static partial int StatArm(SafeFileHandle fd, out Status stat);

  [LibraryImport("libc", EntryPoint = "fchown", SetLastError = true)]
  private static partial int ChangeOwner(SafeFileHandle fd, uint owner, uint group);

  [LibraryImport("libc", EntryPoint = "acl_get_fd", SetLastError = true)]
  private static partial nint GetAcl(SafeFileHandle fd);

  [LibraryImport("libc", EntryPoint = "acl_get_entry")]
  private static partial int Entry(nint acl, int which, out nint entry);

  [LibraryImport("libc", EntryPoint = "acl_get_tag_type")]
  private static partial int Tag(nint entry, out int type);

  [LibraryImport("libc", EntryPoint = "acl_free")]
  private static partial int Free(nint acl);

  public static SafeFileHandle Open(string path, bool optional = false, bool writable = false)
  {
    const int noFollowAny = 0x20000000, closeOnExec = 0x01000000, nonBlocking = 4;
    int fd = OpenFile(path, noFollowAny | closeOnExec | nonBlocking | (writable ? 2 : 0));
    if (fd >= 0)
      return new SafeFileHandle(fd, ownsHandle: true);
    if (optional && Marshal.GetLastPInvokeError() == 2)
      return null;
    throw new IOException($"Cannot safely open {path}. {Marshal.GetLastPInvokeErrorMessage()}");
  }

  public static uint StatOwner(string path)
  {
    using var fd = Open(path);
    return Stat(fd).Owner;
  }

  public static Status Stat(SafeFileHandle fd)
  {
    Status status;
    if ((RuntimeInformation.ProcessArchitecture == Architecture.X64
        ? StatIntel(fd, out status) : StatArm(fd, out status)) != 0)
      throw new IOException($"Cannot check file identity. {Marshal.GetLastPInvokeErrorMessage()}");
    return status;
  }

  // POSIX mode bits do not describe access granted by an extended ACL.
  public static void CheckAcl(SafeFileHandle fd, string path)
  {
    var acl = GetAcl(fd);
    if (acl == 0)
    {
      if (Marshal.GetLastPInvokeError() == 2) // ENOENT, no ACL
        return;
      throw new IOException($"Cannot verify the ACL on {path}. {Marshal.GetLastPInvokeErrorMessage()}");
    }
    try
    {
      for (int which = 0; Entry(acl, which, out var entry) == 0; which = -1)
        if (Tag(entry, out var type) != 0 || type != 2) // ACL_EXTENDED_DENY
          throw new IOException($"An ACL grants access to {path}. Review the ACL before installing.");
    }
    finally
    {
      Free(acl);
    }
  }

  public static void Secure(string path, bool file = false, bool create = false)
  {
    var current = "/";
    foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
    {
      current = Path.Combine(current, part);
      if (create && !Directory.Exists(current))
        Directory.CreateDirectory(current, (UnixFileMode)0x1ed); // 0755
      using var fd = Open(current, optional: !create);
      if (fd == null)
        return;
      var info = Stat(fd);
      if (info.Owner != 0 || (info.Mode & 0x12) != 0 || !(file && current == path ? info.File : info.Directory))
        throw new IOException($"Use a root-owned path without group or public write access. Check {current}.");
      CheckAcl(fd, current);
    }
  }

  public static void MakePrivate(SafeFileHandle fd, uint uid, bool directory)
  {
    File.SetUnixFileMode(fd, directory ? SystemDatabase.OwnerOnly : UnixFileMode.UserRead | UnixFileMode.UserWrite);
    if (ChangeOwner(fd, uid, uint.MaxValue) != 0)
      throw new IOException($"Cannot change service ownership. {Marshal.GetLastPInvokeErrorMessage()}");
  }

  public static void Restore(string path, Status before)
  {
    using var fd = Open(path);
    var current = Stat(fd);
    if (!current.Same(before) || current.Links != before.Links || ChangeOwner(fd, before.Owner, before.Group) != 0)
      throw new IOException($"Could not restore ownership of {path}.");
    File.SetUnixFileMode(fd, (UnixFileMode)(before.Mode & 0xfff));
  }

  public static void PrivateDirectory(string path, uint uid)
  {
    Secure(Path.GetDirectoryName(path), create: true);
    if (!Directory.Exists(path))
    {
      Directory.CreateDirectory(path, SystemDatabase.OwnerOnly);
      using var created = Open(path);
      CheckAcl(created, path);
      MakePrivate(created, uid, true);
    }
    CheckPrivateDirectory(path, uid);
  }

  public static void CheckPrivateDirectory(string path, uint uid)
  {
    using var directory = Open(path);
    var info = Stat(directory);
    if (!info.Directory || info.Owner != uid || File.GetUnixFileMode(directory) != SystemDatabase.OwnerOnly)
      throw new IOException($"Expected a private directory owned by UID {uid} at {path}.");
    CheckAcl(directory, path);
  }
}
