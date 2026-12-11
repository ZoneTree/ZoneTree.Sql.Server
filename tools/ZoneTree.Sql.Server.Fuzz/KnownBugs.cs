namespace ZoneTree.Sql.Server.Fuzz;

/// <summary>
/// Bugs of ZoneTree.Sql the fuzzer finds, which the server can only report: the engine throws an exception it does
/// not mean to, and the server answers with an Internal error, as it does for any unexpected exception. A response
/// whose Internal error comes from one of these, by the exception's type and the engine's method that threw it, is
/// counted under the bug's name instead of failing the run. Anything else Internal fails it.
/// </summary>
static class KnownBugs
{
  static readonly (string Name, Func<Exception, string, bool> Matches)[] Library =
  [
    (
      "ZoneTree.Sql: a statement asked for its columns after a schema change re-plans in the middle of its rows, and its next step runs operators never opened (NullReferenceException)",
      (e, site) => e is NullReferenceException && site.StartsWith("ZoneTree.Sql.Execution.", StringComparison.Ordinal) && site.EndsWith(".NextCore", StringComparison.Ordinal)
    ),
    (
      "ZoneTree.Sql: COMMIT of a transaction whose first DDL statement failed publishes no catalog (NullReferenceException)",
      (e, site) => e is NullReferenceException && site == "ZoneTree.Sql.ZoneTreeSqlDatabase.Publish"
    ),
    (
      "ZoneTree.Sql: the JSON functions read a value that is not TEXT or BLOB as text (ArgumentOutOfRangeException)",
      (e, site) => e is ArgumentOutOfRangeException && site is "ZoneTree.Sql.Types.SqlValue.get_Span" or "ZoneTree.Sql.Expressions.Json.Parse"
    ),
    (
      "ZoneTree.Sql: PRAGMA busy_timeout parses its argument with long.Parse and TimeSpan.FromMilliseconds, unchecked (FormatException, OverflowException, ArgumentOutOfRangeException)",
      (e, site) => e is FormatException or OverflowException or ArgumentOutOfRangeException && site == "ZoneTree.Sql.Execution.Pragmas.Execute"
    ),
  ];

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
