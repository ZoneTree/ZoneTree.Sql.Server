using System.Diagnostics;
using System.Globalization;
using ZoneTree.Sql.Server.Fuzz;

// Fuzzes the protocol of a ZoneTree.Sql.Server that runs in this process:
//   dotnet ZoneTree.Sql.Server.Fuzz.dll [--mode handler|socket|both] [--frames N] [--socket-frames N] [--seed S]
//       [--parallel P] [--first-worker W] [--max-nesting N] [--hang-seconds N] [--progress seconds] [--out directory]
//       [--stop-on-failure] [--trace] [--replay trace]
// handler calls the server's request handler directly; socket sends PureGate.Socket frames over TCP and a Unix socket,
// and raw bytes, cancels, deadlines and cut connections. A failure prints its seed, worker and frame, and writes the
// frame and the worker's last frames under --out ($TMPDIR/ztsql-fuzz by default). --trace writes every frame of each
// worker there, and --replay sends a trace's frames again, to a new server. The exit code is 0 when nothing failed.
// An Internal error that one of ZoneTree.Sql's bugs in KnownBugs.cs made is counted, not failed (none is listed now).
// SQL is nested at most --max-nesting (2000) deep, past ZoneTree.Sql's limit of 400 levels, which must refuse it.
var options = new Options();
for (var i = 0; i < args.Length; ++i)
{
  string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
  switch (args[i])
  {
    case "--mode": options.Mode = Value(); break;
    case "--frames": options.Frames = long.Parse(Value().Replace("_", ""), CultureInfo.InvariantCulture); break;
    case "--socket-frames": options.SocketFrames = long.Parse(Value().Replace("_", ""), CultureInfo.InvariantCulture); break;
    case "--seed": options.Seed = ulong.Parse(Value(), CultureInfo.InvariantCulture); break;
    case "--parallel": options.Parallel = int.Parse(Value(), CultureInfo.InvariantCulture); break;
    case "--first-worker": options.FirstWorker = int.Parse(Value(), CultureInfo.InvariantCulture); break;
    case "--max-nesting": options.MaxNesting = int.Parse(Value(), CultureInfo.InvariantCulture); break;
    case "--hang-seconds": options.HangSeconds = int.Parse(Value(), CultureInfo.InvariantCulture); break;
    case "--progress": options.ProgressSeconds = int.Parse(Value(), CultureInfo.InvariantCulture); break;
    case "--out": options.Out = Value(); break;
    case "--stop-on-failure": options.StopOnFailure = true; break;
    case "--trace": options.Trace = true; break;
    case "--replay": options.Replay = Value(); options.Parallel = 1; break;
    default:
      Console.Error.WriteLine($"Unknown option {args[i]}. Options: --mode handler|socket|both, --frames N, --socket-frames N, --seed S, "
          + "--parallel P, --first-worker W, --max-nesting N, --hang-seconds N, --progress seconds, --out directory, --stop-on-failure, "
          + "--trace, --replay trace.");
      return 2;
  }
}
if (options.Mode is not ("handler" or "socket" or "both") || options.Parallel < 1)
{
  Console.Error.WriteLine("--mode is handler, socket or both; --parallel is at least 1.");
  return 2;
}
if (options.Seed == 0)
  options.Seed = (ulong)Random.Shared.NextInt64(1, long.MaxValue);
if (options.SocketFrames < 0)
  options.SocketFrames = options.Mode == "socket" ? options.Frames : options.Frames / 20;
options.Out ??= Path.Combine(Path.GetTempPath(), "ztsql-fuzz");

Unexpected.Install();
var run = new Run(options);
Console.WriteLine($"seed {options.Seed}, mode {options.Mode}, {options.Frames:N0} handler frames, {options.SocketFrames:N0} socket frames, "
    + $"{options.Parallel} workers from {options.FirstWorker}, nesting up to {options.MaxNesting}, failures under {options.Out}");
var fuzz = await FuzzServer.StartAsync(options.Out);
var control = new ControlSession(fuzz, run);
using var stopControl = new CancellationTokenSource();
var controlling = control.RunAsync(stopControl.Token);
var total = Stopwatch.StartNew();
var summary = new List<string>();
var leftOpen = new List<Worker>();

if (options.Mode is "handler" or "both")
  await FuzzAsync("handler", options.Frames, socket: false);
if (options.Mode is "socket" or "both" && !run.Stop.IsCancellationRequested)
  await FuzzAsync("socket", options.SocketFrames, socket: true);

// The control session's last answer, then the server's end: a drain while the fuzzing clients' sessions are still open,
// with their transactions and cursors, then the connections close and the server shuts down.
stopControl.Cancel();
await Within("the control session's end", controlling, 60);
run.SampleHeap();
await Within("the drain", fuzz.Server.DrainAsync(TimeSpan.FromSeconds(5)), 60);
foreach (var worker in leftOpen)
  await Within("a connection's close", worker.DisposeAsync(), 60);
await Settled("the connections close", () => fuzz.Server.ConnectionCount == 0 && fuzz.Server.SessionCount == 0);
await Within("the server's shutdown", fuzz.Server.DisposeAsync().AsTask(), 60);
if (fuzz.Server.SessionCount != 0 || fuzz.Server.ConnectionCount != 0)
  run.Fail("shutdown", $"{fuzz.Server.SessionCount} sessions and {fuzz.Server.ConnectionCount} connections stayed after the server's shutdown", -1, 0, null, null);
foreach (var problem in fuzz.IntegrityProblems())
  run.Fail("integrity", problem, -1, 0, null, null);
if (fuzz.Host.Misuse != null)
  run.Fail("fuzzer", fuzz.Host.Misuse, -1, 0, null, null);
CheckHeap();
fuzz.DisposeDatabases();

Console.WriteLine();
Console.WriteLine($"seed {options.Seed}: {string.Join("; ", summary)}; {total.Elapsed:hh\\:mm\\:ss} in all");
Console.WriteLine($"control session: {control.Queries:N0} answers, {control.Reopened} sessions opened again after a kill");
Console.WriteLine($"slow statements logged: {fuzz.SlowStatements:N0}; backups: {fuzz.Host.Backups:N0}");
Console.WriteLine("Outcomes:");
foreach (var (key, count) in run.Tally.OrderBy(p => p.Key, StringComparer.Ordinal))
  Console.WriteLine($"  {count,14:N0}  {key}");
Console.WriteLine("Live heap after full collections (frames, MiB): " + string.Join(", ", run.Heap.Select(h => $"{h.Frames:N0}: {h.Bytes >> 20}")));
Unexpected.Report(Console.Out);
if (run.Failures == 0)
{
  Console.WriteLine("No failures.");
  return 0;
}
Console.WriteLine($"{run.Failures} failures:");
foreach (var (key, count) in run.FailureKinds)
  Console.WriteLine($"  {count,8}  {key}");
return 1;

async Task FuzzAsync(string mode, long frames, bool socket)
{
  run.Begin(mode, frames);
  var workers = new List<Worker>();
  for (var i = 0; i < options.Parallel; ++i)
  {
    var worker = new Worker(options.FirstWorker + i, run, fuzz, socket);
    await worker.ConnectAsync();
    workers.Add(worker);
  }
  using var done = new CancellationTokenSource();
  var clock = Stopwatch.StartNew();
  string Progress() =>
      $"{mode}: {run.Done:N0} of {frames:N0} frames, {run.Done / Math.Max(1, clock.Elapsed.TotalSeconds):N0}/s, {run.Failures} failures, "
      + $"control {control.Queries:N0} answers, heap {GC.GetTotalMemory(false) >> 20} MiB, {fuzz.Server.SessionCount} sessions, "
      + $"{fuzz.Server.ConnectionCount} connections";
  var watching = run.WatchAsync([.. workers.SelectMany(w => w.Slots)], control, fuzz, Progress, done.Token);
  var probing = ProbeAsync(done.Token);
  await Task.WhenAll(workers.Select(w => Task.Run(w.RunAsync)));
  clock.Stop();
  done.Cancel();
  await watching;
  await probing;
  Console.WriteLine(Progress());
  summary.Add($"{mode}: {run.Done:N0} frames in {clock.Elapsed:hh\\:mm\\:ss} ({run.Done / Math.Max(1, clock.Elapsed.TotalSeconds):N0}/s)");
  if (mode == "handler" && options.Mode == "both")
  {
    // The connections close: the server ends their sessions, and only the control session's stays.
    foreach (var worker in workers)
      await worker.DisposeAsync();
    await Settled("the handler connections close", () => fuzz.Server.ConnectionCount == 1 && fuzz.Server.SessionCount == 1);
  }
  else
    leftOpen.AddRange(workers);
}

// New connections keep logging in and answering while the fuzzing runs, over TCP and the Unix socket.
async Task ProbeAsync(CancellationToken done)
{
  var unix = false;
  while (!done.IsCancellationRequested)
  {
    try
    {
      await Task.Delay(5000, done);
    }
    catch (OperationCanceledException)
    {
      return;
    }
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try
    {
      await fuzz.ProbeAsync(unix = !unix, timeout.Token);
    }
    catch (Exception e)
    {
      run.Fail("new connection", $"{(unix ? "Unix socket" : "TCP")}: {e.GetType().Name}: {e.Message}", -1, run.Done, null, null);
    }
  }
}

async Task Within(string what, Task task, int seconds)
{
  try
  {
    await task.WaitAsync(TimeSpan.FromSeconds(seconds));
  }
  catch (TimeoutException)
  {
    run.Fail("hang", $"{what} did not complete in {seconds} s", -1, 0, null, null);
    run.Exit(3);
  }
  catch (Exception e)
  {
    run.Fail("shutdown", $"{what} failed: {e}", -1, 0, null, null);
  }
}

async Task Settled(string what, Func<bool> condition)
{
  for (var i = 0; i < 400 && !condition(); ++i)
    await Task.Delay(50);
  if (!condition())
    run.Fail("leak", $"{what}: {fuzz.Server.ConnectionCount} connections and {fuzz.Server.SessionCount} sessions stay", -1, 0, null, null);
}

// The live heap must not grow over the run: its last sample against the largest of the run's first third, after the
// first (the warm-up), with room for the databases' own growth.
void CheckHeap()
{
  var samples = run.Heap;
  if (samples.Count < 4)
    return;
  var early = samples.Skip(1).Take(Math.Max(1, samples.Count / 3)).Max(s => s.Bytes);
  var last = samples[^1].Bytes;
  if (last > 2 * early + (256L << 20))
    run.Fail("memory", $"the live heap grew from {early >> 20} MiB to {last >> 20} MiB", -1, 0, null, null);
}
