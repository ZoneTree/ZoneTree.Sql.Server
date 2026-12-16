using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>launchd knows when it created a process. These locks also tell the CLI when SQL is ready and
/// when the last checkpoint has finished. The kernel releases both locks on a crash.</summary>
[SupportedOSPlatform("macos")]
static partial class MacOSService
{
  [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
  private static partial int Flock(SafeFileHandle fd, int operation);

  [LibraryImport("libc", EntryPoint = "geteuid")]
  public static partial uint UserId();

  public static bool Held(string path)
  {
    using var file = MacOSFiles.Open(path, optional: true);
    if (file == null || Flock(file, 1 | 4) == 0) // LOCK_SH | LOCK_NB
      return false;
    if (Marshal.GetLastPInvokeError() == 35) // EWOULDBLOCK
      return true;
    throw new IOException($"Cannot check {path}. {Marshal.GetLastPInvokeErrorMessage()}");
  }

  static SafeFileHandle Hold(string path)
  {
    var fd = MacOSFiles.Open(path, writable: true);
    // A concurrent status probe may briefly hold a shared lock.
    for (int retry = 0; retry < 10; retry++)
    {
      if (Flock(fd, 2 | 4) == 0) // LOCK_EX | LOCK_NB
        return fd;
      if (Marshal.GetLastPInvokeError() != 35)
        break;
      Thread.Sleep(10);
    }
    fd.Dispose();
    throw new IOException($"Cannot claim {path}. Check for another running service.");
  }

  public static async Task<int> RunAsync(LaunchDaemon job, string data, CancellationToken stop)
  {
    var previous = Log.Output;
    SafeFileHandle ready = null;
    try
    {
      if (UserId() == 0 || UserId() != MacOSFiles.StatOwner(job.Running))
        throw new IOException("Run the service as its configured launchd user.");
      using var running = Hold(job.Running);
      RandomAccess.Write(running, BitConverter.GetBytes(Environment.ProcessId), 0);
      using var log = new MacOSLog(job.LogFile);
      Log.Output = log;
      try
      {
        using var stopping = stop.Register(() => Interlocked.Exchange(ref ready, null)?.Dispose());
        return await Cli.RunAsync(["run", "--data", data], Environment.GetEnvironmentVariable, stop, _ =>
        {
          ready = Hold(job.Ready);
          if (stop.IsCancellationRequested)
            Interlocked.Exchange(ref ready, null)?.Dispose();
        });
      }
      finally
      {
        ready?.Dispose();
        Log.Output = previous;
      }
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      Console.Error.WriteLine(e.Message);
      return 1;
    }
  }
}

/// <summary>Keep the current log and one previous generation. Log serializes calls to WriteLine.</summary>
sealed class MacOSLog(string path, long limit = 16 * 1024 * 1024) : TextWriter
{
  StreamWriter writer;
  public override Encoding Encoding => Encoding.UTF8;

  public override void WriteLine(string line)
  {
    try
    {
      writer ??= File.AppendText(path);
      if (writer.BaseStream.Position >= limit)
      {
        writer.Dispose();
        writer = null;
        File.Move(path, path + ".1", overwrite: true);
        writer = File.AppendText(path);
      }
      writer.WriteLine(line);
      writer.Flush();
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      // A full log volume must not prevent a database checkpoint.
      Console.Error.WriteLine(e.Message);
    }
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing)
      writer?.Dispose();
    base.Dispose(disposing);
  }
}
