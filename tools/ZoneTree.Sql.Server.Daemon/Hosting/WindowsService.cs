using System.Runtime.Versioning;
using System.ServiceProcess;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>One service per process. SCM sees Running only when the daemon has opened its listeners.</summary>
[SupportedOSPlatform("windows")]
sealed class WindowsService : ServiceBase
{
  readonly string data;
  readonly CancellationTokenSource stop = new();
  Task<int> run;

  WindowsService(ServiceInstance instance, string data)
  {
    this.data = data;
    ServiceName = instance.Id;
    CanShutdown = true;
    AutoLog = false;
  }

  public static int Dispatch(ServiceInstance instance, string data)
  {
    using var service = new WindowsService(instance, data);
    using var log = new WindowsLog(instance);
    Log.Output = log;
    try
    {
      Run(service);
      return service.run == null ? 1 : service.ExitCode;
    }
    catch (Exception e)
    {
      Log.Error(e.Message);
      return 1;
    }
    finally
    {
      service.stop.Dispose();
    }
  }

  protected override void OnStart(string[] args)
  {
    RequestAdditionalTime(TimeSpan.FromMinutes(2));
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    run = Cli.RunAsync(["run", "--data", data], Environment.GetEnvironmentVariable, stop.Token, _ => ready.TrySetResult());
    Task.WhenAny(run, ready.Task).GetAwaiter().GetResult();
    if (run.IsCompleted)
      throw new IOException($"Server exited before reporting ready (exit {run.GetAwaiter().GetResult()}).");
    _ = StopAfterDrainAsync();
  }

  // An SQL SHUTDOWN ends the daemon independently of SCM. A stop from SCM already waits in OnStop.
  async Task StopAfterDrainAsync()
  {
    try
    {
      ExitCode = await run.ConfigureAwait(false);
    }
    catch (Exception e)
    {
      Log.Error(e.Message);
      ExitCode = 1;
    }
    if (!stop.IsCancellationRequested)
      Stop();
  }

  protected override void OnShutdown() => Stop();

  protected override void OnStop()
  {
    RequestAdditionalTime(TimeSpan.FromMinutes(2));
    stop.Cancel();
    try
    {
      ExitCode = run.GetAwaiter().GetResult();
    }
    catch (Exception)
    {
      // The completion observer logs the error. Report a failed stop to SCM.
      ExitCode = 1;
    }
  }
}
