using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;
using System.Text;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>The structured daemon line is the event's insertion string, independent of OS language.</summary>
[SupportedOSPlatform("windows")]
sealed class WindowsLog(ServiceInstance instance) : TextWriter
{
  readonly EventLog events = new("Application", ".", instance.Id);
  public override Encoding Encoding => Encoding.UTF8;

  public override void WriteLine(string line)
  {
    var level = line.AsSpan(line.IndexOf(' ') + 1);
    var type = level.StartsWith("error ", StringComparison.Ordinal) ? EventLogEntryType.Error
        : level.StartsWith("warn ", StringComparison.Ordinal) ? EventLogEntryType.Warning : EventLogEntryType.Information;
    try
    {
      events.WriteEntry(line.Length > 30000 ? line[..30000] : line, type, 1);
    }
    catch (Exception e) when (e is Win32Exception or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException)
    {
      // An unavailable or full event log must not interrupt a transaction or prevent a checkpoint.
      Console.Error.WriteLine(line);
    }
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing)
      events.Dispose();
    base.Dispose(disposing);
  }

  public static void Read(ServiceInstance instance, bool follow)
  {
    long last = 0;
    var initial = true;
    do
    {
      var filter = $"*[System[Provider[@Name='{instance.Id}'] and EventRecordID > {last}]]";
      var query = new EventLogQuery("Application", PathType.LogName, filter) { ReverseDirection = initial };
      using (var reader = new EventLogReader(query))
      {
        var recent = new Stack<string>();
        while (reader.ReadEvent() is { } entry)
        {
          using (entry)
          {
            last = Math.Max(last, entry.RecordId ?? 0);
            var message = entry.Properties.FirstOrDefault()?.Value?.ToString();
            if (!initial)
              Console.WriteLine(message);
            else
            {
              recent.Push(message);
              if (recent.Count == 50)
                break;
            }
          }
        }
        foreach (var line in recent)
          Console.WriteLine(line);
      }
      initial = false;
      if (follow)
        Thread.Sleep(1000);
    } while (follow);
  }
}
