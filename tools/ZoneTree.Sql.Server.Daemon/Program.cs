using System.Runtime.InteropServices;
using ZoneTree.Sql.Server.Daemon;

if (OperatingSystem.IsWindows() && args is ["--windows-service", "--data", var data])
  return WindowsService.Dispatch(data);

// Only run intercepts interrupts. Ctrl+C at a password prompt still aborts the command.
if (Cli.CommandOf(args) != "run" && !(OperatingSystem.IsMacOS() && args is ["--launchd", "--data", _]))
  return await Cli.RunAsync(args, Environment.GetEnvironmentVariable, default);

using var stop = new CancellationTokenSource();
if (OperatingSystem.IsWindows())
{
  Console.CancelKeyPress += Cancel;
  try
  {
    return await Cli.RunAsync(args, Environment.GetEnvironmentVariable, stop.Token);
  }
  finally
  {
    Console.CancelKeyPress -= Cancel;
  }
}

using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
if (OperatingSystem.IsMacOS() && args is ["--launchd", "--data", var macData])
  return await MacOSService.RunAsync(macData, stop.Token);
return await Cli.RunAsync(args, Environment.GetEnvironmentVariable, stop.Token);

void Stop(PosixSignalContext context)
{
  context.Cancel = true;
  stop.Cancel();
}

void Cancel(object sender, ConsoleCancelEventArgs e)
{
  e.Cancel = true;
  stop.Cancel();
}
