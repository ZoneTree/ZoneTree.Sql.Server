using System.Diagnostics;
using ZoneTree.Sql.Server.Slt;

// Runs sqllogictest files or directories through a ZoneTree.Sql.Server in this process, a fresh database and server
// per file, as ZoneTree.Sql's tools/ZoneTree.Sql.Slt runs them embedded:
//   dotnet run -c Release -- <file-or-directory>... [--both | --embedded] [--transport unix|tcp] [--socket path]
//       [--filter text] [--stop-on-first] [--batch-bytes N] [--failures N] [--quiet] [--slow ms]
// --both runs each record embedded too: both must match the expected result, and the remote result must be the
// embedded one byte for byte. --batch-bytes N caps the rows of a response and of each cursor batch at N bytes, so
// a tiny N streams every result. ZTSQL_OUT_OF_ROW_THRESHOLD=n and ZTSQL_SLT_DISK=1 run the reference's modes of
// those names; its other forced modes need ZoneTree.Sql's internals.
var options = new SltOptions();
var paths = new List<string>();
var maxFailures = 20;
var quiet = false;
var slow = 0;
string filter = null;
for (var i = 0; i < args.Length; ++i)
{
  switch (args[i])
  {
    case "--failures": maxFailures = int.Parse(args[++i]); break;
    case "--quiet": quiet = true; break;
    case "--slow": slow = int.Parse(args[++i]); break;
    case "--filter": filter = args[++i]; break;
    case "--stop-on-first": options.StopOnFirst = true; break;
    case "--both": options.Mode = SltMode.Both; break;
    case "--embedded": options.Mode = SltMode.Embedded; break;
    case "--transport": options.Transport = args[++i]; break;
    case "--socket": options.Socket = args[++i]; break;
    case "--batch-bytes": options.BatchBytes = int.Parse(args[++i]); break;
    default:
      if (args[i].StartsWith("--", StringComparison.Ordinal))
      {
        Console.Error.WriteLine($"Unknown option {args[i]}.");
        return 2;
      }
      paths.Add(args[i]);
      break;
  }
}
if (options.Transport is not ("unix" or "tcp"))
{
  Console.Error.WriteLine("--transport is unix or tcp.");
  return 2;
}
options.Socket ??= Path.Combine(Path.GetTempPath(), $"ztsql-slt-{Environment.ProcessId}.sock");
if (int.TryParse(Environment.GetEnvironmentVariable("ZTSQL_OUT_OF_ROW_THRESHOLD"), out var threshold))
  options.OutOfRowThreshold = threshold;
options.Disk = Environment.GetEnvironmentVariable("ZTSQL_SLT_DISK") == "1";
var files = paths.SelectMany(p => Directory.Exists(p)
    ? Directory.EnumerateFiles(p, "*.test", SearchOption.AllDirectories).Order()
    : (IEnumerable<string>)[p])
    .Where(f => filter == null || f.Contains(filter, StringComparison.Ordinal)).ToList();
var runner = new SltRunner(options, maxFailures) { SlowMilliseconds = slow };
int passed = 0, failed = 0, skipped = 0, queries = 0, statements = 0, cleanFiles = 0, differences = 0, embeddedFailed = 0;
var sw = Stopwatch.StartNew();
foreach (var file in files)
{
  SltRunner.Result r;
  try
  {
    r = await runner.RunFileAsync(file);
  }
  catch (Exception e)
  {
    Console.WriteLine($"{file}: CRASH {e.GetType().Name}: {e.Message}");
    ++failed;
    if (options.StopOnFirst)
      break;
    continue;
  }
  passed += r.Passed;
  failed += r.Failed;
  skipped += r.Skipped;
  queries += r.Queries;
  statements += r.Statements;
  differences += r.Differences;
  embeddedFailed += r.EmbeddedFailed;
  if (r.Failed == 0 && r.Differences == 0)
    ++cleanFiles;
  if (!quiet || r.Failed > 0 || r.Differences > 0)
    Console.WriteLine($"{file}: {r.Passed} passed, {r.Failed} failed, {r.Skipped} skipped" +
        (options.Mode == SltMode.Both ? $"; {r.Differences} differ from embedded, {r.EmbeddedFailed} failed embedded" : ""));
  foreach (var f in r.Failures)
    Console.WriteLine("  " + f);
  if (options.StopOnFirst && r.Failed + r.Differences > 0)
    break;
}
var total = passed + failed;
var engines = options.Mode switch
{
  SltMode.Embedded => "embedded",
  SltMode.Both => $"remote ({options.Transport}) and embedded",
  _ => $"remote ({options.Transport})",
};
Console.WriteLine($"{engines}; out-of-row threshold {options.OutOfRowThreshold}" + (options.Disk ? "; on disk" : "") +
    (options.BatchBytes > 0 ? $"; batches of {options.BatchBytes} bytes" : ""));
Console.WriteLine($"files {files.Count} ({cleanFiles} clean), records {total:N0}: {passed:N0} passed ({100.0 * passed / Math.Max(1, total):F2}%), {failed:N0} failed, {skipped:N0} skipped; {queries:N0} queries, {statements:N0} statements; {sw.Elapsed.TotalSeconds:F1} s" +
    (options.Mode == SltMode.Both ? $"; {differences:N0} differ from embedded, {embeddedFailed:N0} failed embedded" : ""));
return failed == 0 && differences == 0 ? 0 : 1;
