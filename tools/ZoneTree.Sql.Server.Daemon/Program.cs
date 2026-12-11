using System.Runtime.InteropServices;
using ZoneTree.Sql.Server.Daemon;

// SIGTERM (a service manager's stop) and SIGINT (Ctrl+C) drain a running daemon; it then exits 0. Other commands
// keep the default handling, so Ctrl+C at init's password prompt ends it.
using var stop = new CancellationTokenSource();
PosixSignalRegistration terminate = null, interrupt = null;
if (Cli.CommandOf(args) == "run")
{
  terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
  interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
}
try
{
  return await Cli.RunAsync(args, Environment.GetEnvironmentVariable, stop.Token);
}
finally
{
  terminate?.Dispose();
  interrupt?.Dispose();
}

void Stop(PosixSignalContext context)
{
  // The drain decides when the process ends.
  context.Cancel = true;
  if (!stop.IsCancellationRequested)
    stop.Cancel();
}
