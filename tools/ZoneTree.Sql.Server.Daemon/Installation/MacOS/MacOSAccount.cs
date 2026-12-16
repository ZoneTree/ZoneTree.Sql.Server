using System.Runtime.Versioning;
using static ZoneTree.Sql.Server.Daemon.MacOSCommand;

namespace ZoneTree.Sql.Server.Daemon;

[SupportedOSPlatform("macos")]
static class MacOSAccount
{
  const string Dscl = "/usr/bin/dscl";
  const string User = LaunchDaemon.Account;
  const string Record = "/Users/" + User;

  static Dictionary<string, int> Users()
  {
    var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    foreach (var line in Run(Dscl, ".", "-list", "/Users", "UniqueID").Split('\n'))
    {
      var index = line.LastIndexOfAny([' ', '\t']);
      if (index >= 0 && int.TryParse(line.AsSpan(index + 1), out var id))
        result[line[..index].TrimEnd()] = id;
    }
    if (!result.TryGetValue("root", out var root) || root != 0)
      throw new IOException("Cannot read the local macOS user directory.");
    return result;
  }

  public static uint? Find(string user)
  {
    if (user != User)
    {
      if (string.IsNullOrWhiteSpace(user) || user[0] is '-' or '#' || user.Any(char.IsControl))
        throw new ArgumentException("Supply the short name of a non-root macOS account.");
      var (exit, value) = Execute("/usr/bin/id", ["-u", user], check: false);
      if (exit != 0 || !uint.TryParse(value, out var uid) || uid == 0)
        throw new ArgumentException($"Choose an existing non-root macOS account for --service-user. Cannot use {user}.");
      return uid;
    }
    var users = Users();
    var (code, actual) = Execute("/usr/bin/id", ["-u", User], check: false);
    if (!users.TryGetValue(User, out var id) && code != 0)
      return null;
    if (code != 0 || id is < 400 or > 499 || actual != id.ToString() || users.Values.Count(x => x == id) != 1 ||
        Run(Dscl, ".", "-read", Record, "UserShell") != "UserShell: /usr/bin/false" ||
        Run(Dscl, ".", "-read", Record, "NFSHomeDirectory") != "NFSHomeDirectory: /var/empty" ||
        Run("/usr/bin/id", "-g", User) != "1" || Run("/usr/bin/id", "-G", User).Split(' ').Any(g => g is "0" or "80"))
      throw new IOException($"The existing {User} is not the dedicated ztsqld service account.");
    return (uint)id;
  }

  public static uint Ensure(string user)
  {
    if (Find(user) is { } uid)
      return uid;
    var users = Users();
    var id = Enumerable.Range(400, 100).FirstOrDefault(candidate =>
        !users.ContainsValue(candidate) && Execute("/usr/bin/id", ["-u", candidate.ToString()], check: false).Code != 0);
    if (id == 0)
      throw new IOException("No free local service user ID in the range 400–499.");
    void Set(string key, string value) => Run(Dscl, ".", "-create", Record, key, value);
    Run(Dscl, ".", "-create", Record);
    try
    {
      Set("UserShell", "/usr/bin/false");
      Set("NFSHomeDirectory", "/var/empty");
      Set("RealName", "ZoneTree.Sql Server");
      Set("Password", "*");
      Set("IsHidden", "1");
      Set("PrimaryGroupID", "1"); // daemon
      Set("UniqueID", id.ToString());
    }
    catch
    {
      Run(Dscl, ".", "-delete", Record);
      throw;
    }
    return Find(user) ?? throw new IOException($"Cannot resolve the new {User} account.");
  }
}
