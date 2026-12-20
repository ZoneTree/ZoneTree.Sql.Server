namespace ZoneTree.Sql.Server.Daemon;

/// <summary>
/// Plain structured lines on standard output, one per event: the UTC time, the level, then the message, with
/// <c>key=value</c> pairs where they help. A service manager (journald, Docker) keeps them. A line that cannot be
/// written is lost, as when a disk is full: what it tells of has happened, and must not fail for it.
/// </summary>
static class Log
{
  static readonly Lock Sync = new();
  static readonly AsyncLocal<CliTerminal> foreground = new();

  /// <summary>Only a foreground run gets the terminal layout. Service and redirected logs stay structured.</summary>
  public static CliTerminal Terminal { get => foreground.Value; set => foreground.Value = value; }

  /// <summary>Where lines go; standard output unless a test captures them.</summary>
  public static TextWriter Output { get; set; } = Console.Out;

  public static void Info(string message) => Write("info", message);

  public static void Warn(string message) => Write("warn", message);

  public static void Error(string message) => Write("error", message);

  static void Write(string level, string message)
  {
    lock (Sync)
    {
      try
      {
        if (Terminal is { } ui)
        {
          ui.Event(level, message);
          return;
        }
        Output.WriteLine($"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {level,-5} {message}");
        Output.Flush();
      }
      catch (IOException)
      {
      }
    }
  }
}
