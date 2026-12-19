using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>
/// The daemon's settings, validated: <c>ztsqld.json</c>, then environment variables, then command-line flags, each
/// overriding the one before.
/// </summary>
sealed class DaemonConfig
{
  public const string SchemaUrl = "https://raw.githubusercontent.com/ZoneTree/ZoneTree.Sql.Server/main/schemas/ztsqld.schema.json";
  public const string MissingDataRoot = "No data root: set dataRoot in ztsqld.json, ZTSQLD_DATA_ROOT, or --data.";
  public const int DefaultPort = 9663;
  public const string DefaultListen = "127.0.0.1:9663";
  public const int DefaultMaxConnections = 1024;
  public const int DefaultMaxActiveSessionsPerConnection = 256;
  public const double DefaultDrainTimeoutSeconds = 30;

  /// <summary>The file the settings were read from; null when none was.</summary>
  public string ConfigFile { get; private init; }

  /// <summary>The data root, a full path.</summary>
  public string DataRoot { get; private init; }

  /// <summary>The endpoints as written, and as parsed.</summary>
  public IReadOnlyList<string> Listen { get; private init; }

  public IReadOnlyList<EndPoint> EndPoints { get; private init; }

  public string TlsPfx { get; private init; }

  public string TlsPassword { get; private init; }

  public string TlsCertificate { get; private init; }

  public string TlsKey { get; private init; }

  /// <summary>Whether TLS endpoints require a client certificate, and whether it must name the user.</summary>
  public ZoneTreeSqlClientCertificateMode TlsClientCertificates { get; private init; }

  /// <summary>A PEM file of the authorities trusted for client certificates; null without client certificates.</summary>
  public string TlsClientCa { get; private init; }

  public int MaxConnections { get; private init; }

  public int MaxActiveSessionsPerConnection { get; private init; }

  public long MaxQueryMemoryLimit { get; private init; }

  public int MaxDegreeOfParallelism { get; private init; }

  public bool AllowPlaintextNetworkAccess { get; private init; }

  /// <summary>Unix socket clients log in as the user named as their operating system user (Linux and macOS).</summary>
  public bool UnixPeerLogins { get; private init; }

  public TimeSpan DrainTimeout { get; private init; }

  /// <summary>Requests that run longer are logged, with their SQL; zero logs none.</summary>
  public TimeSpan SlowStatementThreshold { get; private init; }

  /// <summary>The databases' storage settings: storage, and databases.&lt;name&gt; for one.</summary>
  public StorageSettings Storage { get; private init; } = StorageSettings.None;

  /// <summary>
  /// A setting: its command-line flag, its environment variable, and how a string value of either applies.
  /// The file's property of the same name is in <see cref="ConfigFile"/>.
  /// </summary>
  sealed record Setting(string Flag, string Variable, Action<ConfigFileModel, string> Apply, bool IsSwitch = false, bool IsList = false);

  /// <summary>Every setting the environment and the flags may give.</summary>
  static readonly Setting[] Settings =
  [
    new("data", "ZTSQLD_DATA_ROOT", static (c, v) => c.DataRoot = v),
    new("listen", "ZTSQLD_LISTEN", static (c, v) => c.Listen = [.. v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)], IsList: true),
    new("tls-pfx", "ZTSQLD_TLS_PFX", static (c, v) => Tls(c).Pfx = v),
    new("tls-password", "ZTSQLD_TLS_PASSWORD", static (c, v) => Tls(c).Password = v),
    new("tls-certificate", "ZTSQLD_TLS_CERTIFICATE", static (c, v) => Tls(c).Certificate = v),
    new("tls-key", "ZTSQLD_TLS_KEY", static (c, v) => Tls(c).Key = v),
    new("tls-client-certificates", "ZTSQLD_TLS_CLIENT_CERTIFICATES", static (c, v) => Tls(c).ClientCertificates = v),
    new("tls-client-ca", "ZTSQLD_TLS_CLIENT_CA", static (c, v) => Tls(c).ClientCa = v),
    new("max-connections", "ZTSQLD_MAX_CONNECTIONS", static (c, v) => c.MaxConnections = Integer(v)),
    new("max-active-sessions-per-connection", "ZTSQLD_MAX_ACTIVE_SESSIONS_PER_CONNECTION", static (c, v) => c.MaxActiveSessionsPerConnection = Integer(v)),
    new("max-query-memory-limit", "ZTSQLD_MAX_QUERY_MEMORY_LIMIT", static (c, v) => c.MaxQueryMemoryLimit = ByteSize.Parse(v)),
    new("max-degree-of-parallelism", "ZTSQLD_MAX_DEGREE_OF_PARALLELISM", static (c, v) => c.MaxDegreeOfParallelism = Integer(v)),
    new("allow-plaintext-network-access", "ZTSQLD_ALLOW_PLAINTEXT_NETWORK_ACCESS", static (c, v) => c.AllowPlaintextNetworkAccess = Boolean(v), IsSwitch: true),
    new("unix-peer-logins", "ZTSQLD_UNIX_PEER_LOGINS", static (c, v) => c.UnixPeerLogins = Boolean(v), IsSwitch: true),
    new("drain-timeout", "ZTSQLD_DRAIN_TIMEOUT", static (c, v) => c.DrainTimeoutSeconds = Seconds(v)),
    new("slow-statement-ms", "ZTSQLD_SLOW_STATEMENT_MS", static (c, v) => c.SlowStatementMs = Milliseconds(v)),
    // ztsqld.json's storage: every database's, under databases.<name> for one, which only the file gives.
    new("storage-synchronous", "ZTSQLD_STORAGE_SYNCHRONOUS", static (c, v) => StorageOf(c).Synchronous = v),
    new("storage-auto-sync-interval-ms", "ZTSQLD_STORAGE_AUTO_SYNC_INTERVAL_MS", static (c, v) => StorageOf(c).AutoSyncIntervalMs = Milliseconds(v)),
    new("storage-write-concurrency", "ZTSQLD_STORAGE_WRITE_CONCURRENCY", static (c, v) => StorageOf(c).WriteConcurrency = v),
    new("storage-busy-timeout-ms", "ZTSQLD_STORAGE_BUSY_TIMEOUT_MS", static (c, v) => StorageOf(c).BusyTimeoutMs = Milliseconds(v)),
    new("storage-row-cache-size", "ZTSQLD_STORAGE_ROW_CACHE_SIZE", static (c, v) => StorageOf(c).RowCacheSize = Integer(v)),
    new("storage-scan-cache-budget", "ZTSQLD_STORAGE_SCAN_CACHE_BUDGET", static (c, v) => StorageOf(c).ScanCacheBudget = ByteSize.Parse(v)),
    new("storage-ingest-large-transactions", "ZTSQLD_STORAGE_INGEST_LARGE_TRANSACTIONS", static (c, v) => StorageOf(c).IngestLargeTransactions = Boolean(v)),
    new("storage-out-of-row-threshold", "ZTSQLD_STORAGE_OUT_OF_ROW_THRESHOLD", static (c, v) => StorageOf(c).OutOfRowThreshold = ByteSize.Parse(v)),
    new("storage-parallel-scan-threshold", "ZTSQLD_STORAGE_PARALLEL_SCAN_THRESHOLD", static (c, v) => StorageOf(c).ParallelScanThreshold = Long(v)),
    new("storage-plan-buffer-limit", "ZTSQLD_STORAGE_PLAN_BUFFER_LIMIT", static (c, v) => StorageOf(c).PlanBufferLimit = ByteSize.Parse(v)),
    // ZoneTree's options, under ZoneTree's names.
    new("storage-mutable-segment-max-item-count", "ZTSQLD_STORAGE_MUTABLE_SEGMENT_MAX_ITEM_COUNT", static (c, v) => StorageOf(c).MutableSegmentMaxItemCount = Integer(v)),
    new("storage-disk-segment-max-item-count", "ZTSQLD_STORAGE_DISK_SEGMENT_MAX_ITEM_COUNT", static (c, v) => StorageOf(c).DiskSegmentMaxItemCount = Integer(v)),
    new("storage-disk-segment-options-mode", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_MODE", static (c, v) => DiskSegmentOptionsOf(c).Mode = v),
    new("storage-disk-segment-options-compression-method", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_COMPRESSION_METHOD", static (c, v) => DiskSegmentOptionsOf(c).CompressionMethod = v),
    new("storage-disk-segment-options-compression-level", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_COMPRESSION_LEVEL", static (c, v) => DiskSegmentOptionsOf(c).CompressionLevel = Integer(v)),
    new("storage-disk-segment-options-compression-block-size", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_COMPRESSION_BLOCK_SIZE", static (c, v) => DiskSegmentOptionsOf(c).CompressionBlockSize = ByteSize.Parse(v)),
    new("storage-disk-segment-options-maximum-record-count", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_MAXIMUM_RECORD_COUNT", static (c, v) => DiskSegmentOptionsOf(c).MaximumRecordCount = Integer(v)),
    new("storage-disk-segment-options-minimum-record-count", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_MINIMUM_RECORD_COUNT", static (c, v) => DiskSegmentOptionsOf(c).MinimumRecordCount = Integer(v)),
    new("storage-disk-segment-options-key-cache-size", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_KEY_CACHE_SIZE", static (c, v) => DiskSegmentOptionsOf(c).KeyCacheSize = Integer(v)),
    new("storage-disk-segment-options-value-cache-size", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_VALUE_CACHE_SIZE", static (c, v) => DiskSegmentOptionsOf(c).ValueCacheSize = Integer(v)),
    new("storage-disk-segment-options-materialized-entry-cache-size", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_MATERIALIZED_ENTRY_CACHE_SIZE", static (c, v) => DiskSegmentOptionsOf(c).MaterializedEntryCacheSize = Integer(v)),
    new("storage-disk-segment-options-search-hint-prefetch-size", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_SEARCH_HINT_PREFETCH_SIZE", static (c, v) => DiskSegmentOptionsOf(c).SearchHintPrefetchSize = Integer(v)),
    new("storage-disk-segment-options-key-cache-record-lifetime", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_KEY_CACHE_RECORD_LIFETIME", static (c, v) => DiskSegmentOptionsOf(c).KeyCacheRecordLifetime = Time(v)),
    new("storage-disk-segment-options-value-cache-record-lifetime", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_VALUE_CACHE_RECORD_LIFETIME", static (c, v) => DiskSegmentOptionsOf(c).ValueCacheRecordLifetime = Time(v)),
    new("storage-disk-segment-options-default-sparse-array-step-size", "ZTSQLD_STORAGE_DISK_SEGMENT_OPTIONS_DEFAULT_SPARSE_ARRAY_STEP_SIZE", static (c, v) => DiskSegmentOptionsOf(c).DefaultSparseArrayStepSize = Integer(v)),
    new("storage-maintainer-options-merge-threshold", "ZTSQLD_STORAGE_MAINTAINER_OPTIONS_MERGE_THRESHOLD", static (c, v) => MaintainerOptionsOf(c).MergeThreshold = Integer(v)),
    new("storage-maintainer-options-maximum-read-only-segment-count", "ZTSQLD_STORAGE_MAINTAINER_OPTIONS_MAXIMUM_READ_ONLY_SEGMENT_COUNT", static (c, v) => MaintainerOptionsOf(c).MaximumReadOnlySegmentCount = Integer(v)),
    new("storage-maintainer-options-minimum-bottom-segments-to-merge", "ZTSQLD_STORAGE_MAINTAINER_OPTIONS_MINIMUM_BOTTOM_SEGMENTS_TO_MERGE", static (c, v) => MaintainerOptionsOf(c).MinimumBottomSegmentsToMerge = Integer(v)),
    new("storage-maintainer-options-bottom-segments-size-ratio", "ZTSQLD_STORAGE_MAINTAINER_OPTIONS_BOTTOM_SEGMENTS_SIZE_RATIO", static (c, v) => MaintainerOptionsOf(c).BottomSegmentsSizeRatio = Number(v)),
    new("storage-maintainer-options-enable-inactive-cache-cleanup", "ZTSQLD_STORAGE_MAINTAINER_OPTIONS_ENABLE_INACTIVE_CACHE_CLEANUP", static (c, v) => MaintainerOptionsOf(c).EnableInactiveCacheCleanup = Boolean(v)),
    new("storage-maintainer-options-block-cache-lifetime", "ZTSQLD_STORAGE_MAINTAINER_OPTIONS_BLOCK_CACHE_LIFETIME", static (c, v) => MaintainerOptionsOf(c).BlockCacheLifetime = Time(v)),
    new("storage-maintainer-options-inactive-block-cache-cleanup-interval", "ZTSQLD_STORAGE_MAINTAINER_OPTIONS_INACTIVE_BLOCK_CACHE_CLEANUP_INTERVAL", static (c, v) => MaintainerOptionsOf(c).InactiveBlockCacheCleanupInterval = Time(v)),
    new("storage-maintainer-options-enable-periodic-compaction", "ZTSQLD_STORAGE_MAINTAINER_OPTIONS_ENABLE_PERIODIC_COMPACTION", static (c, v) => MaintainerOptionsOf(c).EnablePeriodicCompaction = Boolean(v)),
    new("storage-maintainer-options-periodic-compaction-interval", "ZTSQLD_STORAGE_MAINTAINER_OPTIONS_PERIODIC_COMPACTION_INTERVAL", static (c, v) => MaintainerOptionsOf(c).PeriodicCompactionInterval = Time(v)),
    new("storage-single-file-maximum-extent-size", "ZTSQLD_STORAGE_SINGLE_FILE_MAXIMUM_EXTENT_SIZE", static (c, v) => SingleFileOf(c).MaximumExtentSize = ByteSize.Parse(v)),
    new("storage-single-file-journal-size", "ZTSQLD_STORAGE_SINGLE_FILE_JOURNAL_SIZE", static (c, v) => SingleFileOf(c).JournalSize = ByteSize.Parse(v)),
    new("storage-single-file-range-sync-limit", "ZTSQLD_STORAGE_SINGLE_FILE_RANGE_SYNC_LIMIT", static (c, v) => SingleFileOf(c).RangeSyncLimit = ByteSize.Parse(v)),
    new("storage-single-file-whole-sync-threshold", "ZTSQLD_STORAGE_SINGLE_FILE_WHOLE_SYNC_THRESHOLD", static (c, v) => SingleFileOf(c).WholeSyncThreshold = ByteSize.Parse(v)),
    new("storage-single-file-truncate-threshold", "ZTSQLD_STORAGE_SINGLE_FILE_TRUNCATE_THRESHOLD", static (c, v) => SingleFileOf(c).TruncateThreshold = ByteSize.Parse(v)),
    new("storage-single-file-maximum-preallocation", "ZTSQLD_STORAGE_SINGLE_FILE_MAXIMUM_PREALLOCATION", static (c, v) => SingleFileOf(c).MaximumPreallocation = ByteSize.Parse(v)),
    new("storage-single-file-punch-threshold", "ZTSQLD_STORAGE_SINGLE_FILE_PUNCH_THRESHOLD", static (c, v) => SingleFileOf(c).PunchThreshold = ByteSize.Parse(v)),
  ];

  /// <summary>The flags of <c>run</c>: the settings', and <c>config</c>.</summary>
  public static IEnumerable<(string Flag, bool IsSwitch, bool IsList)> Flags =>
      Settings.Select(s => (s.Flag, s.IsSwitch, s.IsList)).Prepend(("config", false, false));

  /// <summary>The environment variables that configure a server.</summary>
  public static IEnumerable<string> Variables => Settings.Select(s => s.Variable).Prepend("ZTSQLD_CONFIG");

  public static string VariableFor(string flag) => Settings.First(s => s.Flag == flag).Variable;

  static TlsModel Tls(ConfigFileModel c) => c.Tls ??= new TlsModel();

  static StorageModel StorageOf(ConfigFileModel c) => c.Storage ??= new StorageModel();

  static SingleFileModel SingleFileOf(ConfigFileModel c) => StorageOf(c).SingleFile ??= new SingleFileModel();

  static DiskSegmentOptionsModel DiskSegmentOptionsOf(ConfigFileModel c) => StorageOf(c).DiskSegmentOptions ??= new DiskSegmentOptionsModel();

  static MaintainerOptionsModel MaintainerOptionsOf(ConfigFileModel c) => StorageOf(c).MaintainerOptions ??= new MaintainerOptionsModel();

  /// <summary>
  /// Reads and validates the settings. The file is <c>--config</c>, else <c>ZTSQLD_CONFIG</c>, else
  /// <c>ztsqld.json</c> in the data root that the flags or the environment name, else <c>ztsqld.json</c> in the
  /// current directory, when one of them exists; without one, the environment and the flags say everything.
  /// Throws <see cref="DaemonConfigException"/> listing every problem.
  /// </summary>
  public static DaemonConfig Load(IReadOnlyDictionary<string, List<string>> flags, Func<string, string> environment)
  {
    var errors = new List<string>();
    var path = Value(flags, "config") ?? environment("ZTSQLD_CONFIG");
    if (path == null)
    {
      var root = Value(flags, "data") ?? environment("ZTSQLD_DATA_ROOT");
      var candidates = root != null ? new[] { Path.Combine(root, "ztsqld.json"), "ztsqld.json" } : ["ztsqld.json"];
      path = candidates.FirstOrDefault(File.Exists);
    }
    else if (!File.Exists(path))
      errors.Add($"The configuration file '{path}' does not exist.");

    var model = new ConfigFileModel();
    if (path != null && errors.Count == 0)
    {
      try
      {
        model = JsonSerializer.Deserialize(File.ReadAllText(path), ConfigJson.Default.ConfigFileModel) ?? new ConfigFileModel();
      }
      catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
      {
        errors.Add($"{path}: {e.Message}");
      }
    }

    foreach (var setting in Settings)
    {
      var value = environment(setting.Variable);
      if (value != null)
        Apply(setting, model, value, setting.Variable, errors);
    }
    foreach (var setting in Settings)
    {
      if (!flags.TryGetValue(setting.Flag, out var values))
        continue;
      if (setting.IsList)
        Apply(setting, model, string.Join(',', values), "--" + setting.Flag, errors);
      else
        Apply(setting, model, values[^1], "--" + setting.Flag, errors);
    }
    if (errors.Count > 0)
      throw new DaemonConfigException(errors);
    return Validate(model, path);
  }

  static string Value(IReadOnlyDictionary<string, List<string>> flags, string flag) =>
      flags.TryGetValue(flag, out var values) ? values[^1] : null;

  static void Apply(Setting setting, ConfigFileModel model, string value, string source, List<string> errors)
  {
    try
    {
      setting.Apply(model, value);
    }
    catch (FormatException e)
    {
      errors.Add($"{source}: {e.Message}");
    }
  }

  static DaemonConfig Validate(ConfigFileModel model, string path)
  {
    var errors = new List<string>();
    string dataRoot = null;
    if (string.IsNullOrWhiteSpace(model.DataRoot))
      errors.Add(MissingDataRoot);
    else
      dataRoot = Path.GetFullPath(model.DataRoot);

    var listen = model.Listen ?? [DefaultListen];
    var endpoints = new List<EndPoint>();
    foreach (var text in listen)
    {
      if (TryParseEndPoint(text, out var endpoint, out var error))
        endpoints.Add(endpoint);
      else
        errors.Add($"listen: {error}");
    }

    var tls = model.Tls ?? new TlsModel();
    var plaintext = model.AllowPlaintextNetworkAccess ?? false;
    var peerLogins = model.UnixPeerLogins ?? false;
    if (peerLogins && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      errors.Add("unixPeerLogins: peer logins need Linux or macOS.");
    foreach (var endpoint in endpoints)
    {
      if (ExposureError(endpoint, tls.Pfx != null || tls.Certificate != null, plaintext) is { } exposed)
        errors.Add($"listen: {exposed}");
    }
    if (tls.Pfx != null && (tls.Certificate != null || tls.Key != null))
      errors.Add("tls: give a PFX file (pfx, password) or PEM files (certificate, key), not both.");
    else if ((tls.Certificate == null) != (tls.Key == null))
      errors.Add("tls: PEM needs both the certificate and the key file.");
    else if (tls.Password != null && tls.Pfx == null)
      errors.Add("tls: a password goes with a PFX file.");
    foreach (var (name, file) in new[] { ("pfx", tls.Pfx), ("certificate", tls.Certificate), ("key", tls.Key), ("clientCa", tls.ClientCa) })
    {
      if (file != null && !File.Exists(file))
        errors.Add($"tls: the {name} file '{file}' does not exist.");
    }
    var clientCertificates = ZoneTreeSqlClientCertificateMode.None;
    if (tls.ClientCertificates != null && !TryParseClientCertificates(tls.ClientCertificates, out clientCertificates))
      errors.Add($"tls.clientCertificates: '{tls.ClientCertificates}' is none, verify-ca or verify-full.");
    else if (clientCertificates != ZoneTreeSqlClientCertificateMode.None && tls.Pfx == null && tls.Certificate == null)
      errors.Add("tls.clientCertificates: client certificates need TLS: give the server's certificate (pfx, or certificate and key).");
    else if (tls.ClientCa != null && clientCertificates == ZoneTreeSqlClientCertificateMode.None)
      errors.Add("tls.clientCa: set clientCertificates to verify-ca or verify-full, or the server asks for no client certificate.");
    else if (tls.ClientCa == null && clientCertificates != ZoneTreeSqlClientCertificateMode.None)
      errors.Add("tls.clientCertificates: give clientCa, the PEM file of the authorities whose client certificates the server trusts.");

    var maxConnections = model.MaxConnections ?? DefaultMaxConnections;
    if (maxConnections < 1)
      errors.Add($"maxConnections: {maxConnections} is not a positive number.");
    var maxActive = model.MaxActiveSessionsPerConnection ?? DefaultMaxActiveSessionsPerConnection;
    if (maxActive < 1)
      errors.Add($"maxActiveSessionsPerConnection: {maxActive} is not a positive number.");
    var memory = model.MaxQueryMemoryLimit ?? 0;
    if (memory < 0)
      errors.Add($"maxQueryMemoryLimit: {memory} is negative; 0 is no cap.");
    var parallelism = model.MaxDegreeOfParallelism ?? 0;
    if (parallelism < 0)
      errors.Add($"maxDegreeOfParallelism: {parallelism} is negative; 0 is no cap.");
    var drain = model.DrainTimeoutSeconds ?? DefaultDrainTimeoutSeconds;
    if (drain < 0 || double.IsNaN(drain) || drain > TimeSpan.MaxValue.TotalSeconds / 2)
      errors.Add($"drainTimeoutSeconds: {drain.ToString(CultureInfo.InvariantCulture)} is not a number of seconds from 0.");
    var slow = model.SlowStatementMs ?? 0;
    if (slow < 0 || double.IsNaN(slow) || slow > TimeSpan.MaxValue.TotalMilliseconds / 2)
      errors.Add($"slowStatementMs: {slow.ToString(CultureInfo.InvariantCulture)} is not a number of milliseconds from 0; 0 logs none.");
    var storage = StorageSettings.Validate(model.Storage, model.Databases, errors);

    if (errors.Count > 0)
      throw new DaemonConfigException(errors);
    return new DaemonConfig
    {
      ConfigFile = path == null ? null : Path.GetFullPath(path),
      DataRoot = dataRoot,
      Listen = listen,
      EndPoints = endpoints,
      TlsPfx = FullPath(tls.Pfx),
      TlsPassword = tls.Password,
      TlsCertificate = FullPath(tls.Certificate),
      TlsKey = FullPath(tls.Key),
      TlsClientCertificates = clientCertificates,
      TlsClientCa = FullPath(tls.ClientCa),
      MaxConnections = maxConnections,
      MaxActiveSessionsPerConnection = maxActive,
      MaxQueryMemoryLimit = memory,
      MaxDegreeOfParallelism = parallelism,
      AllowPlaintextNetworkAccess = plaintext,
      UnixPeerLogins = peerLogins,
      DrainTimeout = TimeSpan.FromSeconds(drain),
      SlowStatementThreshold = TimeSpan.FromMilliseconds(slow),
      Storage = storage,
    };
  }

  static string FullPath(string path) => path == null ? null : Path.GetFullPath(path);

  static bool TryParseClientCertificates(string text, out ZoneTreeSqlClientCertificateMode mode)
  {
    mode = text.Trim().ToLowerInvariant() switch
    {
      "none" => ZoneTreeSqlClientCertificateMode.None,
      "verify-ca" => ZoneTreeSqlClientCertificateMode.VerifyCA,
      "verify-full" => ZoneTreeSqlClientCertificateMode.VerifyFull,
      _ => (ZoneTreeSqlClientCertificateMode)(-1),
    };
    return mode >= ZoneTreeSqlClientCertificateMode.None;
  }

  /// <summary>A client certificate mode as ztsqld.json writes it.</summary>
  public static string Describe(ZoneTreeSqlClientCertificateMode mode) => mode switch
  {
    ZoneTreeSqlClientCertificateMode.VerifyCA => "verify-ca",
    ZoneTreeSqlClientCertificateMode.VerifyFull => "verify-full",
    _ => "none",
  };

  /// <summary>
  /// Why the daemon may not listen on an endpoint, or null: a network address other than loopback carries
  /// statements and rows, so it needs TLS unless plaintext is allowed.
  /// </summary>
  public static string ExposureError(EndPoint endpoint, bool tls, bool allowPlaintext) =>
      endpoint is IPEndPoint ip && !IPAddress.IsLoopback(ip.Address) && !tls && !allowPlaintext
          ? $"{endpoint} is a network address, which needs TLS (tls in ztsqld.json, ZTSQLD_TLS_*, --tls-*) or allowPlaintextNetworkAccess."
          : null;

  /// <summary>
  /// An endpoint: <c>unix:/path</c> for a Unix socket; <c>host:port</c> for TCP, where the host is an IP address
  /// (IPv6 in brackets), <c>localhost</c> or <c>*</c> (every address), and the port defaults to 9663.
  /// </summary>
  public static bool TryParseEndPoint(string text, out EndPoint endpoint, out string error)
  {
    endpoint = null;
    error = null;
    text = text?.Trim() ?? string.Empty;
    if (text.StartsWith("unix:", StringComparison.Ordinal))
    {
      var path = text[5..];
      if (path.Length == 0)
      {
        error = $"'{text}' names no socket path.";
        return false;
      }
      if (!Socket.OSSupportsUnixDomainSockets)
      {
        error = "Unix domain sockets are unavailable on this system. Use a TCP listener.";
        return false;
      }
      path = Path.GetFullPath(path);
      // Reserve the terminating byte of sockaddr_un.sun_path.
      var limit = OperatingSystem.IsMacOS() ? 103 : 107;
      if (Encoding.UTF8.GetByteCount(path) > limit)
      {
        error = $"the Unix socket path '{path}' is longer than {limit} bytes.";
        return false;
      }
      endpoint = new UnixDomainSocketEndPoint(path);
      return true;
    }
    string host;
    var port = DefaultPort;
    string portText = null;
    if (text.StartsWith('['))
    {
      var close = text.IndexOf(']');
      if (close < 0 || close + 1 < text.Length && text[close + 1] != ':')
      {
        error = $"'{text}' is not [IPv6 address]:port.";
        return false;
      }
      host = text[1..close];
      if (close + 1 < text.Length)
        portText = text[(close + 2)..];
    }
    else
    {
      var colon = text.LastIndexOf(':');
      if (colon >= 0 && text.IndexOf(':') != colon)
      {
        error = $"'{text}': write an IPv6 address in brackets, as [::1]:{DefaultPort}.";
        return false;
      }
      host = colon < 0 ? text : text[..colon];
      if (colon >= 0)
        portText = text[(colon + 1)..];
    }
    if (portText != null && (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port > IPEndPoint.MaxPort))
    {
      error = $"'{text}' has no port from 0 to 65535.";
      return false;
    }
    IPAddress address;
    if (host == "*")
      address = IPAddress.Any;
    else if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
      address = IPAddress.Loopback;
    else if (!IPAddress.TryParse(host, out address))
    {
      error = $"'{text}': the host is an IP address, localhost or *, or the endpoint is unix:/path.";
      return false;
    }
    endpoint = new IPEndPoint(address, port);
    return true;
  }

  /// <summary>An endpoint as the configuration writes it.</summary>
  public static string Describe(EndPoint endpoint) => endpoint switch
  {
    UnixDomainSocketEndPoint unix => "unix:" + unix,
    _ => endpoint?.ToString(),
  };

  static int Integer(string value) =>
      int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
          ? number
          : throw new FormatException($"'{value}' is not a whole number.");

  static long Long(string value) =>
      long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
          ? number
          : throw new FormatException($"'{value}' is not a whole number.");

  static double Number(string value) =>
      double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
          ? number
          : throw new FormatException($"'{value}' is not a number.");

  /// <summary>A time as ztsqld.json writes one, "hh:mm:ss" with optional days and fractions: 00:00:10.</summary>
  static TimeSpan Time(string value) =>
      TimeSpan.TryParseExact(value.Trim(), "c", CultureInfo.InvariantCulture, out var time)
          ? time
          : throw new FormatException($"'{value}' is not a time such as 00:00:10.");

  static bool Boolean(string value) => value.ToLowerInvariant() switch
  {
    "true" or "1" or "yes" or "on" => true,
    "false" or "0" or "no" or "off" => false,
    _ => throw new FormatException($"'{value}' is not true or false."),
  };

  static double Milliseconds(string value)
  {
    var text = value.Trim();
    if (text.EndsWith("ms", StringComparison.Ordinal))
      text = text[..^2];
    return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var milliseconds)
        ? milliseconds
        : throw new FormatException($"'{value}' is not a number of milliseconds.");
  }

  static double Seconds(string value)
  {
    var text = value.Trim();
    if (text.EndsWith('s'))
      text = text[..^1];
    return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
        ? seconds
        : throw new FormatException($"'{value}' is not a number of seconds.");
  }

  /// <summary>A sample configuration for a data root, as <c>ztsqld init</c> writes it.</summary>
  public static string Sample(string dataRoot, List<string> endpoints = null, string certificate = null, string key = null)
  {
    var model = SampleModel(dataRoot, endpoints, certificate, key);
    return JsonSerializer.Serialize(model, ConfigJson.Default.ConfigFileModel) + Environment.NewLine;
  }

  public static ConfigFileModel SampleModel(string dataRoot, List<string> endpoints, string certificate, string key)
  {
    // run reads the file from any directory, and a service from /: no path may stay relative to init's directory.
    List<string> listen = endpoints == null ? [DefaultListen] : [.. endpoints.Select(AbsoluteSocket)];
    var socket = "unix:" + Path.Combine(dataRoot, "ztsqld.sock");
    if (!listen.Any(s => s.StartsWith("unix:", StringComparison.Ordinal)) && TryParseEndPoint(socket, out _, out _))
      listen.Add(socket);
    var model = new ConfigFileModel
    {
      Schema = SchemaUrl,
      DataRoot = dataRoot,
      Listen = listen,
      Tls = certificate == null && key == null ? null : new TlsModel { Certificate = FullPath(certificate), Key = FullPath(key) },
      MaxConnections = DefaultMaxConnections,
      MaxActiveSessionsPerConnection = DefaultMaxActiveSessionsPerConnection,
      MaxQueryMemoryLimit = 0,
      MaxDegreeOfParallelism = 0,
      AllowPlaintextNetworkAccess = false,
      UnixPeerLogins = false,
      DrainTimeoutSeconds = DefaultDrainTimeoutSeconds,
      SlowStatementMs = 0,
    };
    Validate(model, null);
    return model;
  }

  static string AbsoluteSocket(string endpoint) =>
      endpoint.StartsWith("unix:", StringComparison.Ordinal) && endpoint.Length > 5 ? "unix:" + Path.GetFullPath(endpoint[5..]) : endpoint;
}

/// <summary>Settings that do not hold, every problem on a line of its own.</summary>
sealed class DaemonConfigException(IReadOnlyList<string> errors) : Exception(string.Join(Environment.NewLine, errors))
{
  public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>ztsqld.json as written: every property optional.</summary>
sealed class ConfigFileModel
{
  /// <summary>Editor metadata only. The daemon never fetches a schema.</summary>
  [JsonPropertyName("$schema")]
  public string Schema { get; set; }

  /// <summary>The directory with databases/ and _system.</summary>
  public string DataRoot { get; set; }

  /// <summary>Endpoints: "host:port" and "unix:/path".</summary>
  public List<string> Listen { get; set; }

  /// <summary>TLS on TCP endpoints.</summary>
  public TlsModel Tls { get; set; }

  public int? MaxConnections { get; set; }

  public int? MaxActiveSessionsPerConnection { get; set; }

  /// <summary>Bytes, as a number or a string with a unit ("64MiB").</summary>
  [JsonConverter(typeof(ByteSize))]
  public long? MaxQueryMemoryLimit { get; set; }

  public int? MaxDegreeOfParallelism { get; set; }

  public bool? AllowPlaintextNetworkAccess { get; set; }

  /// <summary>Unix socket clients log in as the user named as their operating system user, without a password (Linux and macOS).</summary>
  public bool? UnixPeerLogins { get; set; }

  public double? DrainTimeoutSeconds { get; set; }

  /// <summary>Requests that run longer than this are logged with their SQL; 0, the default, logs none.</summary>
  public double? SlowStatementMs { get; set; }

  /// <summary>The storage settings of every database the daemon serves.</summary>
  public StorageModel Storage { get; set; }

  /// <summary>A database's own storage settings, by its name, over those of storage.</summary>
  public Dictionary<string, StorageModel> Databases { get; set; }
}

/// <summary>
/// The TLS certificate: a PFX file and its password, or PEM certificate and key files; and the client
/// certificates the server requires.
/// </summary>
sealed class TlsModel
{
  public string Pfx { get; set; }

  public string Password { get; set; }

  public string Certificate { get; set; }

  public string Key { get; set; }

  /// <summary>"none" (the default), "verify-ca" or "verify-full" (the certificate names the user).</summary>
  public string ClientCertificates { get; set; }

  /// <summary>A PEM file of one or more authorities trusted for client certificates, required with them.</summary>
  public string ClientCa { get; set; }
}

/// <summary>A size in bytes: a number, or a string with a unit (K, KB, KiB, M, MB, MiB, G, GB, GiB, all powers of 1024).</summary>
sealed class ByteSize : JsonConverter<long?>
{
  public static long Parse(string value)
  {
    var text = value.Trim();
    // A negative size, for the settings that take one (singleFile.wholeSyncThreshold); others refuse it.
    if (text.StartsWith('-') && text.Length > 1 && char.IsAsciiDigit(text[1]))
      return -Parse(text[1..]);
    var digits = 0;
    while (digits < text.Length && char.IsAsciiDigit(text[digits]))
      ++digits;
    var unit = text[digits..].Trim().ToUpperInvariant();
    long scale = unit switch
    {
      "" or "B" => 1,
      "K" or "KB" or "KIB" => 1L << 10,
      "M" or "MB" or "MIB" => 1L << 20,
      "G" or "GB" or "GIB" => 1L << 30,
      _ => 0,
    };
    if (digits == 0 || scale == 0 || !long.TryParse(text.AsSpan(0, digits), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
        || number > long.MaxValue / scale)
    {
      throw new FormatException($"'{value}' is not a size in bytes, such as 67108864 or 64MiB.");
    }
    return number * scale;
  }

  public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
  {
    if (reader.TokenType == JsonTokenType.Number)
      return reader.GetInt64();
    if (reader.TokenType == JsonTokenType.String)
    {
      try
      {
        return Parse(reader.GetString());
      }
      catch (FormatException e)
      {
        throw new JsonException(e.Message);
      }
    }
    throw new JsonException("A size is a number of bytes or a string such as \"64MiB\".");
  }

  public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
  {
    if (value is { } bytes)
      writer.WriteNumberValue(bytes);
    else
      writer.WriteNullValue();
  }
}

/// <summary>ztsqld.json's serialization, generated at build time (native AOT).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(ConfigFileModel))]
sealed partial class ConfigJson : JsonSerializerContext;
