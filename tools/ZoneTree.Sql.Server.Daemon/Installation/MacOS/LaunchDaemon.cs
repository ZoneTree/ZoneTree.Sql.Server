using System.Xml;
using System.Xml.Linq;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Both registrations describe the same job. Only the automatic one is discovered at boot.</summary>
sealed class LaunchDaemon(ServiceInstance instance)
{
  public const string Prefix = "dev.zonetree.ztsqld.";
  public const string Marker = " Managed by ztsqld install ";
  public const string Root = "/Library/Application Support/ZoneTree";
  public const string LogRoot = "/Library/Logs/ZoneTree";
  public const string AutoRoot = "/Library/LaunchDaemons";
  public string Label => instance.Label;
  public const string Account = "_ztsqld";
  public string Home => Root + "/" + instance.Name;
  public string DefaultBin => Home + "/bin";
  public string DefaultData => Home + "/data";
  public string LogDirectory => LogRoot + "/" + instance.Name;
  public string LogFile => LogDirectory + "/ztsqld.log";
  public string Automatic => AutoRoot + "/" + Label + ".plist";
  public string Manual => Root + "/" + Label + ".plist";
  public string Running => Home + "/running.lock";
  public string Ready => Home + "/ready.lock";
  /// <summary>Marks a job ztsqld disable blocked with launchctl disable, whose state is not read from launchctl's text.</summary>
  public string Disabled => Home + "/disabled";
  public const int ExitTimeout = 120;

  public static string DirectoryPath(string value)
  {
    if (!value.StartsWith('/') || value.TrimEnd('/').Length == 0 || value.Any(char.IsControl) ||
        value.Split('/').Any(part => part is "." or ".." || part.EndsWith(' ')))
      throw new ArgumentException("Choose an absolute, persistent macOS path without . or .. components.");
    return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
  }

  public void Validate(ServiceUnit unit)
  {
    // Conservatively reject aliases even on a case-sensitive volume.
    static bool Within(string path, string parent) =>
        (path.Normalize() + "/").StartsWith(parent.Normalize() + "/", StringComparison.OrdinalIgnoreCase);
    var data = unit.Data;
    if (string.IsNullOrWhiteSpace(unit.User) || unit.User is "root" || unit.User[0] is '-' or '#' || unit.User.Any(char.IsControl))
      throw new ArgumentException("Supply the short name of a non-root macOS account.");
    if (unit.Instance != instance || unit.BinDir != DirectoryPath(unit.BinDir) || data != DirectoryPath(data) ||
        Within(data, unit.BinDir) || Within(unit.BinDir, data) || Within(Home, data) ||
        Within(LogRoot, data) || Within(data, LogRoot) || Within(unit.BinDir, LogRoot) ||
        Within(data, "/Library/LaunchDaemons") || Within(Automatic, data))
      throw new ArgumentException("Keep the service binary, data, logs and launchd registration in separate directories.");
    foreach (var path in new[] { data, unit.BinDir })
      if (new[] { "/System", "/dev", "/tmp", "/private/tmp", "/private/var/tmp", "/private/var/run" }.Any(p => Within(path, p)))
        throw new ArgumentException($"Choose a persistent directory outside {path}.");
  }

  public string Render(ServiceUnit unit)
  {
    Validate(unit);
    // KeepAlive on failure also implies a launch at bootstrap. An administrator drain exits successfully.
    var keys = new XElement("dict");
    void Set(string key, XElement value) => keys.Add(new XElement("key", key), value);
    static XElement Text(string value) => new("string", value);
    Set("Label", Text(Label));
    Set("ProgramArguments", new XElement("array", Text(unit.Executable), Text("--launchd"), Text("--name"), Text(instance.Name), Text("--data"), Text(unit.Data)));
    Set("UserName", Text(unit.User));
    Set("WorkingDirectory", Text(unit.Data));
    Set("RunAtLoad", new XElement("true"));
    Set("KeepAlive", new XElement("dict", new XElement("key", "SuccessfulExit"), new XElement("false")));
    Set("ThrottleInterval", new XElement("integer", 10));
    Set("ExitTimeOut", new XElement("integer", ExitTimeout));
    Set("Umask", new XElement("integer", 63)); // 0077
    Set("SoftResourceLimits", new XElement("dict", new XElement("key", "NumberOfFiles"), new XElement("integer", 65536)));
    return new XElement("plist", new XAttribute("version", "1.0"), new XComment(Marker), keys)
        .ToString(SaveOptions.DisableFormatting) + "\n";
  }

  public ServiceUnit Parse(string text)
  {
    try
    {
      using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
      {
        DtdProcessing = DtdProcessing.Prohibit,
        MaxCharactersInDocument = 65536
      });
      var dict = XElement.Load(reader).Element("dict");
      var user = dict?.Elements("key").FirstOrDefault(k => k.Value == "UserName")?.ElementsAfterSelf().FirstOrDefault()?.Value;
      var args = dict?.Element("array")?.Elements("string").Select(x => x.Value).ToArray();
      if (args is [var executable, "--launchd", "--name", var name, "--data", var data] && name == instance.Name && executable.StartsWith('/'))
      {
        var unit = new ServiceUnit(instance, Path.GetDirectoryName(executable), data, user);
        if (Render(unit) == text)
          return unit;
      }
    }
    catch (XmlException) { }
    catch (ArgumentException) { }
    throw new IOException($"Refusing to manage a manual or edited {Label} property list.");
  }
}
