namespace ZoneTree.Sql.Server.Fuzz;

/// <summary>
/// Bugs of ZoneTree.Sql the fuzzer finds, which the server can only report: the engine throws an exception it does
/// not mean to, and the server answers with an Internal error, as it does for any unexpected exception. A response
/// whose Internal error comes from one of these, by the exception's type and the engine's method that threw it, is
/// counted under the bug's name instead of failing the run. Anything else Internal fails it.
/// </summary>
static class KnownBugs
{
  // None now: the bugs the long runs met are fixed in ZoneTree.Sql (its commits d6e3db0 to 7958235). A bug found
  // later goes here, by its exception's type and the method that threw it, until it is fixed.
  static readonly (string Name, Func<Exception, string, bool> Matches)[] Library = [];

  /// <summary>The known bug the frame's last unexpected exception is, or null.</summary>
  public static string Find(Unexpected.Witness witness) => witness?.Exception == null ? null : Match(witness.Exception, witness.Site);

  static string Match(Exception exception, string site)
  {
    foreach (var (name, matches) in Library)
    {
      if (matches(exception, site))
        return name;
    }
    return null;
  }

  // Over sockets the server runs a frame on its own threads, where no witness of the frame's goes: each known bug the
  // server meets is kept by the Internal error message it makes, and taken once by the response that carries it.
  static readonly Dictionary<string, Queue<string>> thrown = [];

  /// <summary>Notes an unexpected exception the server met, when it is a known bug.</summary>
  public static void Thrown(Exception exception, string site)
  {
    if (Match(exception, site) is not { } name)
      return;
    var message = $"an Internal error: {exception.GetType().Name}: {exception.Message}";
    lock (thrown)
    {
      if (!thrown.TryGetValue(message, out var names))
        thrown[message] = names = new Queue<string>();
      if (names.Count < 10_000)
        names.Enqueue(name);
    }
  }

  /// <summary>The known bug an Internal error over a socket is: one the server met and no response has carried yet.</summary>
  public static string Take(string violation)
  {
    lock (thrown)
      return thrown.TryGetValue(violation, out var names) && names.TryDequeue(out var name) ? name : null;
  }
}
