using System.Globalization;
using System.Text.Json.Serialization;
using ZoneTree.AbstractFileStream.SingleFile;
using ZoneTree.Exceptions;
using ZoneTree.Options;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>
/// The storage settings of the databases the daemon serves: ztsqld.json's <c>storage</c> for every one, and
/// <c>databases.&lt;name&gt;</c> for one, which overrides <c>storage</c>; what neither gives keeps ZoneTree.Sql's
/// default. They are ZoneTree.Sql's options (<see cref="ZoneTreeSqlOptions"/>), ZoneTree's among them under ZoneTree's
/// names, and, for a database in one file, its container's (<see cref="SingleFileOptions"/>). A database takes them
/// when it opens, at the daemon's start or when it is created, so a change takes a restart. _system keeps its own.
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
    var mark = errors.Count;
    Check(defaults, "storage", errors);
    var storageHolds = errors.Count == mark;
    if (storageHolds)
      Open(null, defaults, "storage", errors);
    // Names match as the server matches them, without regard to case.
    var own = new Dictionary<string, StorageModel>(StringComparer.OrdinalIgnoreCase);
    foreach (var (name, model) in databases ?? [])
    {
      if (string.IsNullOrWhiteSpace(name))
        errors.Add("databases: settings need the name of their database.");
      else if (!own.TryAdd(name, model))
        errors.Add($"databases: '{name}' has settings twice, its name in two cases.");
      mark = errors.Count;
      Check(model, $"databases.{name}", errors);
      if (storageHolds && errors.Count == mark)
        Open(defaults, model, $"databases.{name}", errors);
    }
    return new StorageSettings(defaults, own);
  }

  /// <summary>
  /// ZoneTree and ZoneTree.Sql check their options as a database opens, by rules they keep. A database in memory,
  /// opened with the settings and closed, finds what they refuse before the daemon opens any, and the error names
  /// the setting: ZoneTree's option names are the settings' names.
  /// </summary>
  static void Open(StorageModel defaults, StorageModel own, string path, List<string> errors)
  {
    if (own == null)
      return;
    var options = new ZoneTreeSqlOptions { InMemory = true };
    Apply(defaults, options);
    Apply(own, options);
    try
    {
      ZoneTreeSqlDatabase.Open(options).Dispose();
    }
    catch (InvalidOptionValueException e)
    {
      errors.Add($"{path}.{Key(e.Option)}: {Text(e.Value)} is not valid. {e.Rule}.");
    }
    catch (ArgumentOutOfRangeException e) when (typeof(ZoneTreeSqlMaintainerOptions).GetProperty(e.ParamName ?? "") != null)
    {
      // ZoneTree.Sql checks the maintainer's settings, which ZoneTree does not.
      var reason = e.Message.Split('\n')[0];
      var parameter = reason.IndexOf(" (Parameter ", StringComparison.Ordinal);
      errors.Add($"{path}.maintainerOptions.{Key(e.ParamName)}: {Text(e.ActualValue)} is not valid. " +
          (parameter < 0 ? reason : reason[..parameter]));
    }
    catch (Exception e)
    {
      errors.Add($"{path}: a database cannot open with these settings. {e.Message}");
    }
  }

  /// <summary>A ZoneTree option's name as a setting's: DiskSegmentOptions.KeyCacheSize, diskSegmentOptions.keyCacheSize.</summary>
  static string Key(string option) =>
      string.Join('.', option.Split('.').Select(part => part.Length == 0 ? part : char.ToLowerInvariant(part[0]) + part[1..]));

  static string Text(object value) => value switch
  {
    null => "null",
    IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
    _ => value.ToString(),
  };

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
    if (model.WriteConcurrency != null)
      options.WriteConcurrency = ParseWriteConcurrency(model.WriteConcurrency).Value;
    if (model.BusyTimeoutMs is { } busy)
      options.BusyTimeout = TimeSpan.FromMilliseconds(busy);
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
    if (model.MutableSegmentMaxItemCount is { } mutable)
      options.MutableSegmentMaxItemCount = mutable;
    if (model.DiskSegmentMaxItemCount is { } diskSegment)
      options.DiskSegmentMaxItemCount = diskSegment;
    if (model.DiskSegmentOptions is { } disk)
      Apply(disk, options.DiskSegmentOptions);
    if (model.MaintainerOptions is { } maintainer)
      Apply(maintainer, options.MaintainerOptions);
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

  static void Apply(DiskSegmentOptionsModel model, DiskSegmentOptions options)
  {
    if (model.Mode != null)
      options.Mode = ParseName<DiskSegmentMode>(model.Mode).Value;
    if (model.CompressionMethod != null)
      options.CompressionMethod = ParseName<CompressionMethod>(model.CompressionMethod).Value;
    if (model.CompressionLevel is { } level)
      options.CompressionLevel = level;
    if (model.CompressionBlockSize is { } block)
      options.CompressionBlockSize = (int)block;
    if (model.MaximumRecordCount is { } maximum)
      options.MaximumRecordCount = maximum;
    if (model.MinimumRecordCount is { } minimum)
      options.MinimumRecordCount = minimum;
    if (model.KeyCacheSize is { } keys)
      options.KeyCacheSize = keys;
    if (model.ValueCacheSize is { } values)
      options.ValueCacheSize = values;
    if (model.MaterializedEntryCacheSize is { } materialized)
      options.MaterializedEntryCacheSize = materialized;
    if (model.SearchHintPrefetchSize is { } hints)
      options.SearchHintPrefetchSize = hints;
    if (model.KeyCacheRecordLifetime is { } keyLifetime)
      options.KeyCacheRecordLifetime = keyLifetime;
    if (model.ValueCacheRecordLifetime is { } valueLifetime)
      options.ValueCacheRecordLifetime = valueLifetime;
    if (model.DefaultSparseArrayStepSize is { } sparse)
      options.DefaultSparseArrayStepSize = sparse;
  }

  static void Apply(MaintainerOptionsModel model, ZoneTreeSqlMaintainerOptions options)
  {
    if (model.MergeThreshold is { } threshold)
      options.MergeThreshold = threshold;
    if (model.MaximumReadOnlySegmentCount is { } readOnly)
      options.MaximumReadOnlySegmentCount = readOnly;
    if (model.MinimumBottomSegmentsToMerge is { } bottom)
      options.MinimumBottomSegmentsToMerge = bottom;
    if (model.BottomSegmentsSizeRatio is { } ratio)
      options.BottomSegmentsSizeRatio = ratio;
    if (model.EnableInactiveCacheCleanup is { } cleanup)
      options.EnableInactiveCacheCleanup = cleanup;
    if (model.BlockCacheLifetime is { } lifetime)
      options.BlockCacheLifetime = lifetime;
    if (model.InactiveBlockCacheCleanupInterval is { } cleanupInterval)
      options.InactiveBlockCacheCleanupInterval = cleanupInterval;
    if (model.EnablePeriodicCompaction is { } compaction)
      options.EnablePeriodicCompaction = compaction;
    if (model.PeriodicCompactionInterval is { } compactionInterval)
      options.PeriodicCompactionInterval = compactionInterval;
  }

  const long BlockSize = 4096;

  static void Check(StorageModel model, string path, List<string> errors)
  {
    if (model == null)
      return;
    if (model.Synchronous != null && ParseSynchronous(model.Synchronous) == null)
      errors.Add($"{path}.synchronous: '{model.Synchronous}' is off, normal or full.");
    Milliseconds(model.AutoSyncIntervalMs, $"{path}.autoSyncIntervalMs", "0 syncs only as synchronous says", errors);
    if (model.WriteConcurrency != null && ParseWriteConcurrency(model.WriteConcurrency) == null)
      errors.Add($"{path}.writeConcurrency: '{model.WriteConcurrency}' is optimistic or serialized.");
    Milliseconds(model.BusyTimeoutMs, $"{path}.busyTimeoutMs", "0 waits for no writer", errors);
    AtLeast(model.RowCacheSize, 0, $"{path}.rowCacheSize", errors);
    AtLeast(model.ScanCacheBudget, 0, $"{path}.scanCacheBudget", errors);
    if (model.OutOfRowThreshold is { } outOfRow && outOfRow is < 0 or > int.MaxValue)
      errors.Add($"{path}.outOfRowThreshold: {Bytes(outOfRow)} is not from 0 to {int.MaxValue} bytes.");
    AtLeast(model.ParallelScanThreshold, 0, $"{path}.parallelScanThreshold", errors);
    AtLeast(model.PlanBufferLimit, 0, $"{path}.planBufferLimit", errors);
    // ZoneTree's options: their ranges are ZoneTree's to check, as a database opens. Here, what cannot reach it.
    if (model.DiskSegmentOptions is { } disk)
    {
      var segments = path + ".diskSegmentOptions";
      Name<DiskSegmentMode>(disk.Mode, $"{segments}.mode", errors);
      Name<CompressionMethod>(disk.CompressionMethod, $"{segments}.compressionMethod", errors);
      if (disk.CompressionBlockSize is { } block && block is < 0 or > int.MaxValue)
        errors.Add($"{segments}.compressionBlockSize: {Bytes(block)} is not from 0 to {int.MaxValue} bytes.");
    }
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

  static void Name<T>(string text, string path, List<string> errors) where T : struct, Enum
  {
    if (text != null && ParseName<T>(text) == null)
      errors.Add($"{path}: '{text}' is {string.Join(" or ", Enum.GetNames<T>())}.");
  }

  /// <summary>A member of a ZoneTree enum by its name, without regard to case; numbers are no names.</summary>
  public static T? ParseName<T>(string text) where T : struct, Enum
  {
    var name = Enum.GetNames<T>().FirstOrDefault(name => string.Equals(name, text.Trim(), StringComparison.OrdinalIgnoreCase));
    return name == null ? null : Enum.Parse<T>(name);
  }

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

  /// <summary>"optimistic" (the default): writers run in parallel; "serialized": one writer at a time.</summary>
  public string WriteConcurrency { get; set; }

  /// <summary>How long a writer waits for another, in milliseconds; 5000 by default.</summary>
  public double? BusyTimeoutMs { get; set; }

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

  /// <summary>ZoneTree's MutableSegmentMaxItemCount: records in memory before the mutable segment moves forward; 1,000,000 by default.</summary>
  public int? MutableSegmentMaxItemCount { get; set; }

  /// <summary>ZoneTree's DiskSegmentMaxItemCount: a larger disk segment moves into the bottom segments; 20,000,000 by default.</summary>
  public int? DiskSegmentMaxItemCount { get; set; }

  /// <summary>ZoneTree's DiskSegmentOptions: the layout, compression, sparse arrays and caches of disk segments.</summary>
  public DiskSegmentOptionsModel DiskSegmentOptions { get; set; }

  /// <summary>ZoneTree's maintainer settings: merges, cache cleanup and periodic compaction.</summary>
  public MaintainerOptionsModel MaintainerOptions { get; set; }

  /// <summary>The container of a database in one file (a .ztdb file).</summary>
  public SingleFileModel SingleFile { get; set; }
}

/// <summary>
/// ZoneTree's <see cref="ZoneTree.Options.DiskSegmentOptions"/> under its names, every one optional, as ZoneTree
/// documents them. ZoneTree checks their ranges as a database opens.
/// </summary>
sealed class DiskSegmentOptionsModel
{
  /// <summary>"MultiPartDiskSegment" (the default) or "SingleDiskSegment".</summary>
  public string Mode { get; set; }

  /// <summary>"Zstd" (the default) or "None".</summary>
  public string CompressionMethod { get; set; }

  /// <summary>The compression level; Zstd's 1 by default.</summary>
  public int? CompressionLevel { get; set; }

  /// <summary>A compressed block's size, 1 MiB to 64 MiB; 4 MiB by default.</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? CompressionBlockSize { get; set; }

  /// <summary>The upper target record count of a multi-part disk segment's parts; 3,000,000 by default.</summary>
  public int? MaximumRecordCount { get; set; }

  /// <summary>The lower target record count of a multi-part disk segment's parts; 1,500,000 by default.</summary>
  public int? MinimumRecordCount { get; set; }

  /// <summary>Keys in the circular cache checked before the block cache; 1024 by default.</summary>
  public int? KeyCacheSize { get; set; }

  /// <summary>Values in the circular cache checked before the block cache; 1024 by default.</summary>
  public int? ValueCacheSize { get; set; }

  /// <summary>Materialized 16-entry chunks cached per decompressed disk block; 65,536 by default, 0 for none.</summary>
  public int? MaterializedEntryCacheSize { get; set; }

  /// <summary>Adjacent entries read ahead once sequential lookups show; 16 by default, 0 for none.</summary>
  public int? SearchHintPrefetchSize { get; set; }

  /// <summary>How long a cached key stays, as "hh:mm:ss"; 00:00:10 by default.</summary>
  public TimeSpan? KeyCacheRecordLifetime { get; set; }

  /// <summary>How long a cached value stays, as "hh:mm:ss"; 00:00:10 by default.</summary>
  public TimeSpan? ValueCacheRecordLifetime { get; set; }

  /// <summary>Every n-th disk record kept in memory to narrow searches; 64 by default (ZoneTree's is 1024), 0 for none.</summary>
  public int? DefaultSparseArrayStepSize { get; set; }
}

/// <summary>ZoneTree's maintainer settings (IMaintainer) under their names, every one optional.</summary>
sealed class MaintainerOptionsModel
{
  /// <summary>The record count in read-only segments that, once exceeded, starts a merge; 0 by default.</summary>
  public int? MergeThreshold { get; set; }

  /// <summary>The read-only segment count that, once exceeded, starts a merge; 64 by default.</summary>
  public int? MaximumReadOnlySegmentCount { get; set; }

  /// <summary>The number of bottom segments that merge size-tiered, below 2 never; 4 by default.</summary>
  public int? MinimumBottomSegmentsToMerge { get; set; }

  /// <summary>The size ratio of the bottom segments merge policy; 2 by default.</summary>
  public double? BottomSegmentsSizeRatio { get; set; }

  /// <summary>Releases unread disk blocks and cached records past their lifetimes; true by default.</summary>
  public bool? EnableInactiveCacheCleanup { get; set; }

  /// <summary>How long an unread disk block stays cached, as "hh:mm:ss"; 00:01:00 by default.</summary>
  public TimeSpan? BlockCacheLifetime { get; set; }

  /// <summary>How often the inactive caches are cleaned, as "hh:mm:ss"; 00:00:30 by default.</summary>
  public TimeSpan? InactiveBlockCacheCleanupInterval { get; set; }

  /// <summary>Moves the records in memory to disk every PeriodicCompactionInterval; true by default.</summary>
  public bool? EnablePeriodicCompaction { get; set; }

  /// <summary>The time between periodic compactions, as "hh:mm:ss"; 01:00:00 by default.</summary>
  public TimeSpan? PeriodicCompactionInterval { get; set; }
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
