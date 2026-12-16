using System.Security.Cryptography;
using System.Text;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>The paths and user that belong to one installation. Read them back only from a unit we own.</summary>
sealed record ServiceUnit(ServiceInstance Instance, string BinDir, string Data, string User)
{
  public const string LinuxUser = "ztsqld";
  const string Marker = "# Managed by ztsqld install ";
  public string InfoPath => Path.Combine(BinDir, "ztsqld.info");
  public string Executable => Path.Combine(BinDir, OperatingSystem.IsWindows() ? "ztsqld.exe" : "ztsqld");
  public DataRoot Root => new(Data);

  public static string DirectoryPath(string value)
  {
    // These are also literal systemd ExecStart arguments and ReadWritePaths entries, never shell text.
    if (!value.StartsWith('/') || value.TrimEnd('/').Length == 0 ||
        value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '_' or '-' or '.')) ||
        value.Split('/').Any(part => part is "." or ".."))
      throw new ArgumentException("Use an absolute directory with letters, digits, /, _, - or . and no .. components.");
    return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
  }

  public static string UserName(string value)
  {
    if (value is "" or "root" || value.Length > 31 || !char.IsAsciiLetterLower(value[0]) ||
        value.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('-' or '_')))
      throw new ArgumentException("Choose a non-root service account starting with a lowercase letter, then a-z, 0-9, - or _ (31 characters max).");
    return value;
  }

  public void Validate()
  {
    if (BinDir != DirectoryPath(BinDir) || Data != DirectoryPath(Data) || User != UserName(User))
      throw new ArgumentException("Invalid service paths or account.");
    if (Data == BinDir || BinDir.StartsWith(Data + "/", StringComparison.Ordinal) ||
        Data.StartsWith(BinDir + "/", StringComparison.Ordinal))
      throw new ArgumentException("Keep the executable outside the data directory.");
  }

  public void CheckDataPath()
  {
    var current = "/";
    foreach (var component in Data.Split('/', StringSplitOptions.RemoveEmptyEntries))
    {
      current = Path.Combine(current, component);
      if (new DirectoryInfo(current).LinkTarget != null)
        throw new IOException($"Refusing to follow the symlink {current} in the data path.");
      if (File.Exists(current))
        throw new IOException($"Expected a directory at {current}.");
      if (!Directory.Exists(current))
        break;
    }
  }

  public string Render()
  {
    Validate();
    using var reader = new StreamReader(typeof(ServiceUnit).Assembly.GetManifestResourceStream("ztsqld.service"));
    var sample = reader.ReadToEnd().ReplaceLineEndings("\n");
    // The installer creates the directory itself. Never ask systemd to change ownership of existing data.
    var body = sample[sample.IndexOf("[Unit]", StringComparison.Ordinal)..]
        .Replace("Description=ZoneTree.Sql server", $"Description=ZoneTree.Sql server ({Instance.Name})")
        .Replace("After=network.target", $"After=network.target\nRequiresMountsFor={Data}")
        .Replace("User=ztsqld\nGroup=ztsqld\n", $"User={User}\n")
        .Replace("ExecStart=/usr/local/bin/ztsqld run --data /var/lib/ztsqld-manual", $"ExecStart={Executable} run --data {Data}")
        .Replace("StateDirectory=ztsqld-manual\nStateDirectoryMode=0750", $"ReadWritePaths={Data}");
    // Keep home directories masked except for the selected data root. A private /tmp would hide host data.
    bool Under(string dir) => Data == dir || Data.StartsWith(dir + "/", StringComparison.Ordinal);
    if (Under("/home") || Under("/root") || Under("/run/user"))
      body = body.Replace("ProtectHome=yes", $"ProtectHome=tmpfs\nBindPaths={Data}");
    if (Under("/tmp") || Under("/var/tmp"))
      body = body.Replace("PrivateTmp=yes", "PrivateTmp=no");
    return $"{Marker}{Fingerprint(body)}\n{body}";
  }

  // Detect local edits even after the sample embedded in a newer release has changed.
  static string Fingerprint(string body) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

  public static ServiceUnit Read(ServiceInstance instance, string file, bool requireManaged = true, bool discovery = false)
  {
    if (new FileInfo(file).LinkTarget != null)
    {
      if (!requireManaged || discovery)
        return null;
      throw new IOException($"Refusing to manage a symlink at {file}.");
    }
    if (!File.Exists(file))
      return null;
    var text = File.ReadAllText(file);
    if (discovery && !text.StartsWith(Marker, StringComparison.Ordinal))
      return null;
    var end = text.IndexOf('\n');
    if (end > Marker.Length && text.StartsWith(Marker, StringComparison.Ordinal) && text[Marker.Length..end] == Fingerprint(text[(end + 1)..]))
    {
      var lines = text.Split('\n');
      string Setting(string key) => lines.FirstOrDefault(line => line.StartsWith(key, StringComparison.Ordinal))?[key.Length..];
      if (Setting("Description=") == $"ZoneTree.Sql server ({instance.Name})" &&
          Setting("ExecStart=")?.Split(' ') is [var binary, "run", "--data", var data] && Setting("User=") is { } user &&
          Path.IsPathFullyQualified(binary) && Path.GetFileName(binary) == "ztsqld")
      {
        var unit = new ServiceUnit(instance, Path.GetDirectoryName(binary), data, user);
        unit.Validate();
        return unit;
      }
    }
    if (!requireManaged)
      return null;
    throw new IOException($"{file} is a manual or edited unit. Back it up and remove it manually before using ztsqld install.");
  }
}
