using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using PureGate.Socket.Protocol;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server.Fuzz;

sealed class Options
{
  public string Mode = "handler";
  public long Frames = 1_000_000;
  public long SocketFrames = -1;
  public ulong Seed;
  public int Parallel = Environment.ProcessorCount;
  public int FirstWorker;
  public int MaxNesting = 2000;
  public int HangSeconds = 60;
  public int SoftTimeoutMs = 10_000;
  public string Out;
  public bool StopOnFailure;
  public int ProgressSeconds = 10;
  public long MaxHeapBytes = 6L << 30;
  public bool Trace;
  public string Replay;
}

/// <summary>What a worker is doing now, for the watchdog: the frame and since when.</summary>
sealed class Slot
{
  public long Since;
  public Frame Frame;
  public long Iteration;

  public void Begin(Frame frame, long iteration)
  {
    Frame = frame;
    Iteration = iteration;
    Volatile.Write(ref Since, Environment.TickCount64);
  }

  public void End() => Volatile.Write(ref Since, 0);
}

/// <summary>The last frames a worker sent, for the record of a failure.</summary>
sealed class FrameLog
{
  const int Size = 48;
  readonly (long Iteration, Frame Frame, string Result)[] entries = new (long, Frame, string)[Size];
  long next;

  public void Add(long iteration, Frame frame)
  {
    lock (entries)
      entries[next++ % Size] = (iteration, frame, null);
  }

  public void Result(Frame frame, string result)
  {
    lock (entries)
    {
      for (var i = 0; i < Size; ++i)
      {
        if (ReferenceEquals(entries[i].Frame, frame))
          entries[i].Result = result;
      }
    }
  }

  public void WriteTo(StringBuilder sb)
  {
    lock (entries)
    {
      for (var i = Math.Max(0, next - Size); i < next; ++i)
      {
        var (iteration, frame, result) = entries[i % Size];
        sb.Append($"  #{iteration} {frame} -> {result ?? "(no answer)"}\n    {Convert.ToHexString(frame.Payload.AsSpan(0, Math.Min(frame.Payload.Length, 4096)))}\n");
      }
    }
  }
}

/// <summary>
/// A run: its frame budget, its tallies, its failures and their records, the watchdog (hangs, the control session,
/// memory) and the exceptions thrown that no protocol path expects.
/// </summary>
sealed class Run
{
  public readonly Options Options;
  public readonly string Directory;
  public readonly CancellationTokenSource Stop = new();
  public readonly ConcurrentDictionary<string, long> Tally = new();
  readonly ConcurrentDictionary<string, int> failures = new();
  public int Failures;
  public string Mode;
  public long Budget;
  long taken;
  public long Done;

  public readonly List<(long Frames, long Bytes)> Heap = [];

  public Run(Options options)
  {
    Options = options;
    Directory = options.Out;
    System.IO.Directory.CreateDirectory(Directory);
  }

  /// <summary>Starts a mode's budget of frames.</summary>
  public void Begin(string mode, long budget)
  {
    Mode = mode;
    Budget = budget;
    taken = 0;
    Done = 0;
  }

  /// <summary>Takes <paramref name="count"/> frames of the budget; false once it is spent or the run stops.</summary>
  public bool Take(int count, out long iteration)
  {
    iteration = Interlocked.Add(ref taken, count) - count;
    return iteration < Budget && !Stop.IsCancellationRequested;
  }

  public void Merge(Dictionary<string, long> tally)
  {
    foreach (var (key, value) in tally)
      Tally.AddOrUpdate(key, value, (_, v) => v + value);
  }

  /// <summary>Records a failure: prints it, and writes it with the frame and the worker's last frames under the run's directory.</summary>
  public void Fail(string invariant, string detail, int worker, long iteration, Frame frame, FrameLog log)
  {
    var normalized = Regex.Replace(detail.Split('\n')[0], "[0-9]+", "#");
    var key = invariant + ": " + normalized[..Math.Min(160, normalized.Length)];
    var seen = failures.AddOrUpdate(key, 1, (_, v) => v + 1);
    Interlocked.Increment(ref Failures);
    if (seen > 3)
      return;
    var name = $"failure-{Options.Seed}-{Mode}-w{worker}-i{iteration}";
    var sb = new StringBuilder();
    sb.Append($"invariant: {invariant}\nseed: {Options.Seed}  mode: {Mode}  worker: {worker}  iteration: {iteration}\n");
    if (worker >= 0)
      sb.Append($"reproduce: --mode {Mode} --seed {Options.Seed} --parallel 1 --first-worker {worker} --frames {iteration + 1} --max-nesting {Options.MaxNesting}\n");
    sb.Append($"detail: {detail}\n");
    if (frame != null)
      sb.Append($"frame: {frame}\n  {Convert.ToHexString(frame.Payload)}\n");
    if (log != null)
    {
      sb.Append("the worker's last frames, oldest first:\n");
      log.WriteTo(sb);
    }
    var path = Path.Combine(Directory, name + ".txt");
    File.WriteAllText(path, sb.ToString());
    if (frame != null)
      File.WriteAllBytes(Path.Combine(Directory, name + ".bin"), frame.Payload);
    Console.Error.WriteLine($"FAILURE {invariant} (seed {Options.Seed}, {Mode} worker {worker}, iteration {iteration}): {detail.Split('\n')[0]}\n  written to {path}");
    if (Options.StopOnFailure)
      Stop.Cancel();
  }

  public IEnumerable<(string Key, int Count)> FailureKinds => failures.Select(p => (p.Key, p.Value));

  /// <summary>
  /// Watches the workers and the server until <paramref name="done"/>: a frame that runs past the hang limit, a control
  /// session that stops answering, a heap past its limit. Samples the heap after a full collection every 30 seconds.
  /// </summary>
  public async Task WatchAsync(IReadOnlyList<Slot> slots, ControlSession control, FuzzServer fuzz, Func<string> progress, CancellationToken done)
  {
    var started = Stopwatch.StartNew();
    var lastProgress = 0L;
    var lastSample = 0L;
    while (!done.IsCancellationRequested)
    {
      try
      {
        await Task.Delay(1000, done);
      }
      catch (OperationCanceledException)
      {
        break;
      }
      var now = Environment.TickCount64;
      foreach (var slot in slots)
      {
        var since = Volatile.Read(ref slot.Since);
        if (since != 0 && now - since > Options.HangSeconds * 1000L)
          Hang($"a frame has run for {(now - since) / 1000} s: {slot.Frame}", slot);
      }
      if (control != null && now - Volatile.Read(ref control.LastAnswer) > Options.HangSeconds * 1000L)
        Hang($"the control session has not answered for {(now - control.LastAnswer) / 1000} s", null);
      fuzz.RecordMetrics();
      var elapsed = started.ElapsedMilliseconds;
      if (elapsed - lastSample >= 30_000)
      {
        lastSample = elapsed;
        SampleHeap();
      }
      if (elapsed - lastProgress >= Options.ProgressSeconds * 1000L)
      {
        lastProgress = elapsed;
        Console.WriteLine($"[{started.Elapsed:hh\\:mm\\:ss}] {progress()}");
      }
    }
  }

  public void SampleHeap()
  {
    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    var bytes = GC.GetTotalMemory(false);
    lock (Heap)
      Heap.Add((Volatile.Read(ref Done), bytes));
    if (bytes > Options.MaxHeapBytes)
    {
      Fail("memory", $"the live heap is {bytes >> 20} MiB, past the limit of {Options.MaxHeapBytes >> 20} MiB", -1, Done, null, null);
      Exit(4);
    }
  }

  void Hang(string detail, Slot slot)
  {
    Fail("hang", detail, -1, slot?.Iteration ?? Done, slot?.Frame, null);
    // A hung request keeps its session's gate, and the server could not shut down: the run ends here.
    Exit(3);
  }

  public void Exit(int code)
  {
    Console.Error.WriteLine($"The run stops: exit code {code}.");
    Console.Out.Flush();
    Console.Error.Flush();
    Environment.Exit(code);
  }
}

/// <summary>
/// The exceptions thrown anywhere in the process, first chance, whose types no protocol path expects: each is a site
/// to look at, even when something caught it. Expected are the protocol's own (WireFormatException,
/// ZoneTreeSqlException), cancellation, and the transport's when connections break.
/// </summary>
static class Unexpected
{
  sealed class Site
  {
    public long Count;
    public string Trace;
  }

  static readonly ConcurrentDictionary<string, Site> sites = new();
  // An exception an async method rethrows at each await it passes is seen again: only its first throw counts.
  static readonly ConditionalWeakTable<Exception, object> seen = [];

  [ThreadStatic]
  static bool inside;

  /// <summary>The last unexpected exception of a frame's work, which the frame's checks look at.</summary>
  public sealed class Witness
  {
    public Exception Exception;
    public string Site;
  }

  /// <summary>Set by a worker for each frame; it flows into the server's code that the frame runs.</summary>
  public static readonly AsyncLocal<Witness> Current = new();

  public static void Install() => AppDomain.CurrentDomain.FirstChanceException += Observe;

  static void Observe(object sender, FirstChanceExceptionEventArgs e)
  {
    var exception = e.Exception;
    if (inside || exception is WireFormatException or ZoneTreeSqlException or OperationCanceledException or SocketProtocolException
        or IOException or SocketException or Violation or HostFailure)
      return;
    if (seen.TryGetValue(exception, out _))
      return;
    seen.AddOrUpdate(exception, null);
    inside = true;
    try
    {
      var trace = new StackTrace(1, false);
      var where = "?";
      foreach (var frame in trace.GetFrames())
      {
        var method = frame.GetMethod();
        var ns = method?.DeclaringType?.Namespace ?? string.Empty;
        if (ns.StartsWith("ZoneTree.Sql", StringComparison.Ordinal) && !ns.StartsWith("ZoneTree.Sql.Server.Fuzz", StringComparison.Ordinal))
        {
          where = $"{method.DeclaringType.FullName}.{method.Name}";
          break;
        }
      }
      if (Current.Value is { } witness)
      {
        witness.Exception = exception;
        witness.Site = where;
      }
      else
        KnownBugs.Thrown(exception, where);
      var key = $"{exception.GetType().FullName} at {where}";
      var site = sites.GetOrAdd(key, _ => new Site { Trace = $"{exception.Message}\n{trace}" });
      Interlocked.Increment(ref site.Count);
      if (site.Count == 1)
        Console.Error.WriteLine($"unexpected exception (first time): {key}: {exception.Message}");
    }
    finally
    {
      inside = false;
    }
  }

  public static void Report(TextWriter output)
  {
    if (sites.IsEmpty)
    {
      output.WriteLine("Unexpected exceptions: none.");
      return;
    }
    output.WriteLine("Unexpected exceptions (first chance, caught or not), by site:");
    foreach (var (key, site) in sites.OrderByDescending(p => p.Value.Count))
    {
      output.WriteLine($"  {site.Count,10}  {key}");
      foreach (var line in site.Trace.Split('\n').Take(14))
        output.WriteLine($"              {line.TrimEnd()}");
    }
  }
}
