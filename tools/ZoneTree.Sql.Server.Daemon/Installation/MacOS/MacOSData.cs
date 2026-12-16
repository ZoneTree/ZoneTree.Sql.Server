using System.Runtime.Versioning;
using static ZoneTree.Sql.Server.Daemon.MacOSFiles;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Review an offline root before taking ownership. Compare file identities again after confirmation.
/// Never recurse as root to erase data, or grant access through a mount, link, ACL or special file.</summary>
[SupportedOSPlatform("macos")]
sealed class MacOSData
{
  readonly List<(string Path, Status Before)> changes = [];
  public bool DataAccess { get; private set; }
  public bool SystemAccess { get; private set; }

  public static MacOSData Review(ServiceUnit unit, uint? uid)
  {
    var plan = new MacOSData();
    if (Directory.Exists(unit.Data))
    {
      using var parent = Open(Path.GetDirectoryName(unit.Data));
      plan.Visit(unit.Data, uid, Stat(parent).Device, false, 0);
    }
    return plan;
  }

  void Visit(string path, uint? uid, int device, bool system, int depth)
  {
    using var file = Open(path);
    var info = Stat(file);
    if (depth > 256 || info.Device != device || !(info.Directory || info.File) || (info.Mode & 0xc00) != 0)
      throw new IOException($"Refusing to transfer a mount, link, special or set-ID file at {path}.");
    CheckAcl(file, path);
    if (info.Directory)
    {
      foreach (var child in Directory.EnumerateFileSystemEntries(path))
      {
        var name = Path.GetFileName(child);
        Visit(child, uid, device, system || depth == 0 && name.Equals("_system", StringComparison.OrdinalIgnoreCase), depth + 1);
      }
    }
    // Only the two privacy boundaries require 0700. Files inside them can retain their initial modes.
    var privateRoot = depth == 0 || depth == 1 && system;
    if (info.Owner == uid && (!privateRoot || File.GetUnixFileMode(file) == SystemDatabase.OwnerOnly))
      return;
    if (system)
      SystemAccess = true;
    else
      DataAccess = true;
    changes.Add((path, info));
  }

  public void Apply(uint uid)
  {
    // Children first. The credential directory and data root are handed over last.
    var count = 0;
    try
    {
      foreach (var (path, before) in changes)
      {
        using var file = Open(path);
        var current = Stat(file);
        if (!current.Same(before) || current.Mode != before.Mode || current.Owner != before.Owner ||
            current.Group != before.Group || current.Links != before.Links)
          throw new IOException($"The data changed during installation. Check {path}.");
        CheckAcl(file, path);
        count++;
        MakePrivate(file, uid, current.Directory);
      }
    }
    catch
    {
      string failure = null;
      while (count > 0)
      {
        var (path, before) = changes[--count];
        try
        {
          Restore(path, before);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
          failure ??= path;
        }
      }
      if (failure != null)
        throw new IOException($"Could not restore all permissions. Review the data root, including {failure}.");
      throw;
    }
  }

  public static void CheckPurge(ServiceUnit unit)
  {
    if (!unit.Root.IsInitialized || !Directory.Exists(unit.Root.Databases) || MacOSAccount.Find(unit.User) is not { } uid)
      throw new IOException("Refusing to erase an unrecognized data directory.");
    var review = Review(unit, uid);
    if (review.DataAccess || review.SystemAccess)
      throw new IOException($"Refusing to erase data that is not private to {unit.User}.");
  }
}
