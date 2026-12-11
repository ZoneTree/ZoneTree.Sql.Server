namespace ZoneTree.Sql.Server.Daemon;

/// <summary>
/// Plain structured lines on standard output, one per event: the UTC time, the level, then the message, with
/// <c>key=value</c> pairs where they help. A service manager (journald, Docker) keeps them.
/// </summary>
static class Log
{
  static readonly Lock Sync = new();

  /// <summary>Where lines go; standard output unless a test captures them.</summary>
  public static TextWriter Output { get; set; } = Console.Out;

  public static void Info(string message) => Write("info", message);

  public static void Warn(string message) => Write("warn", message);

  public static void Error(string message) => Write("error", message);

  static void Write(string level, string message)
  {
    var line = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {level,-5} {message}";
    lock (Sync)
    {
      Output.WriteLine(line);
      Output.Flush();
    }
  }
}
