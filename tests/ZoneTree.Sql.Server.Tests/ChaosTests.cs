using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// Transfers between accounts, each an atomic batch with a ledger row of its own, while a proxy cuts connections at
/// random and an administrator kills sessions: no acknowledged transfer is lost, none applies twice or in part, and
/// the server lets go of every session. ZTSQL_CHAOS_SECONDS sets the run's length (a few seconds by default), and
/// ZTSQL_CHAOS_SEED its seed.
/// </summary>
public sealed class ChaosTests
{
  const int Accounts = 16;
  const long Opening = 1_000_000;
  const int Workers = 8;
  const string User = "app";
  const string Password = "app-secret";
  const string Admin = "admin";
  const string AdminPassword = "admin-secret";

  [Test]
  public async Task CutConnectionsAndKilledSessionsLoseNoCommitAndApplyNoneTwice()
  {
    var seconds = double.TryParse(Environment.GetEnvironmentVariable("ZTSQL_CHAOS_SECONDS"), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 4;
    var seed = int.TryParse(Environment.GetEnvironmentVariable("ZTSQL_CHAOS_SEED"), CultureInfo.InvariantCulture, out var given) ? given : Environment.TickCount;
    TestContext.Out.WriteLine($"seed {seed}, {seconds} s");

    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using (var setup = database.OpenSession())
    {
      setup.Execute("CREATE TABLE accounts (id INTEGER PRIMARY KEY, balance INTEGER NOT NULL)");
      setup.Execute("CREATE TABLE ledger (id TEXT PRIMARY KEY, source INTEGER NOT NULL, target INTEGER NOT NULL, amount INTEGER NOT NULL)");
      for (var i = 0; i < Accounts; ++i)
        setup.Execute("INSERT INTO accounts VALUES (?1, ?2)", i, Opening);
    }
    var users = new ZoneTreeSqlUserList();
    users.Set(ZoneTreeSqlServerUser.Create(User, Password, new Dictionary<string, ZoneTreeSqlRole> { ["main"] = ZoneTreeSqlRole.Write }));
    users.Set(ZoneTreeSqlServerUser.Create(Admin, AdminPassword, null, isAdmin: true));
    var options = new ZoneTreeSqlServerOptions { Users = users };
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.Databases["main"] = database;
    await using var server = await ZoneTreeSqlServer.StartAsync(options);
    var direct = (IPEndPoint)server.LocalEndPoints[0];
    await using var proxy = new ChaosProxy(direct, seed);

    var acknowledged = new ConcurrentBag<string>();
    var uncertain = new ConcurrentBag<string>();
    var kills = 0;
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    var workers = new Task[Workers + 1];
    for (var w = 0; w < Workers; ++w)
    {
      var random = new Random(seed + w);
      workers[w] = Task.Run(() => TransferAsync(proxy.Port, random, acknowledged, uncertain, stop.Token));
    }
    workers[Workers] = Task.Run(async () =>
    {
      var random = new Random(seed - 1);
      await using var admin = await Connect(direct.Port, Admin, AdminPassword);
      while (!stop.IsCancellationRequested)
      {
        await Task.Delay(random.Next(10, 60));
        var sessions = await admin.Admin.ListSessionsAsync();
        if (sessions.Count == 0)
          continue;
        try
        {
          await admin.Admin.KillSessionAsync(sessions[random.Next(sessions.Count)].Id);
          Interlocked.Increment(ref kills);
        }
        catch (ZoneTreeSqlException)
        {
          // It ended meanwhile.
        }
      }
    });
    await Task.WhenAll(workers);

    TestContext.Out.WriteLine($"acknowledged {acknowledged.Count}, uncertain {uncertain.Count}, connections cut {proxy.Cuts}, sessions killed {kills}");
    Assert.That(acknowledged.Count, Is.GreaterThan(100), "The run did work.");
    Assert.That(proxy.Cuts + kills, Is.GreaterThan(10), "The run had chaos.");

    await using var check = await Connect(direct.Port, Admin, AdminPassword);
    await using var session = await check.OpenSessionAsync("main");
    var ledger = new Dictionary<string, (long Source, long Target, long Amount)>();
    var rows = session.Prepare("SELECT id, source, target, amount FROM ledger");
    while (await rows.StepAsync())
      ledger.Add(rows.GetString(0), (rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3)));
    await rows.DisposeAsync();
    var balances = new long[Accounts];
    var accounts = session.Prepare("SELECT id, balance FROM accounts");
    while (await accounts.StepAsync())
      balances[accounts.GetInt64(0)] = accounts.GetInt64(1);
    await accounts.DisposeAsync();

    // Money is neither made nor lost: each transfer applied whole or not at all.
    Assert.That(balances.Sum(), Is.EqualTo(Accounts * Opening));
    // Every acknowledged transfer is there; every transfer there was made, acknowledged or not.
    var made = acknowledged.Concat(uncertain).ToHashSet();
    Assert.That(acknowledged.Where(id => !ledger.ContainsKey(id)), Is.Empty, "Acknowledged transfers lost.");
    Assert.That(ledger.Keys.Where(id => !made.Contains(id)), Is.Empty, "Transfers no one made.");
    // Each balance is what its ledger rows say: no update applied twice, or without its ledger row.
    var expected = Enumerable.Repeat(Opening, Accounts).ToArray();
    foreach (var (source, target, amount) in ledger.Values)
    {
      expected[source] -= amount;
      expected[target] += amount;
    }
    Assert.That(balances, Is.EqualTo(expected));

    // The server let go of the sessions of the cut and killed connections.
    await session.DisposeAsync();
    var deadline = DateTime.UtcNow.AddSeconds(10);
    while (server.SessionCount > 0 && DateTime.UtcNow < deadline)
      await Task.Delay(20);
    Assert.That(server.SessionCount, Is.Zero);
  }

  static ValueTask<ZoneTreeSqlClient> Connect(int port, string user, string password) =>
      ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
      {
        Host = "127.0.0.1",
        Port = port,
        User = user,
        Password = password,
        ConnectTimeout = TimeSpan.FromSeconds(5),
      });

  /// <summary>Transfers until stopped, connecting again whenever a connection or its session is lost.</summary>
  static async Task TransferAsync(int port, Random random, ConcurrentBag<string> acknowledged, ConcurrentBag<string> uncertain,
      CancellationToken stop)
  {
    while (!stop.IsCancellationRequested)
    {
      ZoneTreeSqlClient client = null;
      try
      {
        client = await Connect(port, User, Password);
        var session = await client.OpenSessionAsync("main");
        var batch = session.CreateBatch();
        batch.Atomic = true;
        var insert = batch.Add("INSERT INTO ledger VALUES (?1, ?2, ?3, ?4)");
        var debit = batch.Add("UPDATE accounts SET balance = balance - ?1 WHERE id = ?2");
        var credit = batch.Add("UPDATE accounts SET balance = balance + ?1 WHERE id = ?2");
        while (!stop.IsCancellationRequested)
        {
          var id = Guid.NewGuid().ToString("N");
          var source = random.Next(Accounts);
          var target = (source + 1 + random.Next(Accounts - 1)) % Accounts;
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
            // Cut or killed while it ran: it may or may not have committed.
            uncertain.Add(id);
            throw;
          }
          acknowledged.Add(id);
        }
      }
      catch (ZoneTreeSqlException)
      {
        // The connection or the session is gone: a new one.
      }
      finally
      {
        if (client != null)
          await client.DisposeAsync();
      }
    }
  }

  /// <summary>
  /// A TCP proxy to the server that cuts most connections at a random moment: both sockets close at once, in the
  /// middle of whatever crosses them.
  /// </summary>
  sealed class ChaosProxy : IAsyncDisposable
  {
    readonly Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    readonly IPEndPoint target;
    readonly Random random;
    readonly CancellationTokenSource closing = new();
    readonly ConcurrentDictionary<Socket, byte> open = new();
    readonly Task accepting;
    int cuts;

    public ChaosProxy(IPEndPoint target, int seed)
    {
      this.target = target;
      random = new Random(seed);
      listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
      listener.Listen(128);
      accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)listener.LocalEndPoint).Port;

    public int Cuts => Volatile.Read(ref cuts);

    async Task AcceptAsync()
    {
      while (!closing.IsCancellationRequested)
      {
        Socket client;
        try
        {
          client = await listener.AcceptAsync(closing.Token);
        }
        catch (Exception) when (closing.IsCancellationRequested)
        {
          return;
        }
        var server = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
          await server.ConnectAsync(target);
        }
        catch (SocketException)
        {
          client.Dispose();
          server.Dispose();
          continue;
        }
        open[client] = 0;
        open[server] = 0;
        _ = PumpAsync(client, server);
        _ = PumpAsync(server, client);
        int delay;
        bool cut;
        lock (random)
        {
          cut = random.Next(10) < 8;
          delay = random.Next(1, 400);
        }
        if (cut)
        {
          _ = Task.Delay(delay, closing.Token).ContinueWith(_ =>
          {
            if (Close(client) | Close(server))
              Interlocked.Increment(ref cuts);
          }, TaskScheduler.Default);
        }
      }
    }

    async Task PumpAsync(Socket from, Socket to)
    {
      var buffer = new byte[16384];
      try
      {
        while (true)
        {
          var n = await from.ReceiveAsync(buffer, SocketFlags.None);
          if (n == 0)
            break;
          await to.SendAsync(buffer.AsMemory(0, n), SocketFlags.None);
        }
      }
      catch (Exception)
      {
        // The proxy cut the connection, or one end closed it.
      }
      Close(from);
      Close(to);
    }

    bool Close(Socket socket)
    {
      if (!open.TryRemove(socket, out _))
        return false;
      try
      {
        // A reset, not a graceful end: the peer learns of it mid-read.
        socket.LingerState = new LingerOption(true, 0);
      }
      catch (SocketException)
      {
      }
      socket.Dispose();
      return true;
    }

    public async ValueTask DisposeAsync()
    {
      closing.Cancel();
      listener.Dispose();
      await accepting;
      foreach (var socket in open.Keys)
        Close(socket);
    }
  }
}
