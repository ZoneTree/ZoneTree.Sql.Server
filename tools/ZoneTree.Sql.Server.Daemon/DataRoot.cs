namespace ZoneTree.Sql.Server.Daemon;

/// <summary>
/// The daemon's data root:
/// <code>
/// databases/&lt;name&gt;        a database in a directory
/// databases/&lt;name&gt;.ztdb   a database in one file
/// backups/&lt;name&gt;[.ztdb]    backups, which open as databases
/// _system/               users and their roles (a ZoneTree.Sql database)
/// temp/                  where single-file databases spill
/// ztsqld.json            the configuration init writes
/// </code>
/// </summary>
sealed class DataRoot(string path)
{
  /// <summary>The extension of a database in one file.</summary>
  public const string FileExtension = ".ztdb";

  public string Path { get; } = System.IO.Path.GetFullPath(path);

  public string Databases => System.IO.Path.Combine(Path, "databases");

  public string SystemDatabase => System.IO.Path.Combine(Path, "_system");

  public string Temp => System.IO.Path.Combine(Path, "temp");

  public string Backups => System.IO.Path.Combine(Path, "backups");

  public string ConfigFile => System.IO.Path.Combine(Path, "ztsqld.json");

  /// <summary>True once <c>ztsqld init</c> made the root: it has its <c>_system</c> database.</summary>
  public bool IsInitialized => Directory.Exists(SystemDatabase);

  // Win32 also reserves device names with extensions. A trailing dot can alias a different database.
  internal static bool ReservedWindowsName(string name)
  {
    var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
    return name.EndsWith('.') || stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
        stem.Length == 4 && stem[..3] is "COM" or "LPT" && stem[3] is >= '1' and <= '9' or '¹' or '²' or '³';
  }

  /// <summary>Where a database of a name lives.</summary>
  public string PathOf(string name, bool singleFile) =>
      System.IO.Path.Combine(Databases, singleFile ? name + FileExtension : name);

  /// <summary>True when something on disk already takes the name, in either form, compared without regard to case.</summary>
  public bool Takes(string name)
  {
    if (!Directory.Exists(Databases))
      return false;
    foreach (var entry in Directory.EnumerateFileSystemEntries(Databases))
    {
      var file = System.IO.Path.GetFileName(entry);
      if (string.Equals(file, name, StringComparison.OrdinalIgnoreCase)
          || string.Equals(file, name + FileExtension, StringComparison.OrdinalIgnoreCase))
      {
        return true;
      }
    }
    return false;
  }

  /// <summary>What may be a database on disk (<see cref="HoldsDatabase"/>): every directory, and every <c>.ztdb</c> file, under <c>databases/</c>.</summary>
  public IEnumerable<(string Name, string Path, bool SingleFile)> Scan()
  {
    if (!Directory.Exists(Databases))
      yield break;
    foreach (var directory in Directory.EnumerateDirectories(Databases).Order(StringComparer.Ordinal))
      yield return (System.IO.Path.GetFileName(directory), directory, false);
    foreach (var file in Directory.EnumerateFiles(Databases, "*" + FileExtension).Order(StringComparer.Ordinal))
      yield return (System.IO.Path.GetFileNameWithoutExtension(file), file, true);
  }

  /// <summary>
  /// Whether a directory or file of <see cref="Scan"/> holds a database: a directory by the file ZoneTree itself goes
  /// by to open a tree rather than create one, a file by having content. Anything else would open as a new, empty one.
  /// </summary>
  public static bool HoldsDatabase(string path, bool singleFile) =>
      singleFile ? new FileInfo(path).Length > 0 : File.Exists(System.IO.Path.Combine(path, "data", "0.json"));

  /// <summary>
  /// Where the database of a name is on disk, compared without regard to case; a null path when it has no files. Two
  /// of them, such as a directory and a file, are an error: neither is opened or deleted for the other.
  /// </summary>
  public (string Path, bool SingleFile) Find(string name)
  {
    (string Path, bool SingleFile) found = default;
    foreach (var (other, path, singleFile) in Scan())
    {
      if (!string.Equals(other, name, StringComparison.OrdinalIgnoreCase) || !HoldsDatabase(path, singleFile))
        continue;
      if (found.Path != null)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Error, $"Two databases are named '{name}' on disk, {found.Path} and {path}: move one of them away first.");
      found = (path, singleFile);
    }
    return found;
  }

  /// <summary>Opens a database, creating it when it does not exist, with its storage settings, if any.</summary>
  public ZoneTreeSqlDatabase Open(string path, bool singleFile, Action<ZoneTreeSqlOptions> storage = null)
  {
    if (singleFile)
      Directory.CreateDirectory(Temp);
    var options = new ZoneTreeSqlOptions
    {
      DataDirectory = path,
      SingleFile = singleFile,
      // A directory database spills into a temp directory of its own; a file's spills stay in the data root too.
      TempDirectory = singleFile ? Temp : null,
    };
    storage?.Invoke(options);
    return ZoneTreeSqlDatabase.Open(options);
  }

  /// <summary>Deletes what statements of single-file databases spilled before a crash; nothing else uses temp/.</summary>
  public void CleanTemp()
  {
    if (!Directory.Exists(Temp))
      return;
    foreach (var file in Directory.EnumerateFiles(Temp, "*.spill"))
    {
      try
      {
        File.Delete(file);
      }
      catch (IOException)
      {
      }
    }
  }
}
