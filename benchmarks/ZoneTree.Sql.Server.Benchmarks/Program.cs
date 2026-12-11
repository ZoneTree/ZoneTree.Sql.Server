using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PureGate.Socket.Handling;
using PureGate.Socket.Protocol;
using PureGate.Socket.Transport;
using ZoneTree.Sql;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Server;
using ZoneTree.Sql.Server.Benchmarks;

// ztsql-bench: the benchmark harness of ZoneTree.Sql.Server (docs/plan.md, "Benchmark suite").
//
//   ztsql-bench [run] [--workloads point,range,...] [--threads 1,16] [--seconds 5] [--warmup 2] [--rows 100000]
//                     [--transport tcp|unix] [--socket <path>] [--out <report.md>]
//
// "run" starts a fresh server process for each case, a client process against it, an embedded process with the
// same work, and the PureGate.Socket floor (an echo of a point query's request and response sizes). The other
// modes are those processes. Every process is this executable: publish it with Native AOT, in Release, on .NET 11.

var arguments = Arguments.Parse(args);
switch (arguments.Mode)
{
  case "server":
    return await Modes.ServerAsync(arguments);
  case "client":
    return await Modes.ClientAsync(arguments);
  case "embedded":
    return Modes.Embedded(arguments);
  case "floor-server":
    return await Modes.FloorServerAsync(arguments);
  case "floor-client":
    return await Modes.FloorClientAsync(arguments);
  case "run":
    return await Orchestrator.RunAsync(arguments);
  default:
    Console.Error.WriteLine($"Unknown mode {arguments.Mode}.");
    return 2;
}

sealed class Arguments
{
  public string Mode = "run";
  public string[] WorkloadList = Workloads.All;
  public int[] ThreadList = [1, 16];
  public string Workload = "point";
  public int Threads = 1;
  public double Seconds = 5;
  public double Warmup = 2;
  public int Rows = 100_000;
  public string Transport = "tcp";
  public string Socket;
  public int Port;
  public string Out;

  public static Arguments Parse(string[] args)
  {
    var a = new Arguments();
    var i = 0;
    if (args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal))
      a.Mode = args[i++];
    for (; i < args.Length; ++i)
    {
      var value = i + 1 < args.Length ? args[i + 1] : null;
      switch (args[i])
      {
        case "--workloads": a.WorkloadList = value.Split(','); ++i; break;
        case "--threads": a.ThreadList = value.Split(',').Select(int.Parse).ToArray(); a.Threads = a.ThreadList[0]; ++i; break;
        case "--workload": a.Workload = value; ++i; break;
        case "--seconds": a.Seconds = double.Parse(value, CultureInfo.InvariantCulture); ++i; break;
        case "--warmup": a.Warmup = double.Parse(value, CultureInfo.InvariantCulture); ++i; break;
        case "--rows": a.Rows = int.Parse(value, CultureInfo.InvariantCulture); ++i; break;
        case "--transport": a.Transport = value; ++i; break;
        case "--socket": a.Socket = value; ++i; break;
        case "--port": a.Port = int.Parse(value, CultureInfo.InvariantCulture); ++i; break;
        case "--out": a.Out = value; ++i; break;
        default: throw new ArgumentException($"Unknown argument {args[i]}.");
      }
    }
    a.Socket ??= Path.Combine(Path.GetTempPath(), $"ztsql-bench-{Environment.ProcessId}.sock");
    return a;
  }

  public EndPoint ListenEndPoint() =>
      Transport == "unix" ? new UnixDomainSocketEndPoint(Socket) : new IPEndPoint(IPAddress.Loopback, Port);
}

/// <summary>What a measured phase did, as one JSON line on standard output.</summary>
sealed class Result
{
  public string Kind;
  public string Workload;
  public int Threads;
  public long Operations;
  public long Rows;
  public double Seconds;
  public double P50;
  public double P99;
  public double P999;
  public long AllocatedBytes;
  public long ServerAllocatedBytes = -1;
  public long Checksum;

  public double OpsPerSecond => Operations / Seconds;

  public string ToJson()
  {
    using var stream = new MemoryStream();
    using (var json = new Utf8JsonWriter(stream))
    {
      json.WriteStartObject();
      json.WriteString("kind", Kind);
      json.WriteString("workload", Workload);
      json.WriteNumber("threads", Threads);
      json.WriteNumber("operations", Operations);
      json.WriteNumber("rows", Rows);
      json.WriteNumber("seconds", Seconds);
      json.WriteNumber("p50", P50);
      json.WriteNumber("p99", P99);
      json.WriteNumber("p999", P999);
      json.WriteNumber("allocatedBytes", AllocatedBytes);
      json.WriteNumber("serverAllocatedBytes", ServerAllocatedBytes);
      json.WriteNumber("checksum", Checksum);
      json.WriteEndObject();
    }
    return Encoding.UTF8.GetString(stream.ToArray());
  }

  public static Result FromJson(string text)
  {
    using var document = JsonDocument.Parse(text);
    var e = document.RootElement;
    return new Result
    {
      Kind = e.GetProperty("kind").GetString(),
      Workload = e.GetProperty("workload").GetString(),
      Threads = e.GetProperty("threads").GetInt32(),
      Operations = e.GetProperty("operations").GetInt64(),
      Rows = e.GetProperty("rows").GetInt64(),
      Seconds = e.GetProperty("seconds").GetDouble(),
      P50 = e.GetProperty("p50").GetDouble(),
      P99 = e.GetProperty("p99").GetDouble(),
      P999 = e.GetProperty("p999").GetDouble(),
      AllocatedBytes = e.GetProperty("allocatedBytes").GetInt64(),
      ServerAllocatedBytes = e.GetProperty("serverAllocatedBytes").GetInt64(),
      Checksum = e.GetProperty("checksum").GetInt64(),
    };
  }
}

/// <summary>
/// Runs workers for a warm-up and a measured phase. The measured phase starts when <paramref name="go"/>
/// completes, so the orchestrator can read the server's counters at its edges.
/// </summary>
static class Measure
{
  public static async Task<Result> RunAsync(string kind, Arguments a, Func<int, Func<Random, ValueTask<long>>> workers, Func<Task> go, Func<Task> done)
  {
    var operations = new long[a.Threads];
    var rows = new long[a.Threads];
    var histograms = new Histogram[a.Threads];
    var measuring = 0;
    var stop = 0;
    var tasks = new Task[a.Threads];
    for (var w = 0; w < a.Threads; ++w)
    {
      var worker = w;
      var run = workers(worker);
      histograms[worker] = new Histogram();
      tasks[worker] = Task.Run(async () =>
      {
        var random = new Random(worker * 7919 + 17);
        var histogram = histograms[worker];
        while (Volatile.Read(ref stop) == 0)
        {
          var started = Stopwatch.GetTimestamp();
          var n = await run(random).ConfigureAwait(false);
          if (Volatile.Read(ref measuring) != 0)
          {
            histogram.Record((long)Stopwatch.GetElapsedTime(started).TotalNanoseconds);
            ++operations[worker];
            rows[worker] += n;
          }
        }
      });
    }
    await Task.Delay(TimeSpan.FromSeconds(a.Warmup)).ConfigureAwait(false);
    await go().ConfigureAwait(false);
    GC.Collect();
    var allocated = GC.GetTotalAllocatedBytes(true);
    var clock = Stopwatch.StartNew();
    Volatile.Write(ref measuring, 1);
    await Task.Delay(TimeSpan.FromSeconds(a.Seconds)).ConfigureAwait(false);
    Volatile.Write(ref measuring, 0);
    var seconds = clock.Elapsed.TotalSeconds;
    allocated = GC.GetTotalAllocatedBytes(true) - allocated;
    await done().ConfigureAwait(false);
    Volatile.Write(ref stop, 1);
    await Task.WhenAll(tasks).ConfigureAwait(false);
    var all = new Histogram();
    foreach (var h in histograms)
      all.Add(h);
    return new Result
    {
      Kind = kind,
      Workload = a.Workload,
      Threads = a.Threads,
      Operations = operations.Sum(),
      Rows = rows.Sum(),
      Seconds = seconds,
      P50 = all.Percentile(50),
      P99 = all.Percentile(99),
      P999 = all.Percentile(99.9),
      AllocatedBytes = allocated,
      Checksum = rows.Sum(),
    };
  }

  /// <summary>Waits for a line on standard input: the orchestrator's signal.</summary>
  public static async Task WaitForLineAsync(string expected)
  {
    while (true)
    {
      var line = await Console.In.ReadLineAsync().ConfigureAwait(false);
      if (line == null || line == expected)
        return;
    }
  }
}

static class Modes
{
  /// <summary>A server on the data: prints READY, then answers "stats" with its allocations, until "quit".</summary>
  public static async Task<int> ServerAsync(Arguments a)
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    Workloads.Load(database, a.Rows);
    if (a.Transport == "unix" && File.Exists(a.Socket))
      File.Delete(a.Socket);
    var options = new ZoneTreeSqlServerOptions();
    options.EndPoints.Add(a.ListenEndPoint());
    options.Databases["bench"] = database;
    await using var server = await ZoneTreeSqlServer.StartAsync(options);
    var endpoint = server.LocalEndPoints[0];
    Console.WriteLine($"READY {(endpoint is IPEndPoint ip ? ip.Port.ToString(CultureInfo.InvariantCulture) : a.Socket)}");
    while (true)
    {
      var line = await Console.In.ReadLineAsync();
      if (line == null || line == "quit")
        break;
      if (line == "stats")
        Console.WriteLine($"STATS {GC.GetTotalAllocatedBytes(true)}");
    }
    if (a.Transport == "unix")
      File.Delete(a.Socket);
    return 0;
  }

  public static async Task<int> ClientAsync(Arguments a)
  {
    var options = a.Transport == "unix"
        ? new ZoneTreeSqlClientOptions { UnixSocket = a.Socket, Database = "bench" }
        : new ZoneTreeSqlClientOptions { Host = "127.0.0.1", Port = a.Port, Database = "bench" };
    await using var client = await ZoneTreeSqlClient.ConnectAsync(options);
    var sessions = new ZoneTreeSqlClientSession[a.Threads];
    var remotes = new Workloads.Remote[a.Threads];
    for (var w = 0; w < a.Threads; ++w)
    {
      sessions[w] = await client.OpenSessionAsync();
      remotes[w] = new Workloads.Remote(a.Workload, a.Rows, sessions[w], w);
    }
    var result = await Measure.RunAsync("server", a, w => remotes[w].RunAsync,
        async () => { Console.WriteLine("GO?"); await Measure.WaitForLineAsync("GO"); },
        async () => { Console.WriteLine("DONE?"); await Measure.WaitForLineAsync("OK"); });
    Console.WriteLine($"RESULT {result.ToJson()}");
    foreach (var s in sessions)
      await s.DisposeAsync();
    return 0;
  }

  public static int Embedded(Arguments a)
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    Workloads.Load(database, a.Rows);
    var embedded = Enumerable.Range(0, a.Threads).Select(w => new Workloads.Embedded(a.Workload, a.Rows, database, w)).ToArray();
    // Embedded work is synchronous: each worker runs its operations on a thread-pool thread.
    var result = Measure.RunAsync("embedded", a, w => random => new ValueTask<long>(embedded[w].Run(random)),
        () => Task.CompletedTask, () => Task.CompletedTask).GetAwaiter().GetResult();
    Console.WriteLine($"RESULT {result.ToJson()}");
    foreach (var e in embedded)
      e.Dispose();
    return 0;
  }

  // The floor: PureGate.Socket echoing a point query's request and response sizes, through the same codec.
  const int FloorRequestBytes = 24;
  const int FloorResponseBytes = 96;

  public static async Task<int> FloorServerAsync(Arguments a)
  {
    if (a.Transport == "unix" && File.Exists(a.Socket))
      File.Delete(a.Socket);
    var fabric = new SocketFabricOptions { NodeId = "floor", Codec = SqlWireCodec.Instance, MaxConcurrentHandlers = 256 };
    await using var listener = new SocketListener(fabric);
    await listener.StartAsync(a.ListenEndPoint(), new EchoHandler());
    Console.WriteLine($"READY {(listener.LocalEndPoint is IPEndPoint ip ? ip.Port.ToString(CultureInfo.InvariantCulture) : a.Socket)}");
    while (true)
    {
      var line = await Console.In.ReadLineAsync();
      if (line == null || line == "quit")
        break;
      if (line == "stats")
        Console.WriteLine($"STATS {GC.GetTotalAllocatedBytes(true)}");
    }
    return 0;
  }

  sealed class EchoHandler : ISocketPeerHandler
  {
    [ThreadStatic]
    static WireBuffer response;

    public ValueTask<SocketResponse> HandleRequestAsync(SocketPeer peer, SocketRequest request, CancellationToken cancellationToken)
    {
      // A buffer per thread, as the server has one per session: the codec copies it when the response is sent.
      var buffer = response ??= new WireBuffer();
      buffer.Clear();
      buffer.GetSpan(FloorResponseBytes)[..FloorResponseBytes].Fill((byte)request.Payload.Length);
      buffer.Advance(FloorResponseBytes);
      return ValueTask.FromResult(SocketResponse.Success(SqlWireCodec.Instance, buffer));
    }
  }

  public static async Task<int> FloorClientAsync(Arguments a)
  {
    EndPoint endpoint = a.Transport == "unix" ? new UnixDomainSocketEndPoint(a.Socket) : new IPEndPoint(IPAddress.Loopback, a.Port);
    var fabric = new SocketFabricOptions { NodeId = "floor-client", Codec = SqlWireCodec.Instance, RequestTimeout = Timeout.InfiniteTimeSpan };
    await using var client = new PureGate.Socket.Fabric.SocketClient(endpoint, handler: null, fabric);
    var peer = await client.GetPeerAsync();
    var requests = Enumerable.Range(0, a.Threads).Select(_ =>
    {
      var b = new WireBuffer();
      b.GetSpan(FloorRequestBytes)[..FloorRequestBytes].Fill(7);
      b.Advance(FloorRequestBytes);
      return b;
    }).ToArray();
    var result = await Measure.RunAsync("floor", a, w => async random =>
        {
          var r = await peer.RequestAsync("sql", "execute", requests[w]).ConfigureAwait(false);
          return r.Payload.Length == FloorResponseBytes ? 1 : 0;
        },
        async () => { Console.WriteLine("GO?"); await Measure.WaitForLineAsync("GO"); },
        async () => { Console.WriteLine("DONE?"); await Measure.WaitForLineAsync("OK"); });
    result.Workload = "echo";
    Console.WriteLine($"RESULT {result.ToJson()}");
    return 0;
  }
}

/// <summary>Runs each case in fresh processes and reports them side by side.</summary>
static class Orchestrator
{
  public static async Task<int> RunAsync(Arguments a)
  {
    var results = new List<Result>();
    var common = $"--seconds {a.Seconds.ToString(CultureInfo.InvariantCulture)} --warmup {a.Warmup.ToString(CultureInfo.InvariantCulture)} --rows {a.Rows} --transport {a.Transport} --socket {a.Socket}";
    foreach (var threads in a.ThreadList)
    {
      results.Add(await PairAsync("floor-server", $"floor-client --threads {threads} {common}", common));
      foreach (var workload in a.WorkloadList)
      {
        var t = workload is "scan" or "bulk" ? Math.Min(threads, 4) : threads;
        results.Add(await SingleAsync($"embedded --workload {workload} --threads {t} {common}"));
        results.Add(await PairAsync("server", $"client --workload {workload} --threads {t} {common}", common));
      }
    }
    var report = Report(a, results);
    Console.WriteLine(report);
    if (a.Out != null)
    {
      File.WriteAllText(a.Out, report);
      File.WriteAllLines(Path.ChangeExtension(a.Out, ".json"), results.Select(r => r.ToJson()));
    }
    return 0;
  }

  static async Task<Result> SingleAsync(string arguments)
  {
    using var process = Start(arguments);
    Result result = null;
    while (await process.StandardOutput.ReadLineAsync() is { } line)
    {
      if (line.StartsWith("RESULT ", StringComparison.Ordinal))
        result = Result.FromJson(line[7..]);
    }
    await process.WaitForExitAsync();
    return result ?? throw new InvalidOperationException($"No result from: {arguments}");
  }

  /// <summary>A server process and a client process; the server's allocations are read at the measured phase's edges.</summary>
  static async Task<Result> PairAsync(string serverMode, string clientArguments, string common)
  {
    using var server = Start($"{serverMode} {common}");
    var ready = await server.StandardOutput.ReadLineAsync() ?? throw new InvalidOperationException("The server did not start.");
    var address = ready["READY ".Length..];
    var target = int.TryParse(address, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? $"--port {port}" : string.Empty;
    using var client = Start($"{clientArguments} {target}");
    long serverBefore = 0;
    Result result = null;
    while (await client.StandardOutput.ReadLineAsync() is { } line)
    {
      if (line == "GO?")
      {
        serverBefore = await ServerStatsAsync(server);
        await client.StandardInput.WriteLineAsync("GO");
      }
      else if (line == "DONE?")
      {
        var after = await ServerStatsAsync(server);
        await client.StandardInput.WriteLineAsync("OK");
        result = new Result { ServerAllocatedBytes = after - serverBefore };
      }
      else if (line.StartsWith("RESULT ", StringComparison.Ordinal))
      {
        var measured = Result.FromJson(line[7..]);
        measured.ServerAllocatedBytes = result?.ServerAllocatedBytes ?? -1;
        result = measured;
      }
    }
    await client.WaitForExitAsync();
    await server.StandardInput.WriteLineAsync("quit");
    await server.WaitForExitAsync();
    return result ?? throw new InvalidOperationException($"No result from: {clientArguments}");
  }

  static async Task<long> ServerStatsAsync(Process server)
  {
    await server.StandardInput.WriteLineAsync("stats");
    var line = await server.StandardOutput.ReadLineAsync() ?? throw new InvalidOperationException("The server stopped.");
    return long.Parse(line["STATS ".Length..], CultureInfo.InvariantCulture);
  }

  static Process Start(string arguments)
  {
    var info = new ProcessStartInfo(Environment.ProcessPath!, arguments)
    {
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      UseShellExecute = false,
    };
    var process = Process.Start(info)!;
    process.StandardInput.AutoFlush = true;
    return process;
  }

  static string Report(Arguments a, List<Result> results)
  {
    var text = new StringBuilder();
    text.AppendLine(CultureInfo.InvariantCulture, $"# ZoneTree.Sql.Server benchmark");
    text.AppendLine();
    text.AppendLine(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC, {Environment.ProcessorCount} cores, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, Native AOT: {!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}. Transport {a.Transport}, {a.Rows:N0} rows, {a.Seconds} s measured after {a.Warmup} s.");
    text.AppendLine();
    text.AppendLine("| Workload | Threads | Engine | ops/s | rows/s | p50 µs | p99 µs | p99.9 µs | client B/op | server B/op | remote/embedded |");
    text.AppendLine("| --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
    Result embedded = null;
    foreach (var r in results)
    {
      if (r.Kind == "embedded")
        embedded = r;
      var ratio = r.Kind == "server" && embedded != null && embedded.Workload == r.Workload && embedded.OpsPerSecond > 0
          ? (r.OpsPerSecond / embedded.OpsPerSecond).ToString("0.00", CultureInfo.InvariantCulture)
          : "";
      var server = r.ServerAllocatedBytes >= 0 && r.Operations > 0 ? (r.ServerAllocatedBytes / (double)r.Operations).ToString("0", CultureInfo.InvariantCulture) : "";
      text.AppendLine(CultureInfo.InvariantCulture,
          $"| {r.Workload} | {r.Threads} | {r.Kind} | {r.OpsPerSecond:N0} | {r.Rows / r.Seconds:N0} | {r.P50:0.0} | {r.P99:0.0} | {r.P999:0.0} | {r.AllocatedBytes / (double)Math.Max(1, r.Operations):0} | {server} | {ratio} |");
    }
    return text.ToString();
  }
}
