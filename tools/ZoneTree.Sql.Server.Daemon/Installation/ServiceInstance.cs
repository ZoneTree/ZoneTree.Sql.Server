namespace ZoneTree.Sql.Server.Daemon;

/// <summary>One portable identifier for a service and its directories.</summary>
sealed record ServiceInstance
{
  public static readonly ServiceInstance Default = new("default");
  public const string Prefix = "ztsqld-";

  public ServiceInstance(string name)
  {
    if (!Valid(name))
      throw new ArgumentException("Use letters A-Z, digits, dots, underscores or hyphens for --name. Start with a letter or digit and avoid reserved device names.");
    Name = name.ToLowerInvariant();
  }

  public static bool Valid(string name) =>
      !string.IsNullOrEmpty(name) && char.IsAsciiLetterOrDigit(name[0]) &&
      name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && !DataRoot.ReservedWindowsName(name);

  public string Name { get; }
  public string Id => Prefix + Name;
  public string UnitName => Id + ".service";
  public string WindowsAccount => @"NT SERVICE\" + Id;
  public string Label => LaunchDaemon.Prefix + Name;
  public string ServiceName => OperatingSystem.IsWindows() ? Id : OperatingSystem.IsMacOS() ? Label : UnitName;
  public string Argument => "--name " + Name;
  public string LinuxBin => "/usr/local/lib/ztsqld/" + Name;
  public string LinuxData => "/var/lib/ztsqld/" + Name;
  public string WindowsBin => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ZoneTree.Sql", Name);
  public string WindowsData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ZoneTree.Sql", Name);
}
