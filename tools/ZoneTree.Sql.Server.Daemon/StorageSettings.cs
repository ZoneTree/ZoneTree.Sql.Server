using System.Globalization;
using System.Text.Json.Serialization;
using ZoneTree.AbstractFileStream.SingleFile;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>
/// The storage settings of the databases the daemon serves: ztsqld.json's <c>storage</c> for every one, and
/// <c>databases.&lt;name&gt;</c> for one, which overrides <c>storage</c>; what neither gives keeps ZoneTree.Sql's
/// default. They are ZoneTree.Sql's options (<see cref="ZoneTreeSqlOptions"/>) and, for a database in one file, its
/// container's (<see cref="SingleFileOptions"/>). A database takes them when it opens, at the daemon's start or when
/// it is created, so a change takes a restart. _system keeps its own.
/// </summary>
sealed class StorageSettings
{
  readonly StorageModel defaults;
  readonly Dictionary<string, StorageModel> databases;

  StorageSettings(StorageModel defaults, Dictionary<string, StorageModel> databases)
  {
    this.defaults = defaults;
    this.databases = databases;
  }

  /// <summary>No settings: every database keeps ZoneTree.Sql's defaults.</summary>
  public static StorageSettings None { get; } = new(null, new Dictionary<string, StorageModel>(StringComparer.OrdinalIgnoreCase));

  /// <summary>The settings, each checked; a problem goes to <paramref name="errors"/> with the setting's path.</summary>
  public static StorageSettings Validate(StorageModel defaults, Dictionary<string, StorageModel> databases, List<string> errors)
  {
    Check(defaults, "storage", errors);
    // Names match as the server matches them, without regard to case.
    var own = new Dictionary<string, StorageModel>(StringComparer.OrdinalIgnoreCase);
    foreach (var (name, model) in databases ?? [])
    {
      if (string.IsNullOrWhiteSpace(name))
        errors.Add("databases: settings need the name of their database.");
      else if (!own.TryAdd(name, model))
        errors.Add($"databases: '{name}' has settings twice, its name in two cases.");
      Check(model, $"databases.{name}", errors);
    }
    return new StorageSettings(defaults, own);
  }

  /// <summary>Gives the options of a database its settings: storage's, then its own.</summary>
  public void Apply(string database, ZoneTreeSqlOptions options)
  {
    Apply(defaults, options);
    if (databases.TryGetValue(database, out var own))
      Apply(own, options);
  }

  static void Apply(StorageModel model, ZoneTreeSqlOptions options)
  {
    if (model == null)
      return;
    if (model.Synchronous != null)
      options.Synchronous = ParseSynchronous(model.Synchronous).Value;
    if (model.AutoSyncIntervalMs is { } autoSync)
      options.AutoSyncInterval = TimeSpan.FromMilliseconds(autoSync);
    if (model.CheckpointIntervalSeconds is { } checkpoint)
      options.CheckpointInterval = TimeSpan.FromSeconds(checkpoint);
    if (model.WriteConcurrency != null)
      options.WriteConcurrency = ParseWriteConcurrency(model.WriteConcurrency).Value;
    if (model.BusyTimeoutMs is { } busy)
      options.BusyTimeout = TimeSpan.FromMilliseconds(busy);
    if (model.MutableSegmentMaxItemCount is { } mutable)
      options.MutableSegmentMaxItemCount = mutable;
    if (model.SparseArrayStepSize is { } sparse)
      options.SparseArrayStepSize = sparse;
    if (model.CompressDiskSegments is { } compress)
      options.CompressDiskSegments = compress;
    if (model.CompressionBlockSize is { } block)
      options.CompressionBlockSize = (int)block;
    if (model.KeyCacheSize is { } keys)
      options.KeyCacheSize = keys;
    if (model.ValueCacheSize is { } values)
      options.ValueCacheSize = values;
    if (model.RowCacheSize is { } rows)
      options.RowCacheSize = rows;
    if (model.ScanCacheBudget is { } scan)
      options.ScanCacheBudget = scan;
    if (model.IngestLargeTransactions is { } ingest)
      options.IngestLargeTransactions = ingest;
    if (model.OutOfRowThreshold is { } outOfRow)
      options.OutOfRowThreshold = (int)outOfRow;
    if (model.ParallelScanThreshold is { } parallel)
      options.ParallelScanThreshold = parallel;
    if (model.PlanBufferLimit is { } planBuffers)
      options.PlanBufferLimit = planBuffers;
    if (model.SingleFile is not { } file)
      return;
    // ZoneTree.Sql gives a database in one file the container's defaults when it has none of its own.
    var container = options.SingleFileOptions ??= new SingleFileOptions();
    if (file.MaximumExtentSize is { } extent)
      container.MaximumExtentSize = extent;
    if (file.JournalSize is { } journal)
      container.JournalSize = journal;
    if (file.RangeSyncLimit is { } rangeSync)
      container.RangeSyncLimit = rangeSync;
    if (file.WholeSyncThreshold is { } wholeSync)
      container.WholeSyncThreshold = wholeSync;
    if (file.TruncateThreshold is { } truncate)
      container.TruncateThreshold = truncate;
    if (file.MaximumPreallocation is { } preallocation)
      container.MaximumPreallocation = preallocation;
    if (file.PunchThreshold is { } punch)
      container.PunchThreshold = punch;
  }

  /// <summary>The longest checkpoint interval ZoneTree.Sql takes: int.MaxValue milliseconds.</summary>
  const double MaxCheckpointSeconds = int.MaxValue / 1000.0;

  const long MiB = 1L << 20;
  const long BlockSize = 4096;

  static void Check(StorageModel model, string path, List<string> errors)
  {
    if (model == null)
      return;
    if (model.Synchronous != null && ParseSynchronous(model.Synchronous) == null)
      errors.Add($"{path}.synchronous: '{model.Synchronous}' is off, normal or full.");
    Milliseconds(model.AutoSyncIntervalMs, $"{path}.autoSyncIntervalMs", "0 syncs only as synchronous says", errors);
    if (model.CheckpointIntervalSeconds is { } checkpoint && !(checkpoint >= 0 && checkpoint <= MaxCheckpointSeconds))
      errors.Add($"{path}.checkpointIntervalSeconds: {checkpoint.ToString(CultureInfo.InvariantCulture)} is not a number of seconds from 0 to " +
          $"{MaxCheckpointSeconds.ToString(CultureInfo.InvariantCulture)}; 0 turns periodic checkpoints off.");
    if (model.WriteConcurrency != null && ParseWriteConcurrency(model.WriteConcurrency) == null)
      errors.Add($"{path}.writeConcurrency: '{model.WriteConcurrency}' is optimistic or serialized.");
    Milliseconds(model.BusyTimeoutMs, $"{path}.busyTimeoutMs", "0 waits for no writer", errors);
    AtLeast(model.MutableSegmentMaxItemCount, 1, $"{path}.mutableSegmentMaxItemCount", errors);
    AtLeast(model.SparseArrayStepSize, 1, $"{path}.sparseArrayStepSize", errors);
    if (model.CompressionBlockSize is { } block && block is < MiB or > 64 * MiB)
      errors.Add($"{path}.compressionBlockSize: {Bytes(block)} is not from 1 MiB to 64 MiB.");
    AtLeast(model.KeyCacheSize, 1, $"{path}.keyCacheSize", errors);
    AtLeast(model.ValueCacheSize, 1, $"{path}.valueCacheSize", errors);
    AtLeast(model.RowCacheSize, 0, $"{path}.rowCacheSize", errors);
    AtLeast(model.ScanCacheBudget, 0, $"{path}.scanCacheBudget", errors);
    if (model.OutOfRowThreshold is { } outOfRow && outOfRow is < 0 or > int.MaxValue)
      errors.Add($"{path}.outOfRowThreshold: {Bytes(outOfRow)} is not from 0 to {int.MaxValue} bytes.");
    AtLeast(model.ParallelScanThreshold, 0, $"{path}.parallelScanThreshold", errors);
    AtLeast(model.PlanBufferLimit, 0, $"{path}.planBufferLimit", errors);
    if (model.SingleFile is not { } file)
      return;
    // As ZoneTree's single-file container checks them, so the daemon refuses them before a database opens.
    var single = path + ".singleFile";
    if (file.MaximumExtentSize is { } extent && (extent < BlockSize || extent % BlockSize != 0))
      errors.Add($"{single}.maximumExtentSize: {Bytes(extent)} is not a positive multiple of 4096 bytes.");
    if (file.JournalSize is { } journal && (journal < 16 * BlockSize || journal % BlockSize != 0 || journal > int.MaxValue / 2))
      errors.Add($"{single}.journalSize: {Bytes(journal)} is not a multiple of 4096 bytes from 64 KiB to 1 GiB.");
    AtLeast(file.RangeSyncLimit, 0, $"{single}.rangeSyncLimit", errors);
    AtLeast(file.TruncateThreshold, BlockSize, $"{single}.truncateThreshold", errors);
    if (file.MaximumPreallocation is { } preallocation && (preallocation < 0 || preallocation % BlockSize != 0))
      errors.Add($"{single}.maximumPreallocation: {Bytes(preallocation)} is not 0 or a positive multiple of 4096 bytes.");
    AtLeast(file.PunchThreshold, 0, $"{single}.punchThreshold", errors);
  }

  static void AtLeast(long? value, long least, string path, List<string> errors)
  {
    if (value is { } v && v < least)
      errors.Add($"{path}: {v.ToString(CultureInfo.InvariantCulture)} is less than {least.ToString(CultureInfo.InvariantCulture)}.");
  }

  static void Milliseconds(double? value, string path, string zero, List<string> errors)
  {
    if (value is { } v && !(v >= 0 && v <= int.MaxValue))
      errors.Add($"{path}: {v.ToString(CultureInfo.InvariantCulture)} is not a number of milliseconds from 0 to {int.MaxValue}; {zero}.");
  }

  static string Bytes(long bytes) => bytes.ToString(CultureInfo.InvariantCulture) + " bytes";

  public static SynchronousMode? ParseSynchronous(string text) => text.Trim().ToLowerInvariant() switch
  {
    "off" => SynchronousMode.Off,
    "normal" => SynchronousMode.Normal,
    "full" => SynchronousMode.Full,
    _ => null,
  };

  public static Sql.WriteConcurrency? ParseWriteConcurrency(string text) => text.Trim().ToLowerInvariant() switch
  {
    "optimistic" => Sql.WriteConcurrency.Optimistic,
    "serialized" => Sql.WriteConcurrency.Serialized,
    _ => null,
  };
}

/// <summary>
/// ztsqld.json's <c>storage</c>, and each database's entry in <c>databases</c>: ZoneTree.Sql's storage options, every
/// one optional. Sizes in bytes are numbers or strings with a unit ("4MiB").
/// </summary>
sealed class StorageModel
{
  /// <summary>How commits wait for the disk: "off", "normal" (the default) or "full".</summary>
  public string Synchronous { get; set; }

  /// <summary>Periodic WAL syncs, bounding what a power loss takes under normal; 0, the default, makes none.</summary>
  public double? AutoSyncIntervalMs { get; set; }

  /// <summary>How often the records in memory move to disk, in seconds; 3600 by default, 0 for never.</summary>
  public double? CheckpointIntervalSeconds { get; set; }

  /// <summary>"optimistic" (the default): writers run in parallel; "serialized": one writer at a time.</summary>
  public string WriteConcurrency { get; set; }

  /// <summary>How long a writer waits for another, in milliseconds; 5000 by default.</summary>
  public double? BusyTimeoutMs { get; set; }

  /// <summary>Records in the active memory segment before it moves toward disk; 1,000,000 by default.</summary>
  public int? MutableSegmentMaxItemCount { get; set; }

  /// <summary>Every n-th disk record kept in memory to narrow searches; 64 by default.</summary>
  public int? SparseArrayStepSize { get; set; }

  /// <summary>Zstd compression of disk segments; true by default.</summary>
  public bool? CompressDiskSegments { get; set; }

  /// <summary>A compressed disk block's size, 1 MiB to 64 MiB; 4 MiB by default.</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? CompressionBlockSize { get; set; }

  /// <summary>Key cache slots per disk segment part; 1024 by default.</summary>
  public int? KeyCacheSize { get; set; }

  /// <summary>Value cache slots per disk segment part; 1024 by default.</summary>
  public int? ValueCacheSize { get; set; }

  /// <summary>Rows and index entries kept for reads by key; 65,536 by default, 0 for none.</summary>
  public int? RowCacheSize { get; set; }

  /// <summary>Bytes a table scan reads through the block cache; no limit by default, 0 for none.</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? ScanCacheBudget { get; set; }

  /// <summary>Large inserts merged into the disk segment at their commit; true by default.</summary>
  public bool? IngestLargeTransactions { get; set; }

  /// <summary>The longest TEXT or BLOB value a row holds inline, in bytes; 4096 by default.</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? OutOfRowThreshold { get; set; }

  /// <summary>Stored records a scan must span before it runs in parallel; 100,000 by default.</summary>
  public long? ParallelScanThreshold { get; set; }

  /// <summary>The most memory a statement's plan keeps in its batches between executions; 16 MiB by default, 0 for no limit.</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? PlanBufferLimit { get; set; }

  /// <summary>The container of a database in one file (a .ztdb file).</summary>
  public SingleFileModel SingleFile { get; set; }
}

/// <summary>The options of a database's single-file container (<see cref="SingleFileOptions"/>), sizes in bytes.</summary>
sealed class SingleFileModel
{
  /// <summary>The largest extent a file gets at once, a multiple of 4096; 4 MiB by default.</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? MaximumExtentSize { get; set; }

  /// <summary>The journal of a new container, a multiple of 4096 from 64 KiB to 1 GiB; 1 MiB by default.</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? JournalSize { get; set; }

  /// <summary>The most unsynced data of one file a sync writes back alone; 1 MiB by default.</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? RangeSyncLimit { get; set; }

  /// <summary>Below this much unsynced data elsewhere, a sync syncs the whole container; 256 KiB by default, negative for never.</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? WholeSyncThreshold { get; set; }

  /// <summary>The free tail past the preallocation at which the file is truncated; 16 MiB by default.</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? TruncateThreshold { get; set; }

  /// <summary>The most space allocated ahead of the used part, a multiple of 4096; 256 MiB by default, 0 for none.</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? MaximumPreallocation { get; set; }

  /// <summary>Freed extents at least this large are punched out of the file; 0, the default, punches none.</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? PunchThreshold { get; set; }
}
