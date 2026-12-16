using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ZoneTree.Sql.Server.Daemon.Tests;

/// <summary>ztsqld.json, the environment and the flags: precedence, defaults, and the errors that stop a start.</summary>
public sealed class ConfigTests
{
  DirectoryInfo directory;

  [SetUp]
  public void Create() => directory = Directory.CreateTempSubdirectory("ztd-");

  [TearDown]
  public void Delete() => directory.Delete(recursive: true);

  string PathOf(string name) => Path.Combine(directory.FullName, name);

  /// <summary>A path inside a JSON string: a Windows path's backslashes are escaped.</summary>
  static string J(string path) => System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode(path);

  static Dictionary<string, List<string>> Flags(params string[] args)
  {
    Assert.That(Cli.TryParseFlags(args, DaemonConfig.Flags, out var flags, out var error), Is.True, error);
    return flags;
  }

  static Func<string, string> Environment(params (string Name, string Value)[] variables) =>
      name => variables.FirstOrDefault(v => v.Name == name).Value;

  string Write(string json)
  {
    var file = PathOf("ztsqld.json");
    File.WriteAllText(file, json);
    return file;
  }

  [Test]
  public void StorageSettingsComeFromTheFileTheEnvironmentAndTheFlags()
  {
    var file = Write($$"""
        {
          "dataRoot": "{{J(PathOf("data"))}}",
          "storage": {
            "synchronous": "full",
            "writeConcurrency": "serialized",
            "busyTimeoutMs": 250,
            "mutableSegmentMaxItemCount": 50000,
            "compressionBlockSize": "8MiB",
            "rowCacheSize": 0,
            "scanCacheBudget": "1GiB",
            "outOfRowThreshold": "16KiB",
            "planBufferLimit": "64MiB",
            "singleFile": { "journalSize": "4MiB", "wholeSyncThreshold": -1 }
          },
          "databases": {
            "Billing": { "synchronous": "normal", "checkpointIntervalSeconds": 600, "planBufferLimit": 0, "singleFile": { "punchThreshold": "1MiB" } }
          }
        }
        """);
    var config = DaemonConfig.Load(Flags("--config", file, "--storage-key-cache-size", "4096"),
        Environment(("ZTSQLD_STORAGE_SPARSE_ARRAY_STEP_SIZE", "32"), ("ZTSQLD_STORAGE_KEY_CACHE_SIZE", "2048"),
            ("ZTSQLD_STORAGE_SINGLE_FILE_MAXIMUM_PREALLOCATION", "0"), ("ZTSQLD_STORAGE_CHECKPOINT_INTERVAL_SECONDS", "1800")));
    var shop = new ZoneTreeSqlOptions();
    config.Storage.Apply("shop", shop);
    Assert.That((shop.Synchronous, shop.WriteConcurrency, shop.BusyTimeout, shop.MutableSegmentMaxItemCount),
        Is.EqualTo((SynchronousMode.Full, WriteConcurrency.Serialized, TimeSpan.FromMilliseconds(250), 50_000)));
    Assert.That((shop.CompressionBlockSize, shop.RowCacheSize, shop.ScanCacheBudget, shop.OutOfRowThreshold),
        Is.EqualTo((8 << 20, 0, 1L << 30, 16 << 10)));
    Assert.That((shop.SparseArrayStepSize, shop.KeyCacheSize), Is.EqualTo((32, 4096)), "The environment, and a flag over it.");
    Assert.That(shop.CheckpointInterval, Is.EqualTo(TimeSpan.FromMinutes(30)));
    Assert.That(shop.PlanBufferLimit, Is.EqualTo(64L << 20));
    var container = shop.SingleFileOptions;
    Assert.That((container.JournalSize, container.WholeSyncThreshold, container.MaximumPreallocation, container.PunchThreshold),
        Is.EqualTo((4L << 20, -1L, 0L, 0L)));
    var defaults = new ZoneTreeSqlOptions();
    Assert.That((shop.ValueCacheSize, shop.CompressDiskSegments, shop.ParallelScanThreshold, shop.AutoSyncInterval),
        Is.EqualTo((defaults.ValueCacheSize, defaults.CompressDiskSegments, defaults.ParallelScanThreshold, defaults.AutoSyncInterval)),
        "What none of them gives keeps ZoneTree.Sql's default.");

    var billing = new ZoneTreeSqlOptions();
    config.Storage.Apply("billing", billing);
    Assert.That(billing.Synchronous, Is.EqualTo(SynchronousMode.Normal), "Its own, by its name without regard to case.");
    Assert.That(billing.CheckpointInterval, Is.EqualTo(TimeSpan.FromMinutes(10)));
    Assert.That(billing.PlanBufferLimit, Is.Zero, "Its own: every plan kept.");
    Assert.That(billing.WriteConcurrency, Is.EqualTo(WriteConcurrency.Serialized), "storage's, where it gives none.");
    Assert.That((billing.SingleFileOptions.JournalSize, billing.SingleFileOptions.PunchThreshold), Is.EqualTo((4L << 20, 1L << 20)));

    var none = new ZoneTreeSqlOptions();
    DaemonConfig.Load(Flags("--data", PathOf("data")), Environment()).Storage.Apply("shop", none);
    Assert.That((none.Synchronous, none.RowCacheSize, none.SingleFileOptions), Is.EqualTo((defaults.Synchronous, defaults.RowCacheSize, (ZoneTree.AbstractFileStream.SingleFile.SingleFileOptions)null)));
    Assert.That(none.CheckpointInterval, Is.EqualTo(TimeSpan.FromMinutes(60)), "ZoneTree.Sql's default: an hour.");
    Assert.That(none.PlanBufferLimit, Is.EqualTo(16L << 20), "ZoneTree.Sql's default: 16 MiB.");
  }

  [Test]
  public void StorageSettingsThatCannotHoldStopTheStart()
  {
    var file = Write($$"""
        {
          "dataRoot": "{{J(PathOf("data"))}}",
          "storage": {
            "synchronous": "sometimes",
            "writeConcurrency": "parallel",
            "busyTimeoutMs": -1,
            "checkpointIntervalSeconds": -1,
            "compressionBlockSize": "512KiB",
            "keyCacheSize": 0,
            "outOfRowThreshold": "4GiB",
            "singleFile": { "maximumExtentSize": 5000, "journalSize": "32KiB", "maximumPreallocation": 1000 }
          },
          "databases": { "shop": { "rowCacheSize": -5, "parallelScanThreshold": -1, "planBufferLimit": -1 } }
        }
        """);
    var e = Assert.Throws<DaemonConfigException>(() => DaemonConfig.Load(Flags("--config", file), Environment()));
    Assert.That(e.Errors.Select(error => error[..error.IndexOf(':')]), Is.EquivalentTo(new[]
    {
      "storage.synchronous", "storage.writeConcurrency", "storage.busyTimeoutMs", "storage.checkpointIntervalSeconds",
      "storage.compressionBlockSize", "storage.keyCacheSize",
      "storage.outOfRowThreshold", "storage.singleFile.maximumExtentSize", "storage.singleFile.journalSize",
      "storage.singleFile.maximumPreallocation", "databases.shop.rowCacheSize", "databases.shop.parallelScanThreshold",
      "databases.shop.planBufferLimit",
    }));
    Assert.That(e.Errors, Has.Some.EqualTo("storage.synchronous: 'sometimes' is off, normal or full."));
    Assert.That(e.Errors, Has.Some.EqualTo("storage.compressionBlockSize: 524288 bytes is not from 1 MiB to 64 MiB."));

    // A misspelled setting is no setting: the file is refused.
    file = Write($$"""{ "dataRoot": "{{J(PathOf("data"))}}", "storage": { "syncronous": "full" } }""");
    e = Assert.Throws<DaemonConfigException>(() => DaemonConfig.Load(Flags("--config", file), Environment()));
    Assert.That(e.Message, Does.Contain("syncronous"));
    e = Assert.Throws<DaemonConfigException>(() => DaemonConfig.Load(Flags("--data", PathOf("data"), "--storage-row-cache-size", "many"), Environment()));
    Assert.That(e.Message, Does.Contain("--storage-row-cache-size: 'many' is not a whole number."));
  }

  [Test]
  public void TheFileThenTheEnvironmentThenTheFlags()
  {
    var file = Write($$"""
        {
          // Comments and trailing commas are fine.
          "dataRoot": "{{J(PathOf("data"))}}",
          "listen": ["127.0.0.1:9000", "unix:{{J(PathOf("a.sock"))}}"],
          "maxConnections": 10,
          "maxActiveSessionsPerConnection": 8,
          "maxQueryMemoryLimit": "64MiB",
          "drainTimeoutSeconds": 5,
        }
        """);
    var config = DaemonConfig.Load(
        Flags("--config", file, "--max-connections", "30", "--listen", "[::1]:9001", "--listen", "unix:" + PathOf("b.sock"), "--allow-plaintext-network-access"),
        Environment(("ZTSQLD_MAX_CONNECTIONS", "20"), ("ZTSQLD_MAX_DEGREE_OF_PARALLELISM", "4"), ("ZTSQLD_DRAIN_TIMEOUT", "7s")));
    Assert.That(config.ConfigFile, Is.EqualTo(file));
    Assert.That(config.DataRoot, Is.EqualTo(PathOf("data")));
    Assert.That(config.MaxConnections, Is.EqualTo(30), "A flag overrides the environment, which overrides the file.");
    Assert.That(config.MaxActiveSessionsPerConnection, Is.EqualTo(8));
    Assert.That(config.MaxDegreeOfParallelism, Is.EqualTo(4));
    Assert.That(config.MaxQueryMemoryLimit, Is.EqualTo(64L << 20));
    Assert.That(config.DrainTimeout, Is.EqualTo(TimeSpan.FromSeconds(7)));
    Assert.That(config.AllowPlaintextNetworkAccess, Is.True);
    Assert.That(config.EndPoints, Has.Count.EqualTo(2));
    Assert.That(config.EndPoints[0], Is.EqualTo(new IPEndPoint(IPAddress.IPv6Loopback, 9001)));
    Assert.That(config.EndPoints[1], Is.TypeOf<UnixDomainSocketEndPoint>());
    Assert.That(config.EndPoints[1].ToString(), Is.EqualTo(PathOf("b.sock")));
  }

  [Test]
  public void ADataRootIsAllItNeeds()
  {
    var config = DaemonConfig.Load(Flags("--data", PathOf("data")), Environment());
    Assert.That(config.ConfigFile, Is.Null);
    Assert.That(config.EndPoints, Is.EqualTo(new[] { new IPEndPoint(IPAddress.Loopback, 9663) }));
    Assert.That(config.MaxConnections, Is.EqualTo(DaemonConfig.DefaultMaxConnections));
    Assert.That(config.MaxActiveSessionsPerConnection, Is.EqualTo(256));
    Assert.That(config.MaxQueryMemoryLimit, Is.Zero);
    Assert.That(config.MaxDegreeOfParallelism, Is.Zero);
    Assert.That(config.AllowPlaintextNetworkAccess, Is.False);
    Assert.That(config.DrainTimeout, Is.EqualTo(TimeSpan.FromSeconds(30)));
  }

  [Test]
  public void TheFileOfTheDataRootIsFound()
  {
    var data = Directory.CreateDirectory(PathOf("data")).FullName;
    File.WriteAllText(Path.Combine(data, "ztsqld.json"), """{ "maxConnections": 5, "listen": ["*:9100", "localhost"], "allowPlaintextNetworkAccess": true }""");
    var config = DaemonConfig.Load(Flags(), Environment(("ZTSQLD_DATA_ROOT", data)));
    Assert.That(config.ConfigFile, Is.EqualTo(Path.Combine(data, "ztsqld.json")));
    Assert.That(config.DataRoot, Is.EqualTo(data));
    Assert.That(config.MaxConnections, Is.EqualTo(5));
    Assert.That(config.EndPoints, Is.EqualTo(new[] { new IPEndPoint(IPAddress.Any, 9100), new IPEndPoint(IPAddress.Loopback, 9663) }));
  }

  [Test]
  public void TheSampleInitWritesReadsBack()
  {
    var data = PathOf("data");
    var file = Write(DaemonConfig.Sample(data));
    using var sample = JsonDocument.Parse(File.ReadAllText(file));
    Assert.That(sample.RootElement.GetProperty("$schema").GetString(), Is.EqualTo(DaemonConfig.SchemaUrl));
    var config = DaemonConfig.Load(Flags("--config", file), Environment());
    Assert.That(config.DataRoot, Is.EqualTo(data));
    Assert.That(config.Listen, Is.EqualTo(new[] { "127.0.0.1:9663", "unix:" + Path.Combine(data, "ztsqld.sock") }));
  }

  [Test]
  public void TheSampleKeepsNoPathRelativeToTheDirectoryOfInit()
  {
    // init runs in one directory, and run in another, or as a service from /.
    string Relative(string name)
    {
      File.WriteAllText(PathOf(name), "");
      return Path.GetRelativePath(System.Environment.CurrentDirectory, PathOf(name));
    }
    var socket = "unix:" + Path.GetRelativePath(System.Environment.CurrentDirectory, PathOf("db.sock"));
    var sample = DaemonConfig.SampleModel(PathOf("data"), ["127.0.0.1:9663", socket], Relative("server.crt"), Relative("server.key"));
    Assert.That(sample.Listen, Is.EqualTo(new[] { "127.0.0.1:9663", "unix:" + PathOf("db.sock") }));
    Assert.That(sample.Tls.Certificate, Is.EqualTo(PathOf("server.crt")));
    Assert.That(sample.Tls.Key, Is.EqualTo(PathOf("server.key")));
  }

  [Test]
  public void EditorSchemaCoversEverySettingAndRejectsUnknownProperties()
  {
    using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ztsqld.schema.json")));
    var root = schema.RootElement;
    Assert.That(root.GetProperty("$id").GetString(), Is.EqualTo(DaemonConfig.SchemaUrl));
    var definitions = root.GetProperty("definitions");
    Check(root, typeof(ConfigFileModel));
    Check(definitions.GetProperty("tls"), typeof(TlsModel));
    Check(definitions.GetProperty("storage"), typeof(StorageModel));
    Check(definitions.GetProperty("singleFile"), typeof(SingleFileModel));
    Assert.That(root.GetProperty("properties").GetProperty("databases").GetProperty("additionalProperties")
        .GetProperty("$ref").GetString(), Is.EqualTo("#/definitions/storage"));

    static void Check(JsonElement schema, Type model)
    {
      var properties = ConfigJson.Default.GetTypeInfo(model).Properties.Select(property => property.Name);
      Assert.That(schema.GetProperty("properties").EnumerateObject().Select(property => property.Name), Is.EquivalentTo(properties), model.Name);
      Assert.That(schema.GetProperty("additionalProperties").GetBoolean(), Is.False);
    }
  }

  [Test]
  public void ALocalSchemaReferenceIsEditorMetadataOnly()
  {
    var file = Write("""{ "$schema": "unavailable.schema.json", "maxConnections": 42 }""");
    var config = DaemonConfig.Load(Flags("--config", file, "--data", PathOf("data")), Environment());
    Assert.That(config.MaxConnections, Is.EqualTo(42));
  }

  [TestCase("""{ "dataRoot": "x", "port": 1 }""", "port")]
  [TestCase("""{ "$schema": "local.json", "dataRoot": "x", "maxConnection": 1 }""", "maxConnection")]
  [TestCase("""{ "dataRoot": "x", """, "ztsqld.json")]
  [TestCase("""{ "dataRoot": "x", "listen": ["db.example.com:9663"] }""", "the host is an IP address")]
  [TestCase("""{ "dataRoot": "x", "listen": ["127.0.0.1:99999"] }""", "no port from 0 to 65535")]
  [TestCase("""{ "dataRoot": "x", "listen": ["::1:9663"] }""", "IPv6 address in brackets")]
  [TestCase("""{ "dataRoot": "x", "listen": ["unix:"] }""", "names no socket path")]
  [TestCase("""{ "dataRoot": "x", "listen": ["0.0.0.0:9663"] }""", "0.0.0.0:9663 is a network address, which needs TLS")]
  [TestCase("""{ "dataRoot": "x", "maxConnections": 0 }""", "maxConnections: 0 is not a positive number")]
  [TestCase("""{ "dataRoot": "x", "maxQueryMemoryLimit": "lots" }""", "not a size in bytes")]
  [TestCase("""{ "dataRoot": "x", "drainTimeoutSeconds": -1 }""", "drainTimeoutSeconds")]
  [TestCase("""{ "dataRoot": "x", "slowStatementMs": -5 }""", "slowStatementMs: -5 is not a number of milliseconds")]
  [TestCase("""{ "dataRoot": "x", "tls": { "pfx": "a.pfx", "certificate": "a.pem", "key": "a.key" } }""", "not both")]
  [TestCase("""{ "dataRoot": "x", "tls": { "certificate": "a.pem" } }""", "both the certificate and the key")]
  [TestCase("""{ "dataRoot": "x", "tls": { "pfx": "missing.pfx" } }""", "the pfx file 'missing.pfx' does not exist")]
  [TestCase("""{ "dataRoot": "x", "tls": { "clientCertificates": "maybe" } }""", "'maybe' is none, verify-ca or verify-full")]
  [TestCase("""{ "dataRoot": "x", "tls": { "clientCertificates": "verify-ca" } }""", "client certificates need TLS")]
  [TestCase("""{ "dataRoot": "x", "tls": { "clientCa": "missing-ca.pem" } }""", "the clientCa file 'missing-ca.pem' does not exist")]
  [TestCase("""{ "dataRoot": "x", "tls": { "clientCa": "missing-ca.pem" } }""", "set clientCertificates to verify-ca or verify-full")]
  [TestCase("""{ "dataRoot": "x", "tls": { "pfx": "missing.pfx", "clientCertificates": "verify-ca" } }""", "give clientCa")]
  [TestCase("""{ "listen": [] }""", "No data root")]
  public void AFileThatDoesNotHoldIsRefused(string json, string expected)
  {
    var file = Write(json);
    var e = Assert.Throws<DaemonConfigException>(() => DaemonConfig.Load(Flags("--config", file), Environment()));
    Assert.That(e.Message, Does.Contain(expected));
  }

  [Test]
  public void PeerLoginsAreOffUnlessAskedFor()
  {
    Assert.That(DaemonConfig.Load(Flags("--data", PathOf("data")), Environment()).UnixPeerLogins, Is.False);
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
    {
      var error = Assert.Throws<DaemonConfigException>(() =>
          DaemonConfig.Load(Flags("--data", PathOf("data"), "--unix-peer-logins"), Environment()));
      Assert.That(error.Message, Does.Contain("need Linux"));
      return;
    }
    Assert.That(DaemonConfig.Load(Flags("--data", PathOf("data"), "--unix-peer-logins"), Environment()).UnixPeerLogins, Is.True);
    Assert.That(DaemonConfig.Load(Flags("--data", PathOf("data")), Environment(("ZTSQLD_UNIX_PEER_LOGINS", "true"))).UnixPeerLogins, Is.True);
    var file = Write($$"""{ "dataRoot": "{{J(PathOf("data"))}}", "unixPeerLogins": true }""");
    Assert.That(DaemonConfig.Load(Flags("--config", file), Environment()).UnixPeerLogins, Is.True);
  }

  [Test]
  public void TheSlowStatementLogIsOffUnlessAThresholdIsGiven()
  {
    Assert.That(DaemonConfig.Load(Flags("--data", PathOf("data")), Environment()).SlowStatementThreshold, Is.EqualTo(TimeSpan.Zero));
    var file = Write($$"""{ "dataRoot": "{{J(PathOf("data"))}}", "slowStatementMs": 250 }""");
    Assert.That(DaemonConfig.Load(Flags("--config", file), Environment()).SlowStatementThreshold, Is.EqualTo(TimeSpan.FromMilliseconds(250)));
    var config = DaemonConfig.Load(Flags("--config", file), Environment(("ZTSQLD_SLOW_STATEMENT_MS", "1.5ms")));
    Assert.That(config.SlowStatementThreshold, Is.EqualTo(TimeSpan.FromMilliseconds(1.5)), "The environment overrides the file.");
    config = DaemonConfig.Load(Flags("--config", file, "--slow-statement-ms", "0"), Environment(("ZTSQLD_SLOW_STATEMENT_MS", "100")));
    Assert.That(config.SlowStatementThreshold, Is.EqualTo(TimeSpan.Zero), "A flag overrides the environment.");
  }

  [Test]
  public void ASlowStatementIsOneLineWithItsSqlQuoted()
  {
    var previous = Log.Output;
    var output = new StringWriter();
    Log.Output = output;
    try
    {
      Daemon.LogSlowStatement(new ZoneTreeSqlSlowStatement(7, "ada", "10.0.0.5:51234", "shop", "SELECT \"a\\b\"\nFROM t\tWHERE x = 'y'\u0001",
          TimeSpan.FromMilliseconds(1234.5), 1, 3, null));
      Daemon.LogSlowStatement(new ZoneTreeSqlSlowStatement(8, null, null, "shop", new string('x', Daemon.SlowStatementSqlChars + 10),
          TimeSpan.FromSeconds(2), 0, 0, ZoneTreeSqlErrorCode.Interrupt));
    }
    finally
    {
      Log.Output = previous;
    }
    var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    Assert.That(lines, Has.Length.EqualTo(2));
    Assert.That(lines[0], Does.EndWith("warn  slow statement ms=1234.5 session=7 user=ada client=10.0.0.5:51234 database=shop statements=1 rows=3 " +
        "error=- sql=\"SELECT \\\"a\\\\b\\\"\\nFROM t\\tWHERE x = 'y'\\u0001\""));
    Assert.That(lines[1], Does.Contain("session=8 user=- client=- database=shop statements=0 rows=0 error=Interrupt sql=\"xxx"));
    Assert.That(lines[1], Does.EndWith($"xx\" sqlChars={Daemon.SlowStatementSqlChars + 10}"));
  }

  [Test]
  public void ClientCertificatesComeWithTheServersCertificate()
  {
    var pfx = PathOf("server.pfx");
    var ca = PathOf("clients.pem");
    File.WriteAllText(pfx, "");
    File.WriteAllText(ca, "");
    var file = Write($$"""{ "dataRoot": "{{J(PathOf("data"))}}", "tls": { "pfx": "{{J(pfx)}}", "clientCertificates": "verify-ca" } }""");
    // The system's store is not trusted for clients: the authorities are required.
    var e = Assert.Throws<DaemonConfigException>(() => DaemonConfig.Load(Flags("--config", file), Environment()));
    Assert.That(e.Message, Does.Contain("give clientCa"));
    var config = DaemonConfig.Load(Flags("--config", file, "--tls-client-ca", ca), Environment());
    Assert.That(config.TlsClientCertificates, Is.EqualTo(ZoneTreeSqlClientCertificateMode.VerifyCA));
    Assert.That(config.TlsClientCa, Is.EqualTo(ca));
    config = DaemonConfig.Load(Flags("--config", file, "--tls-client-ca", ca), Environment(("ZTSQLD_TLS_CLIENT_CERTIFICATES", "Verify-Full")));
    Assert.That(config.TlsClientCertificates, Is.EqualTo(ZoneTreeSqlClientCertificateMode.VerifyFull), "The environment overrides the file.");
    Assert.That(config.TlsClientCa, Is.EqualTo(ca));
    config = DaemonConfig.Load(Flags("--config", file, "--tls-client-certificates", "none"), Environment(("ZTSQLD_TLS_CLIENT_CERTIFICATES", "verify-full")));
    Assert.That(config.TlsClientCertificates, Is.EqualTo(ZoneTreeSqlClientCertificateMode.None), "A flag overrides the environment.");
    e = Assert.Throws<DaemonConfigException>(() => DaemonConfig.Load(Flags("--data", PathOf("data"), "--tls-client-certificates", "verify-full"), Environment()));
    Assert.That(e.Message, Does.Contain("client certificates need TLS"));
    config = DaemonConfig.Load(Flags("--data", PathOf("data")), Environment());
    Assert.That(config.TlsClientCertificates, Is.EqualTo(ZoneTreeSqlClientCertificateMode.None), "None by default.");
    Assert.That(config.TlsClientCa, Is.Null);
  }

  [Test]
  public void UnixSocketPathLimitCountsUtf8BytesIncludingTheTerminator()
  {
    if (OperatingSystem.IsWindows())
      return;
    var limit = OperatingSystem.IsMacOS() ? 103 : 107;
    var address = "unix:/" + new string('s', limit - 3) + "é";
    Assert.That(DaemonConfig.TryParseEndPoint(address, out _, out _), Is.True);
    Assert.That(DaemonConfig.TryParseEndPoint(address + "s", out _, out var error), Is.False);
    Assert.That(error, Does.Contain($"{limit} bytes"));
  }

  [Test]
  public void EveryProblemIsListed()
  {
    var e = Assert.Throws<DaemonConfigException>(() => DaemonConfig.Load(
        Flags("--max-query-memory-limit", "12XB", "--listen", "nowhere:1"),
        Environment(("ZTSQLD_MAX_CONNECTIONS", "many"))));
    Assert.That(e.Errors, Has.Count.EqualTo(2), "Values that do not parse stop before validation.");
    Assert.That(e.Errors[0], Does.StartWith("ZTSQLD_MAX_CONNECTIONS: 'many' is not a whole number"));
    Assert.That(e.Errors[1], Does.StartWith("--max-query-memory-limit: '12XB' is not a size in bytes"));

    e = Assert.Throws<DaemonConfigException>(() => DaemonConfig.Load(
        Flags("--listen", "nowhere:1", "--listen", "unix:/" + new string('s', 120), "--max-active-sessions-per-connection", "0"), Environment()));
    Assert.That(e.Errors, Has.Count.EqualTo(4));
    Assert.That(e.Message, Does.Contain("No data root"));
    Assert.That(e.Message, Does.Contain(OperatingSystem.IsMacOS() ? "longer than 103 bytes" : "longer than 107 bytes"));
    Assert.That(e.Message, Does.Contain("maxActiveSessionsPerConnection"));

    e = Assert.Throws<DaemonConfigException>(() => DaemonConfig.Load(Flags("--config", PathOf("missing.json")), Environment()));
    Assert.That(e.Message, Does.Contain("does not exist"));
  }

  [TestCase("CON", true)]
  [TestCase("nul.sql", true)]
  [TestCase("CoM1", true)]
  [TestCase("lpt9.backup", true)]
  [TestCase("shop.", true)]
  [TestCase("shop.main", false)]
  [TestCase("com10", false)]
  [TestCase("contacts", false)]
  public void WindowsDeviceAndAliasNames(string name, bool reserved) =>
      Assert.That(DataRoot.ReservedWindowsName(name), Is.EqualTo(reserved));

  [Test]
  public void FlagsAreChecked()
  {
    Assert.That(Cli.TryParseFlags(["--port", "1"], DaemonConfig.Flags, out _, out var error), Is.False);
    Assert.That(error, Does.Contain("unknown flag --port"));
    Assert.That(Cli.TryParseFlags(["--data"], DaemonConfig.Flags, out _, out error), Is.False);
    Assert.That(error, Does.Contain("--data needs a value"));
    Assert.That(Cli.TryParseFlags(["serve"], DaemonConfig.Flags, out _, out error), Is.False);
    Assert.That(error, Does.Contain("not a flag"));
    Assert.That(Cli.TryParseFlags(["--allow-plaintext-network-access=false", "--data=/d"], DaemonConfig.Flags, out var flags, out _), Is.True);
    Assert.That(flags["allow-plaintext-network-access"], Is.EqualTo(new[] { "false" }));
    Assert.That(flags["data"], Is.EqualTo(new[] { "/d" }));
  }
}
