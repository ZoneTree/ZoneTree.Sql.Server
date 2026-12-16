using System.Xml;
using System.Xml.Linq;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Both registrations describe the same job. Only the automatic one is discovered at boot.</summary>
static class LaunchDaemon
{
  public const string Label = "dev.zonetree.ztsqld";
  public const string Account = "_ztsqld";
  public const string Home = "/Library/Application Support/ZoneTree";
  public const string DefaultBin = Home + "/bin";
  public const string DefaultData = Home + "/data";
  public const string LogDirectory = "/Library/Logs/ZoneTree";
  public const string LogFile = LogDirectory + "/ztsqld.log";
  public const string Automatic = "/Library/LaunchDaemons/" + Label + ".plist";
  public const string Manual = Home + "/" + Label + ".plist";
  public const string Running = Home + "/running.lock";
  public const string Ready = Home + "/ready.lock";
  public const int ExitTimeout = 120;

  public static string DirectoryPath(string value)
  {
    if (!value.StartsWith('/') || value.TrimEnd('/').Length == 0 || value.Any(char.IsControl) ||
        value.Split('/').Any(part => part is "." or ".." || part.EndsWith(' ')))
      throw new ArgumentException("Choose an absolute, persistent macOS path without . or .. components.");
    return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
  }

  public static void Validate(ServiceUnit unit)
  {
    // Conservatively reject aliases even on a case-sensitive volume.
    static bool Within(string path, string parent) =>
        (path.Normalize() + "/").StartsWith(parent.Normalize() + "/", StringComparison.OrdinalIgnoreCase);
    var data = unit.Data;
    if (unit.User != Account || unit.BinDir != DirectoryPath(unit.BinDir) || data != DirectoryPath(data) ||
        Within(data, unit.BinDir) || Within(unit.BinDir, data) || Within(Home, data) ||
        Within(LogDirectory, data) || Within(data, LogDirectory) || Within(unit.BinDir, LogDirectory) ||
        Within(data, "/Library/LaunchDaemons") || Within(Automatic, data))
      throw new ArgumentException("Keep the service binary, data, logs and launchd registration in separate directories.");
    foreach (var path in new[] { data, unit.BinDir })
      if (new[] { "/System", "/dev", "/tmp", "/private/tmp", "/private/var/tmp", "/private/var/run" }.Any(p => Within(path, p)))
        throw new ArgumentException($"Choose a persistent directory outside {path}.");
  }

  public static string Render(ServiceUnit unit)
  {
    Validate(unit);
    // KeepAlive on failure also implies a launch at bootstrap. An administrator drain exits successfully.
    var keys = new XElement("dict");
    void Set(string key, XElement value) => keys.Add(new XElement("key", key), value);
    static XElement Text(string value) => new("string", value);
    Set("Label", Text(Label));
    Set("ProgramArguments", new XElement("array", Text(unit.Executable), Text("--launchd"), Text("--data"), Text(unit.Data)));
    Set("UserName", Text(Account));
    Set("WorkingDirectory", Text(unit.Data));
    Set("RunAtLoad", new XElement("true"));
    Set("KeepAlive", new XElement("dict", new XElement("key", "SuccessfulExit"), new XElement("false")));
    Set("ThrottleInterval", new XElement("integer", 10));
    Set("ExitTimeOut", new XElement("integer", ExitTimeout));
    Set("Umask", new XElement("integer", 63)); // 0077
    Set("SoftResourceLimits", new XElement("dict", new XElement("key", "NumberOfFiles"), new XElement("integer", 65536)));
    return new XElement("plist", new XAttribute("version", "1.0"), new XComment(" Managed by ztsqld install "), keys)
        .ToString(SaveOptions.DisableFormatting) + "\n";
  }

  public static ServiceUnit Parse(string text)
  {
    try
    {
      using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
      {
        DtdProcessing = DtdProcessing.Prohibit,
        MaxCharactersInDocument = 65536
      });
      var args = XElement.Load(reader).Element("dict")?.Element("array")?.Elements("string").Select(x => x.Value).ToArray();
      if (args is [var executable, "--launchd", "--data", var data] && executable.StartsWith('/'))
      {
        var unit = new ServiceUnit(Path.GetDirectoryName(executable), data, Account);
        if (Render(unit) == text)
          return unit;
      }
    }
    catch (XmlException) { }
    catch (ArgumentException) { }
    throw new IOException($"Refusing to manage a manual or edited {Label} property list.");
  }
}
