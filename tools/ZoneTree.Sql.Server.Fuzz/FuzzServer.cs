using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using PureGate.Socket.Protocol;
using PureGate.Socket.Security;
using PureGate.Socket.Transport;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server.Fuzz;

/// <summary>
/// The server under test, in this process: loopback TCP and a Unix socket, the in-memory databases main (the tables the
/// fuzzing clients query and change) and control (the control session's), users who log in with SCRAM, and a host that
/// creates and drops in-memory databases for the administration operations.
/// </summary>
sealed class FuzzServer
{
  public const string Password = "fuzz-password";

  /// <summary>The users of the fuzzing connections, by worker: roles of every kind, an administrator, users an administrator removes.</summary>
  public static readonly string[] WorkerUsers = ["writer", "writer", "admin", "reader", "owner", "u0", "writer", "u1", "writer", "u2", "u3"];

  /// <summary>The control session's query and its answer: ctl's rows never change.</summary>
  public const string ControlQuery = "SELECT count(*), sum(id), max(v) FROM ctl";

  public ZoneTreeSqlServer Server { get; private set; }

  public ServerCore Core => Server.Core;

  public ZoneTreeSqlDatabase Main { get; private set; }

  public ZoneTreeSqlDatabase Control { get; private set; }

  public MemoryHost Host { get; private set; }

  public IPEndPoint Tcp { get; private set; }

  public UnixDomainSocketEndPoint Unix { get; private set; }

  public long SlowStatements;

  MeterListener meters;

  public static async Task<FuzzServer> StartAsync(string directory)
  {
    var fuzz = new FuzzServer
    {
      Main = OpenDatabase(),
      Control = OpenDatabase(),
    };
    fuzz.Host = new MemoryHost(fuzz);
    SeedMain(fuzz.Main);
    using (var session = fuzz.Control.OpenSession())
    {
      session.Execute("CREATE TABLE ctl(id INTEGER PRIMARY KEY, v TEXT)");
      for (var i = 1; i <= 100; ++i)
        session.Execute("INSERT INTO ctl(id, v) VALUES (?1, ?2)", i, $"v{i}");
    }
    Dictionary<string, ZoneTreeSqlRole> Roles(ZoneTreeSqlRole role) => new()
    {
      ["main"] = role, ["fz0"] = role, ["fz1"] = role, ["fz2"] = role, ["fz3"] = role,
    };
    fuzz.Host.Set(ZoneTreeSqlServerUser.Create("admin", Password, null, isAdmin: true));
    fuzz.Host.Set(ZoneTreeSqlServerUser.Create("writer", Password, Roles(ZoneTreeSqlRole.Write)));
    fuzz.Host.Set(ZoneTreeSqlServerUser.Create("reader", Password, Roles(ZoneTreeSqlRole.Read)));
    fuzz.Host.Set(ZoneTreeSqlServerUser.Create("owner", Password, Roles(ZoneTreeSqlRole.Owner)));
    fuzz.Host.Set(ZoneTreeSqlServerUser.Create("nobody", Password, null));
    fuzz.Host.Set(ZoneTreeSqlServerUser.Create("control", Password, new Dictionary<string, ZoneTreeSqlRole> { ["control"] = ZoneTreeSqlRole.Write }));
    for (var i = 0; i < 4; ++i)
      fuzz.Host.Set(ZoneTreeSqlServerUser.Create($"u{i}", Password, Roles(ZoneTreeSqlRole.Write)));

    var socket = Path.Combine(directory, $"ztsql-fuzz-{Environment.ProcessId}.sock");
    File.Delete(socket);
    fuzz.Unix = new UnixDomainSocketEndPoint(socket);
    var options = new ZoneTreeSqlServerOptions
    {
      Users = fuzz.Host,
      Administration = fuzz.Host,
      // Small limits, so that requests with few rows still stream, hold rows with references and read large values.
      LargeValueBytes = 300,
      FirstBatchBytes = 4096,
      StreamBatchBytes = 8192,
      MaxQueryMemoryLimit = 64L * 1024 * 1024,
      MaxDegreeOfParallelism = 2,
      MaxSessionsPerConnection = 64,
      DrainTimeout = TimeSpan.FromSeconds(5),
      // Every statement slower than this reaches the log, whose failures must not fail the request.
      SlowStatementThreshold = TimeSpan.FromMilliseconds(5),
      SlowStatementLog = fuzz.Log,
    };
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.EndPoints.Add(fuzz.Unix);
    options.Databases["main"] = fuzz.Main;
    options.Databases["control"] = fuzz.Control;
    fuzz.Server = await ZoneTreeSqlServer.StartAsync(options);
    fuzz.Tcp = fuzz.Server.LocalEndPoints.OfType<IPEndPoint>().First();

    // Metrics on, so that the requests record them, as under a collector.
    fuzz.meters = new MeterListener
    {
      InstrumentPublished = (instrument, listener) =>
      {
        if (instrument.Meter.Name == ZoneTreeSqlServer.MeterName)
          listener.EnableMeasurementEvents(instrument);
      },
    };
    fuzz.meters.SetMeasurementEventCallback<double>(static (_, _, _, _) => { });
    fuzz.meters.SetMeasurementEventCallback<long>(static (_, _, _, _) => { });
    fuzz.meters.Start();
    return fuzz;
  }

  /// <summary>
  /// An in-memory database whose locks wait 50 ms, not 5 s: sessions the fuzzing leaves in transactions that hold the
  /// schema lock would otherwise hold every other worker's DDL for seconds.
  /// </summary>
  public static ZoneTreeSqlDatabase OpenDatabase() =>
      ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, BusyTimeout = TimeSpan.FromMilliseconds(50) });

  void Log(ZoneTreeSqlSlowStatement statement)
  {
    if (Interlocked.Increment(ref SlowStatements) % 7 == 0)
      throw new HostFailure("The slow statement log failed, as a host's may.");
  }

  /// <summary>Reads the observable instruments, which walk the sessions while requests change them.</summary>
  public void RecordMetrics() => meters.RecordObservableInstruments();

  static void SeedMain(ZoneTreeSqlDatabase database)
  {
    using var session = database.OpenSession();
    session.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY, a INTEGER, b TEXT, c REAL, d BLOB, e BOOLEAN, f DECIMAL(12, 2), g DATE, h TIME, i TIMESTAMP, j UUID)");
    for (var i = 1; i <= 200; ++i)
    {
      session.Execute("INSERT INTO t VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)",
          i, i * 7 % 101, i % 9 == 0 ? null : $"b{i}", i / 3.0, new byte[i % 5], i % 2 == 0, i * 1.25m,
          new DateOnly(2026, 1, 1).AddDays(i), new TimeOnly(0, 0).AddMinutes(i), new DateTime(2026, 1, 1).AddSeconds(i * 977),
          new Guid(i, 0, 0, new byte[8]));
    }
    session.Execute("CREATE TABLE big(id INTEGER PRIMARY KEY, v BLOB, w TEXT)");
    for (var i = 1; i <= 12; ++i)
      session.Execute("INSERT INTO big VALUES (?1, ?2, ?3)", i, new byte[i * 211], new string((char)('a' + i), i * 150));
    // NULLs in runs: columns that are NULL for a batch's first rows, or all of it, then hold values.
    session.Execute("CREATE TABLE dyn(id INTEGER PRIMARY KEY, t TEXT, r REAL, b BLOB)");
    for (var i = 1; i <= 40; ++i)
    {
      session.Execute("INSERT INTO dyn VALUES (?1, ?2, ?3, ?4)", i, i < 6 ? null : i % 5 == 0 ? new string('z', 400) : $"text{i}",
          i % 3 == 0 ? null : i / 4.0, i % 7 == 0 ? new byte[i * 20] : null);
    }
    session.Execute("CREATE TABLE s(id INTEGER PRIMARY KEY, v TEXT)");
  }

  /// <summary>The options of a fuzzing client's connection: the user's SCRAM login, and the protocol's limits.</summary>
  public static SocketFabricOptions ClientFabric(string user) => new()
  {
    NodeId = user,
    Codec = SqlWireCodec.Instance,
    RequestTimeout = Timeout.InfiniteTimeSpan,
    MaxDecompressedPayloadSizeBytes = WireProtocol.MaxMessageBytes,
    HandshakeTimeout = TimeSpan.FromSeconds(30),
    Authenticator = new ScramClient(user, Password),
  };

  /// <summary>
  /// Connects as a user and finds the server's side of the connection, whose request handler the handler-level
  /// fuzzing calls directly; the client's side stays open and idle.
  /// </summary>
  public async Task<(ServerConnection Connection, SocketPeer Peer)> ConnectHandlerAsync(string user)
  {
    var peer = await new SocketConnector(ClientFabric(user)).ConnectAsync(Tcp, handler: null);
    for (var attempt = 0; attempt < 1000; ++attempt)
    {
      foreach (var connection in Core.Connections.Values)
      {
        if (Equals(connection.Peer.RemoteEndPoint, peer.LocalEndPoint))
          return (connection, peer);
      }
      await Task.Delay(5);
    }
    throw new InvalidOperationException("The server did not register the connection.");
  }

  /// <summary>Opens a new connection and runs hello on it: the server still takes connections.</summary>
  public async Task ProbeAsync(bool unix, CancellationToken cancellationToken)
  {
    var peer = await new SocketConnector(ClientFabric("writer")).ConnectAsync(unix ? Unix : Tcp, handler: null, cancellationToken);
    try
    {
      var result = await peer.RequestAsync(WireProtocol.Service, WireProtocol.Hello, [WireProtocol.Version, 0], Timeout.InfiniteTimeSpan, null, cancellationToken);
      if (!result.Succeeded || result.Payload.Length == 0 || result.Payload.Span[0] != 0)
        throw new Violation($"a new connection's hello failed: {result.ErrorCode} {result.ErrorMessage}");
    }
    finally
    {
      await peer.DisposeAsync();
    }
  }

  /// <summary>The rows of PRAGMA integrity_check of every database the run served: "ok" when nothing is wrong.</summary>
  public List<string> IntegrityProblems()
  {
    var problems = new List<string>();
    var databases = new List<(string, ZoneTreeSqlDatabase)> { ("main", Main), ("control", Control) };
    databases.AddRange(Host.Created.Select(p => (p.Value, p.Key)));
    foreach (var (name, database) in databases)
    {
      using var session = database.OpenSession();
      using var statement = session.Prepare("PRAGMA integrity_check");
      while (statement.Step())
      {
        var row = statement.GetValue(0).ToObject() as string;
        if (row != "ok")
          problems.Add($"{name}: {row}");
      }
    }
    using (var session = Control.OpenSession())
    {
      using var statement = session.Prepare(ControlQuery);
      if (!statement.Step() || !ControlAnswer(statement.GetValue(0).Int64, statement.GetValue(1).Int64, statement.GetValue(2).ToObject() as string))
        problems.Add("control: ctl's rows changed");
    }
    return problems;
  }

  public static bool ControlAnswer(long count, long sum, string max) => count == 100 && sum == 5050 && max == "v99";

  public void DisposeDatabases()
  {
    meters.Dispose();
    foreach (var database in Host.Created.Keys)
      database.Dispose();
    Main.Dispose();
    Control.Dispose();
  }
}

/// <summary>
/// The host of the administration: databases in memory, users in memory, backups that only pretend (the server's part
/// of a backup is its bookkeeping, which they exercise).
/// </summary>
sealed class MemoryHost(FuzzServer fuzz) : IZoneTreeSqlServerAdministration, IZoneTreeSqlUserStore
{
  readonly ConcurrentDictionary<string, ZoneTreeSqlServerUser> users = new(StringComparer.Ordinal);

  public readonly ConcurrentDictionary<ZoneTreeSqlDatabase, string> Created = new(ReferenceEqualityComparer.Instance);

  // Databases in memory have no files to open again: an offline one stays open here.
  readonly ConcurrentDictionary<string, ZoneTreeSqlDatabase> offline = new(StringComparer.OrdinalIgnoreCase);

  public long Backups;

  /// <summary>
  /// Set when the server dropped main or control or took it offline, which the fuzzer must never ask for, or lost
  /// track of which databases are offline.
  /// </summary>
  public string Misuse;

  public void Set(ZoneTreeSqlServerUser user) => users[user.Name] = user;

  public ValueTask<ZoneTreeSqlServerUser> FindAsync(string name, CancellationToken cancellationToken) =>
      ValueTask.FromResult(name != null && users.TryGetValue(name, out var user) ? user : null);

  public ValueTask<ZoneTreeSqlDatabase> CreateDatabaseAsync(string name, bool singleFile, CancellationToken cancellationToken)
  {
    var database = FuzzServer.OpenDatabase();
    using (var session = database.OpenSession())
    {
      session.Execute("CREATE TABLE tiny(id INTEGER PRIMARY KEY, v TEXT)");
      session.Execute("INSERT INTO tiny(v) VALUES ('one'), ('two'), ('three')");
    }
    Created[database] = name;
    return ValueTask.FromResult(database);
  }

  public ValueTask DropDatabaseAsync(string name, ZoneTreeSqlDatabase database, CancellationToken cancellationToken)
  {
    if (ReferenceEquals(database, fuzz.Main) || ReferenceEquals(database, fuzz.Control))
    {
      Misuse = $"the fuzzer dropped {name}";
      return ValueTask.CompletedTask;
    }
    if (database == null && !offline.TryRemove(name, out database))
    {
      Misuse = $"the server dropped {name} as offline, which it is not";
      return ValueTask.CompletedTask;
    }
    if (Created.TryRemove(database, out _))
      database.Dispose();
    return ValueTask.CompletedTask;
  }

  public bool KeepsDatabasesOffline => true;

  public ValueTask TakeDatabaseOfflineAsync(string name, ZoneTreeSqlDatabase database, CancellationToken cancellationToken)
  {
    if (ReferenceEquals(database, fuzz.Main) || ReferenceEquals(database, fuzz.Control))
      Misuse = $"the fuzzer took {name} offline";
    else if (!offline.TryAdd(name, database))
      Misuse = $"the server took {name} offline twice";
    return ValueTask.CompletedTask;
  }

  public ValueTask<ZoneTreeSqlDatabase> BringDatabaseOnlineAsync(string name, CancellationToken cancellationToken)
  {
    if (offline.TryRemove(name, out var database))
      return ValueTask.FromResult(database);
    Misuse = $"the server brought {name} online, which is not offline";
    throw new HostFailure(Misuse);
  }

  public ValueTask<IReadOnlyList<ZoneTreeSqlServerUser>> ListUsersAsync(CancellationToken cancellationToken) =>
      ValueTask.FromResult<IReadOnlyList<ZoneTreeSqlServerUser>>([.. users.Values]);

  public ValueTask SetUserAsync(ZoneTreeSqlServerUser user, CancellationToken cancellationToken)
  {
    users[user.Name] = user;
    return ValueTask.CompletedTask;
  }

  public ValueTask<bool> RemoveUserAsync(string name, CancellationToken cancellationToken) => ValueTask.FromResult(users.TryRemove(name, out _));

  public async ValueTask<string> BackupDatabaseAsync(string name, ZoneTreeSqlDatabase database, string backup, bool? singleFile, CancellationToken cancellationToken)
  {
    var n = Interlocked.Increment(ref Backups);
    // Long enough that a drop of the same database may come while it runs.
    await Task.Delay(n % 4 == 0 ? 2 : 0, cancellationToken);
    if (n % 9 == 0)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.IoErr, "The backup failed, as one may when its disk fills.");
    return $"memory:{backup ?? name}";
  }
}

/// <summary>A failure of the fuzzer's host, on purpose: the server must carry on.</summary>
sealed class HostFailure(string message) : Exception(message);

/// <summary>The client side of SCRAM-SHA-256 in PureGate.Socket's handshake, as ZoneTree.Sql.Client's.</summary>
sealed class ScramClient(string user, string password) : ISocketAuthenticator
{
  sealed record Keys(byte[] Salt, int Iterations, byte[] ClientKey, byte[] ServerKey);

  Keys keys;

  Keys For(string challenge)
  {
    Scram.TryReadChallenge(challenge, out var salt, out var iterations);
    var cached = Volatile.Read(ref keys);
    if (cached != null && cached.Iterations == iterations && cached.Salt.AsSpan().SequenceEqual(salt))
      return cached;
    Scram.ClientKeys(password, salt, iterations, out var clientKey, out var serverKey);
    var next = new Keys(salt, iterations, clientKey, serverKey);
    Volatile.Write(ref keys, next);
    return next;
  }

  public ValueTask<SocketHandshakeHello> CreateHelloAsync(string localNodeId, int protocolVersion, CancellationToken cancellationToken) =>
      ValueTask.FromResult(new SocketHandshakeHello(protocolVersion, user, Scram.NewNonce()));

  public ValueTask<SocketHandshakeChallenge> CreateChallengeAsync(string localNodeId, SocketHandshakeHello remoteHello, CancellationToken cancellationToken) =>
      throw new NotSupportedException();

  public ValueTask<SocketAuthenticationResult> AuthenticateChallengeAsync(SocketHandshakeHello localHello, SocketHandshakeChallenge remoteChallenge, CancellationToken cancellationToken) =>
      ValueTask.FromResult(Scram.TryReadChallenge(remoteChallenge.Signature, out _, out _)
          ? SocketAuthenticationResult.Success(remoteChallenge.NodeId)
          : SocketAuthenticationResult.Failed("the server's SCRAM challenge is malformed"));

  public ValueTask<SocketHandshakeProof> CreateProofAsync(string localNodeId, SocketHandshakeHello localHello, SocketHandshakeChallenge remoteChallenge, CancellationToken cancellationToken)
  {
    var message = Scram.AuthMessage(user, localHello.Nonce, remoteChallenge.Nonce, remoteChallenge.Signature);
    return ValueTask.FromResult(new SocketHandshakeProof(localHello.Version, user, Scram.ClientProof(For(remoteChallenge.Signature).ClientKey, message)));
  }

  public ValueTask<SocketAuthenticationResult> AuthenticateProofAsync(SocketHandshakeHello remoteHello, SocketHandshakeChallenge localChallenge, SocketHandshakeProof remoteProof, CancellationToken cancellationToken) =>
      throw new NotSupportedException();

  public ValueTask<SocketAuthenticationResult> AuthenticateCompletionAsync(SocketHandshakeHello localHello, SocketHandshakeChallenge remoteChallenge, SocketHandshakeProof localProof, SocketHandshakeCompletion remoteCompletion, CancellationToken cancellationToken)
  {
    var message = Scram.AuthMessage(user, localHello.Nonce, remoteChallenge.Nonce, remoteChallenge.Signature);
    return ValueTask.FromResult(remoteCompletion != null && Scram.VerifyServerSignature(For(remoteChallenge.Signature).ServerKey, message, remoteCompletion.Signature)
        ? SocketAuthenticationResult.Success(remoteChallenge.NodeId)
        : SocketAuthenticationResult.Failed("the server's SCRAM signature is wrong"));
  }
}

/// <summary>
/// The control session: a client of its own, on its own connection, that runs a known query over and over while the
/// fuzzing runs, and checks its answer. An administrator's kill may end its session (a fuzzing administrator kills
/// session ids at random); it opens another then.
/// </summary>
sealed class ControlSession(FuzzServer fuzz, Run run)
{
  public long Queries;
  public long Reopened;
  public long LastAnswer = Environment.TickCount64;

  public async Task RunAsync(CancellationToken stop)
  {
    var client = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
    {
      Host = "127.0.0.1",
      Port = fuzz.Tcp.Port,
      User = "control",
      Password = FuzzServer.Password,
      Database = "control",
      ApplicationName = "fuzz-control",
    });
    var session = await client.OpenSessionAsync();
    try
    {
      while (!stop.IsCancellationRequested)
      {
        try
        {
          await QueryAsync(session);
          Interlocked.Increment(ref Queries);
          Volatile.Write(ref LastAnswer, Environment.TickCount64);
        }
        catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Connection && e.Message.Contains("an administrator ended it", StringComparison.Ordinal))
        {
          ++Reopened;
          await session.DisposeAsync();
          session = await client.OpenSessionAsync();
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
          run.Fail("control session failed", e.ToString(), -1, Queries, null, null);
          await Task.Delay(1000, CancellationToken.None);
          await session.DisposeAsync();
          session = await client.OpenSessionAsync();
        }
        try
        {
          await Task.Delay(20, stop);
        }
        catch (OperationCanceledException)
        {
        }
      }
      // The last answer, once the fuzzing stopped.
      await QueryAsync(session);
    }
    finally
    {
      await session.DisposeAsync();
      await client.DisposeAsync();
    }
  }

  async Task QueryAsync(ZoneTreeSqlClientSession session)
  {
    var statement = session.Prepare(FuzzServer.ControlQuery);
    if (!await statement.StepAsync())
      throw new Violation("the control query returned no row");
    var count = statement.GetValue(0).Int64;
    var sum = statement.GetValue(1).Int64;
    var max = statement.GetValue(2).ToObject() as string;
    await statement.ResetAsync();
    if (!FuzzServer.ControlAnswer(count, sum, max))
      throw new Violation($"the control query answered {count}, {sum}, {max}");
  }
}
