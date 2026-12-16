namespace ZoneTree.Sql.Server.Tests;

/// <summary>Failed logins back off per user name.</summary>
public sealed class LoginBackoffTests
{
  [Test]
  public void TheWaitDoublesUpToItsCap()
  {
    Assert.That(LoginBackoff.Delay(0), Is.EqualTo(TimeSpan.Zero));
    Assert.That(LoginBackoff.Delay(1), Is.EqualTo(LoginBackoff.FirstDelay));
    Assert.That(LoginBackoff.Delay(2), Is.EqualTo(LoginBackoff.FirstDelay * 2));
    Assert.That(LoginBackoff.Delay(3), Is.EqualTo(LoginBackoff.FirstDelay * 4));
    Assert.That(LoginBackoff.Delay(50), Is.EqualTo(LoginBackoff.MaxDelay));
    Assert.That(LoginBackoff.Delay(int.MaxValue), Is.EqualTo(LoginBackoff.MaxDelay));
    Assert.That(LoginBackoff.MaxWait, Is.GreaterThan(LoginBackoff.MaxDelay), "An attempt can always wait one turn.");
  }

  [Test]
  public async Task AttemptsAtOnceTakeTurnsAndThoseTooFarOffFail()
  {
    var backoff = new LoginBackoff();
    Assert.That(backoff.WaitTurnAsync("ada", default).IsCompletedSuccessfully, Is.True, "No failures, no wait.");
    for (var i = 0; i < 10; ++i)
      backoff.Failed("ada");
    // Turns are MaxDelay apart: the attempts within MaxWait wait theirs, the next fails at once, unchecked.
    using var cancel = new CancellationTokenSource();
    var waiting = new List<Task<bool>>();
    var refused = 0;
    for (var i = 0; i < 5; ++i)
    {
      var turn = backoff.WaitTurnAsync("ada", cancel.Token);
      if (turn.IsCompletedSuccessfully && !turn.Result)
        ++refused;
      else
        waiting.Add(turn.AsTask());
    }
    Assert.That(waiting, Has.Count.EqualTo((int)(LoginBackoff.MaxWait / LoginBackoff.MaxDelay)));
    Assert.That(refused, Is.EqualTo(5 - waiting.Count));
    Assert.That(waiting.All(t => !t.IsCompleted), Is.True);
    Assert.That(backoff.WaitTurnAsync("grace", default).IsCompletedSuccessfully, Is.True, "Another name does not wait.");
    cancel.Cancel();
    foreach (var task in waiting)
      Assert.CatchAsync<OperationCanceledException>(async () => await task);

    // A success clears the name.
    backoff.Succeeded("ada");
    var cleared = backoff.WaitTurnAsync("ada", default);
    Assert.That(cleared.IsCompletedSuccessfully && cleared.Result, Is.True);
  }

  [Test]
  public async Task OneFailureMakesTheNextAttemptWaitTheFirstDelay()
  {
    var backoff = new LoginBackoff();
    backoff.Failed("ada");
    var watch = System.Diagnostics.Stopwatch.StartNew();
    Assert.That(await backoff.WaitTurnAsync("ada", default), Is.True);
    Assert.That(watch.Elapsed, Is.GreaterThanOrEqualTo(LoginBackoff.FirstDelay * 0.8));
  }

  [Test]
  public void AFloodOfNamesCostsBoundedMemory()
  {
    var backoff = new LoginBackoff();
    for (var i = 0; i < LoginBackoff.MaxNames; ++i)
      backoff.Failed("flood-" + i);
    // Filling the table can take longer than the first delay. Check which names were kept directly.
    backoff.Failed("late");
    Assert.That(backoff.TrackedNameCount, Is.EqualTo(LoginBackoff.MaxNames));
    backoff.Succeeded("late");
    Assert.That(backoff.TrackedNameCount, Is.EqualTo(LoginBackoff.MaxNames));
    backoff.Succeeded("flood-1");
    Assert.That(backoff.TrackedNameCount, Is.EqualTo(LoginBackoff.MaxNames - 1));
  }
}
