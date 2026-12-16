using System.Collections.Concurrent;
using System.Diagnostics;

namespace ZoneTree.Sql.Server;

/// <summary>
/// Failed logins back off per user name, known or not, so a password cannot be guessed at the speed of the
/// network. After a failure, each attempt at the name waits its turn before its proof is checked: turns are
/// <see cref="FirstDelay"/> apart after one failure, twice that after two, up to <see cref="MaxDelay"/>; attempts
/// made at once take turns one after another, so many connections guess no faster than one. An attempt whose turn
/// is further off than <see cref="MaxWait"/>, which the handshake's timeout bounds, fails at once without being
/// checked. A success clears the name; a name is forgotten <see cref="Forget"/> after its last failure. At most
/// <see cref="MaxNames"/> names are kept, so a flood of names costs bounded memory.
/// </summary>
sealed class LoginBackoff
{
  internal static readonly TimeSpan FirstDelay = TimeSpan.FromMilliseconds(250);
  internal static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(2);
  internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(3);
  internal static readonly TimeSpan Forget = TimeSpan.FromMinutes(15);
  internal const int MaxNames = 10_000;

  sealed class Failures
  {
    public int Count;
    public long Last;
    // When the next attempt may be checked, a Stopwatch timestamp.
    public long NextTurn;
  }

  readonly ConcurrentDictionary<string, Failures> names = new(StringComparer.Ordinal);

  internal int TrackedNameCount => names.Count;

  /// <summary>
  /// Waits for the name's turn: at once without failures. False when the turn is too far off, and the attempt
  /// fails without being checked.
  /// </summary>
  public ValueTask<bool> WaitTurnAsync(string name, CancellationToken cancellationToken)
  {
    if (names.IsEmpty || !names.TryGetValue(name, out var failures))
      return new ValueTask<bool>(true);
    var now = Stopwatch.GetTimestamp();
    long turn;
    lock (failures)
    {
      if (Stopwatch.GetElapsedTime(failures.Last, now) >= Forget)
      {
        names.TryRemove(KeyValuePair.Create(name, failures));
        return new ValueTask<bool>(true);
      }
      turn = Math.Max(now, failures.NextTurn);
      if (Stopwatch.GetElapsedTime(now, turn) > MaxWait)
        return new ValueTask<bool>(false);
      failures.NextTurn = turn + Ticks(Delay(failures.Count));
    }
    var wait = Stopwatch.GetElapsedTime(now, turn);
    return wait <= TimeSpan.Zero ? new ValueTask<bool>(true) : WaitAsync(wait, cancellationToken);
  }

  static async ValueTask<bool> WaitAsync(TimeSpan wait, CancellationToken cancellationToken)
  {
    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
    return true;
  }

  /// <summary>An attempt at the name failed: the next one waits longer.</summary>
  public void Failed(string name)
  {
    var now = Stopwatch.GetTimestamp();
    if (!names.TryGetValue(name, out var failures))
    {
      if (TrackedNameCount >= MaxNames && !Sweep(now))
        return;
      failures = names.GetOrAdd(name, static _ => new Failures());
    }
    lock (failures)
    {
      if (failures.Count < int.MaxValue)
        ++failures.Count;
      failures.Last = now;
      failures.NextTurn = Math.Max(failures.NextTurn, now + Ticks(Delay(failures.Count)));
    }
  }

  /// <summary>A login of the name succeeded: its failures are cleared.</summary>
  public void Succeeded(string name)
  {
    if (!names.IsEmpty)
      names.TryRemove(name, out _);
  }

  /// <summary>Forgets names whose last failure is old; false when none could go and the table is still full.</summary>
  bool Sweep(long now)
  {
    foreach (var (name, failures) in names)
    {
      if (Stopwatch.GetElapsedTime(Volatile.Read(ref failures.Last), now) >= Forget)
        names.TryRemove(KeyValuePair.Create(name, failures));
    }
    return TrackedNameCount < MaxNames;
  }

  internal static TimeSpan Delay(int failures)
  {
    if (failures <= 0)
      return TimeSpan.Zero;
    var delay = FirstDelay * Math.Pow(2, Math.Min(failures - 1, 16));
    return delay < MaxDelay ? delay : MaxDelay;
  }

  static long Ticks(TimeSpan delay) => (long)(delay.TotalSeconds * Stopwatch.Frequency);
}
