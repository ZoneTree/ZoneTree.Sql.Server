using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Pin the credential database entries before transferring ownership. Never chown by pathname.</summary>
[SupportedOSPlatform("linux")]
sealed partial class SystemDatabaseTree : IDisposable
{
  const int EmptyPath = 0x1000; // AT_EMPTY_PATH
  [LibraryImport("libc", EntryPoint = "fchownat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
  private static partial int ChangeOwner(SafeFileHandle fd, string path, uint owner, uint group, int flags);

  public sealed record Entry(string Path, ulong Mount, ulong Inode, uint Owner, uint Group, ushort Mode);
  readonly List<(SafeFileHandle Handle, Entry Before)> entries = [];
  public SafeFileHandle Root => entries[0].Handle;
  public Entry[] Snapshot() => entries.Select(e => e.Before).ToArray();

  public static SystemDatabaseTree Open(string path)
  {
    var tree = new SystemDatabaseTree();
    try
    {
      using var parent = DataDirectory.OpenParent(path, create: false);
      var mount = DataDirectory.Status(parent).Mount;
      tree.Add(parent, Path.GetFileName(path), path, mount, root: true);
      return tree;
    }
    catch
    {
      tree.Dispose();
      throw;
    }
  }

  void Add(SafeFileHandle parent, string name, string path, ulong mount, bool root = false)
  {
    // O_PATH lets us reject links and special files without opening their targets or reading their data.
    var handle = DataDirectory.Open(Path.Combine(DataDirectory.PathOf(parent), name), metadataOnly: !root);
    bool directory;
    try
    {
      var info = DataDirectory.Status(handle);
      directory = (info.Mode & 0xf000) == 0x4000;
      if (info.Mount != mount || !directory && ((info.Mode & 0xf000) != 0x8000 || info.Links != 1))
        throw new IOException($"Refusing to transfer a link, mount or special file at {path}.");
      entries.Add((handle, new Entry(path, info.Mount, info.Inode, info.Owner, info.Group, info.Mode)));
    }
    catch
    {
      handle.Dispose();
      throw;
    }
    if (directory)
    {
      foreach (var child in Directory.EnumerateFileSystemEntries(DataDirectory.PathOf(handle)).Order(StringComparer.Ordinal))
      {
        var leaf = Path.GetFileName(child);
        Add(handle, leaf, Path.Combine(path, leaf), mount);
      }
    }
  }

  public void Transfer(ServiceAccount account, Action verify)
  {
    var mode = File.GetUnixFileMode(Root);
    var changed = new Stack<(SafeFileHandle Handle, Entry Before)>();
    File.SetUnixFileMode(Root, SystemDatabase.OwnerOnly);
    try
    {
      // Hand over the directory last, after its contents.
      for (var i = entries.Count - 1; i >= 0; --i)
      {
        var (handle, before) = entries[i];
        if (before.Owner == account.UserId && before.Group == account.GroupId)
          continue;
        if (ChangeOwner(handle, "", account.UserId, account.GroupId, EmptyPath) != 0)
          throw new IOException($"Cannot transfer {before.Path}. {Marshal.GetLastPInvokeErrorMessage()}");
        changed.Push((handle, before));
      }
      verify();
    }
    catch
    {
      var restored = true;
      foreach (var (handle, before) in changed)
        restored &= ChangeOwner(handle, "", before.Owner, before.Group, EmptyPath) == 0;
      if (!restored)
        throw new IOException("Could not restore all ownership in _system. Check its permissions before retrying.");
      File.SetUnixFileMode(Root, mode);
      throw;
    }
  }

  public void Dispose()
  {
    foreach (var (handle, _) in entries)
      handle.Dispose();
  }
}
