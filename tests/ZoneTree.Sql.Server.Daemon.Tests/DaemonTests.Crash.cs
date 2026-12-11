using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Daemon.Tests;

/// <summary>ztsqld killed while it commits.</summary>
public sealed partial class DaemonTests
{
  const int CrashAccounts = 8;
  const long CrashOpening = 1_000_000;

  /// <summary>
  /// ztsqld killed with SIGKILL while clients transfer between accounts, then started again, round after round:
  /// every acknowledged transfer is there (synchronous normal keeps each returned commit through a process crash),
  /// every transfer there was made, and each applied whole or not at all. ZTSQL_CRASH_ROUNDS sets the rounds, and
  /// ZTSQL_CRASH_SEED the seed.
  /// </summary>
  [Test]
  public async Task AKilledDaemonKeepsEveryAcknowledgedCommit()
  {
    if (OperatingSystem.IsWindows())
    {
      Assert.Ignore("SIGKILL is a POSIX signal.");
      return;
    }
    var rounds = int.TryParse(System.Environment.GetEnvironmentVariable("ZTSQL_CRASH_ROUNDS"), CultureInfo.InvariantCulture, out var r) ? r : 3;
    var seed = int.TryParse(System.Environment.GetEnvironmentVariable("ZTSQL_CRASH_SEED"), CultureInfo.InvariantCulture, out var s) ? s : System.Environment.TickCount;
    TestContext.Out.WriteLine($"seed {seed}, {rounds} rounds");
    var random = new Random(seed);
    Assert.That(await Init(), Is.Zero);
    var acknowledged = new ConcurrentBag<string>();
    var uncertain = new ConcurrentBag<string>();
    for (var round = 0; round <= rounds; ++round)
    {
      var (process, output) = await StartProcessAsync();
      using (process)
      {
        if (round == 0)
        {
          await using var admin = await Connect(Admin, AdminPassword);
          await admin.Admin.CreateDatabaseAsync("bank");
          await using var setup = await admin.OpenSessionAsync("bank");
          await setup.ExecuteAsync("CREATE TABLE accounts (id INTEGER PRIMARY KEY, balance INTEGER NOT NULL)");
          await setup.ExecuteAsync("CREATE TABLE ledger (id TEXT PRIMARY KEY, source INTEGER NOT NULL, target INTEGER NOT NULL, amount INTEGER NOT NULL)");
          for (var i = 0; i < CrashAccounts; ++i)
            await setup.ExecuteAsync("INSERT INTO accounts VALUES (?1, ?2)", i, CrashOpening);
        }
        else
        {
          await CheckBankAsync(acknowledged, uncertain, output);
        }
        if (round == rounds)
        {
          process.Kill();
          await process.WaitForExitAsync();
          break;
        }

        using var stop = new CancellationTokenSource();
        var workers = new Task[4];
        for (var w = 0; w < workers.Length; ++w)
        {
          var worker = new Random(random.Next());
          workers[w] = Task.Run(() => TransferUntilAsync(worker, acknowledged, uncertain, stop.Token));
        }
        await Task.Delay(random.Next(300, 1500));
        // SIGKILL, in the middle of commits.
        process.Kill();
        await process.WaitForExitAsync();
        stop.Cancel();
        await Task.WhenAll(workers);
        TestContext.Out.WriteLine($"round {round}: acknowledged {acknowledged.Count}, uncertain {uncertain.Count}");
      }
    }
    Assert.That(acknowledged.Count, Is.GreaterThan(50), "The rounds did work.");
  }

  /// <summary>Starts ztsqld as a process of its own on the test's Unix socket; returns once it is ready.</summary>
  async Task<(Process Process, StringBuilder Output)> StartProcessAsync()
  {
    var start = new ProcessStartInfo(System.Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var arg in new[] { Path.Combine(AppContext.BaseDirectory, "ztsqld.dll"), "run", "--data", root, "--listen", "unix:" + socket })
      start.ArgumentList.Add(arg);
    var process = Process.Start(start);
    var output = new StringBuilder();
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    process.OutputDataReceived += (_, e) =>
    {
      if (e.Data == null)
        return;
      lock (output)
        output.AppendLine(e.Data);
      if (e.Data.Contains(" ready ", StringComparison.Ordinal))
        ready.TrySetResult();
    };
    process.ErrorDataReceived += (_, e) =>
    {
      if (e.Data == null)
        return;
      lock (output)
        output.AppendLine(e.Data);
    };
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    try
    {
      await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
    catch (TimeoutException)
    {
      process.Kill();
      Assert.Fail($"ztsqld did not get ready: {output}");
    }
    return (process, output);
  }

  /// <summary>Transfers until stopped; a lost connection, as when the daemon dies, leaves the transfer's outcome unknown.</summary>
  async Task TransferUntilAsync(Random random, ConcurrentBag<string> acknowledged, ConcurrentBag<string> uncertain, CancellationToken stop)
  {
    while (!stop.IsCancellationRequested)
    {
      ZoneTreeSqlClient client = null;
      try
      {
        client = await Connect(Admin, AdminPassword);
        var session = await client.OpenSessionAsync("bank");
        var batch = session.CreateBatch();
        batch.Atomic = true;
        var insert = batch.Add("INSERT INTO ledger VALUES (?1, ?2, ?3, ?4)");
        var debit = batch.Add("UPDATE accounts SET balance = balance - ?1 WHERE id = ?2");
        var credit = batch.Add("UPDATE accounts SET balance = balance + ?1 WHERE id = ?2");
        while (!stop.IsCancellationRequested)
        {
          var id = Guid.NewGuid().ToString("N");
          var source = random.Next(CrashAccounts);
          var target = (source + 1 + random.Next(CrashAccounts - 1)) % CrashAccounts;
          var amount = random.Next(1, 1000);
          insert.Bind(1, id);
          insert.Bind(2, source);
          insert.Bind(3, target);
          insert.Bind(4, amount);
          debit.Bind(1, amount);
          debit.Bind(2, source);
          credit.Bind(1, amount);
          credit.Bind(2, target);
          try
          {
            await batch.ExecuteAsync();
          }
          catch (ZoneTreeSqlException)
          {
            uncertain.Add(id);
            throw;
          }
          acknowledged.Add(id);
        }
      }
      catch (ZoneTreeSqlException)
      {
        // The daemon is gone: wait for the round to end.
        await Task.Delay(20, CancellationToken.None);
      }
      finally
      {
        if (client != null)
          await client.DisposeAsync();
      }
    }
  }

  /// <summary>The bank after a crash: nothing acknowledged lost, nothing unmade there, every transfer whole.</summary>
  async Task CheckBankAsync(ConcurrentBag<string> acknowledged, ConcurrentBag<string> uncertain, StringBuilder output)
  {
    await using var client = await Connect(Admin, AdminPassword);
    await using var session = await client.OpenSessionAsync("bank");
    var ledger = new Dictionary<string, (long Source, long Target, long Amount)>();
    var rows = session.Prepare("SELECT id, source, target, amount FROM ledger");
    while (await rows.StepAsync())
      ledger.Add(rows.GetString(0), (rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3)));
    await rows.DisposeAsync();
    var balances = new long[CrashAccounts];
    var accounts = session.Prepare("SELECT id, balance FROM accounts");
    while (await accounts.StepAsync())
      balances[accounts.GetInt64(0)] = accounts.GetInt64(1);
    await accounts.DisposeAsync();

    var made = acknowledged.Concat(uncertain).ToHashSet();
    Assert.That(acknowledged.Where(id => !ledger.ContainsKey(id)), Is.Empty, $"Acknowledged transfers lost. {output}");
    Assert.That(ledger.Keys.Where(id => !made.Contains(id)), Is.Empty, "Transfers no one made.");
    Assert.That(balances.Sum(), Is.EqualTo(CrashAccounts * CrashOpening));
    var expected = Enumerable.Repeat(CrashOpening, CrashAccounts).ToArray();
    foreach (var (source, target, amount) in ledger.Values)
    {
      expected[source] -= amount;
      expected[target] += amount;
    }
    Assert.That(balances, Is.EqualTo(expected));
  }
}
