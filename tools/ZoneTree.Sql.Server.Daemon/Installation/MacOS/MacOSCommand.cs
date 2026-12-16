using System.Diagnostics;
using System.Runtime.Versioning;

namespace ZoneTree.Sql.Server.Daemon;

[SupportedOSPlatform("macos")]
static class MacOSCommand
{
  public static string Run(string tool, params string[] args) => Execute(tool, args).Output;

  public static void AsService(string[] args, string input = null, bool stream = false) =>
      Execute("/usr/bin/sudo", ["-n", "-u", LaunchDaemon.Account, "--", .. args], input, stream);

  public static (int Code, string Output) Execute(string tool, string[] args, string input = null, bool stream = false,
      bool check = true)
  {
    var start = new ProcessStartInfo(tool)
    {
      UseShellExecute = false,
      WorkingDirectory = "/",
      RedirectStandardInput = true,
      RedirectStandardOutput = !stream,
      RedirectStandardError = !stream
    };
    start.Environment.Clear();
    start.Environment["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin";
    start.Environment["LANG"] = "en_US.UTF-8";
    foreach (var arg in args)
      start.ArgumentList.Add(arg);
    using var process = Process.Start(start);
    var output = stream ? null : process.StandardOutput.ReadToEndAsync();
    var error = stream ? null : process.StandardError.ReadToEndAsync();
    using (var stdin = process.StandardInput)
      if (input != null)
        stdin.WriteLine(input);
    process.WaitForExit();
    var result = output?.GetAwaiter().GetResult().Trim();
    var message = error?.GetAwaiter().GetResult().Trim();
    if (check && process.ExitCode != 0)
      throw new IOException($"{tool} {args[0]} failed ({process.ExitCode}). {(string.IsNullOrEmpty(message) ? result : message)}");
    return (process.ExitCode, result);
  }
}
