using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>
/// <c>ztsqld run</c>: serves every database of the data root to the users of its <c>_system</c> database until a
/// stop (SIGTERM or SIGINT) or an administrator's drain, then drains, checkpoints and closes the databases.
/// </summary>
static class Daemon
{
  /// <summary>Runs until <paramref name="stop"/> or a drain; returns the exit code.</summary>
  /// <param name="config">The validated settings.</param>
  /// <param name="environment">Reads environment variables (socket activation).</param>
  /// <param name="stop">Cancelled to stop: the daemon drains, then exits.</param>
  /// <param name="started">Called once the server serves, for tests.</param>
  public static async Task<int> RunAsync(DaemonConfig config, Func<string, string> environment, CancellationToken stop, Action<ZoneTreeSqlServer> started = null)
  {
    var root = new DataRoot(config.DataRoot);
    var ui = Log.Terminal;
    if (!root.IsInitialized)
    {
      if (ui != null)
        return ui.Failure("run", $"{root.Path} has not been initialized.",
            example: $"{Cli.Executable} init --data {Cli.Quote(root.Path)} --admin admin");
      Log.Error($"the data root {root.Path} has no _system database: run ztsqld init --data {root.Path} --admin <name> first");
      return 1;
    }
    if (ui == null)
      Log.Info($"starting version={Cli.Version} root={root.Path} config={config.ConfigFile ?? "-"}");
    else
    {
      ui.Title("Foreground server");
      ui.Blank();
      ui.Row("Data", root.Path);
      if (config.ConfigFile != null)
        ui.Row("Config", config.ConfigFile);
    }
    X509Certificate2 certificate = null;
    X509Certificate2Collection clientRoots = null;
    SystemDatabase system = null;
    DaemonAdministration administration = null;
    ZoneTreeSqlServer server = null;
    try
    {
      certificate = LoadCertificate(config);
      clientRoots = LoadClientRoots(config);
      root.CleanTemp();
      system = SystemDatabase.Open(root.SystemDatabase);
      administration = new DaemonAdministration(root, system, config.Storage);
      var options = new ZoneTreeSqlServerOptions
      {
        NodeId = "ztsqld",
        Users = system,
        Administration = administration,
        TlsCertificate = certificate,
        TlsClientCertificateMode = config.TlsClientCertificates,
        AllowPlaintextNetworkAccess = config.AllowPlaintextNetworkAccess,
        UnixPeerLogins = config.UnixPeerLogins,
        MaxConnections = config.MaxConnections,
        MaxActiveSessionsPerConnection = config.MaxActiveSessionsPerConnection,
        MaxQueryMemoryLimit = config.MaxQueryMemoryLimit,
        MaxDegreeOfParallelism = config.MaxDegreeOfParallelism,
        DrainTimeout = config.DrainTimeout,
        SlowStatementThreshold = config.SlowStatementThreshold,
        SlowStatementLog = config.SlowStatementThreshold > TimeSpan.Zero ? LogSlowStatement : null,
      };
      if (clientRoots != null)
        options.TlsClientCertificateRoots.AddRange(clientRoots);
      OpenDatabases(root, system, administration, options);

      var activated = Systemd.ListenSockets(environment);
      if (activated.Count > 0)
      {
        foreach (var socket in activated)
        {
          if (DaemonConfig.ExposureError(socket.LocalEndPoint, certificate != null, config.AllowPlaintextNetworkAccess) is { } exposed)
            throw new IOException($"socket activation: {exposed}");
          options.ListenSockets.Add(socket);
        }
        Log.Info($"socket activation sockets={activated.Count}: the listen setting is not used");
      }
      else
      {
        foreach (var endpoint in config.EndPoints)
        {
          if (endpoint is UnixDomainSocketEndPoint unix)
          {
            // The listener's socket removes its file as it closes: when the server stops accepting, as a drain
            // starts, so a new ztsqld can bind the path while this one drains, and nothing here deletes it then.
            await ClaimSocketFileAsync(unix.ToString()).ConfigureAwait(false);
          }
          options.EndPoints.Add(endpoint);
        }
      }
      server = await ZoneTreeSqlServer.StartAsync(options, stop).ConfigureAwait(false);
      var tls = certificate == null ? ""
          : config.TlsClientCertificates == ZoneTreeSqlClientCertificateMode.None ? " tls=on"
          : $" tls=on client-certificates={DaemonConfig.Describe(config.TlsClientCertificates)}";
      if (ui == null)
      {
        foreach (var endpoint in server.LocalEndPoints)
          Log.Info($"listening endpoint={DaemonConfig.Describe(endpoint)}{(endpoint is IPEndPoint ? tls : "")}");
        Log.Info($"ready databases={options.Databases.Count} users={system.Count}");
      }
      else
      {
        foreach (var endpoint in server.LocalEndPoints)
          ui.Row(endpoint is IPEndPoint ? "TCP" : "Unix socket", endpoint + (endpoint is IPEndPoint ? tls : ""));
        ui.Row("Users", system.Count.ToString(CultureInfo.InvariantCulture));
        ui.Blank();
        ui.Done("Ready. Press Ctrl+C to shut down gracefully.");
        ui.Blank();
      }
      var addresses = string.Join(", ", server.LocalEndPoints.Select(DaemonConfig.Describe));
      Systemd.Notify($"READY=1\nSTATUS=Serving {addresses.Replace('\n', ' ').Replace('\r', ' ')}");
      started?.Invoke(server);

      var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      await using (stop.Register(() => stopped.TrySetResult()))
      {
        if (await Task.WhenAny(stopped.Task, server.Drained).ConfigureAwait(false) == stopped.Task)
        {
          Systemd.Notify("STOPPING=1\nSTATUS=Draining");
          if (ui == null)
            Log.Info($"draining timeout={config.DrainTimeout.TotalSeconds:0.###}s sessions={server.SessionCount}");
          else
            ui.Section("Shutting down");
          var interrupted = await server.DrainAsync(config.DrainTimeout).ConfigureAwait(false);
          if (ui == null || interrupted > 0)
            Log.Info($"drained interrupted={interrupted}");
        }
        else
        {
          Systemd.Notify("STOPPING=1\nSTATUS=Drained");
          Log.Info($"drained by an administrator interrupted={await server.DrainAsync().ConfigureAwait(false)}");
        }
      }
    }
    catch (Exception e) when (e is ArgumentException or ZoneTreeSqlException or IOException or SocketException or UnauthorizedAccessException
        or InvalidDataException or CryptographicException)
    {
      if (ui != null)
        return ui.Failure("run", e.Message);
      Log.Error(e.Message);
      return 1;
    }
    finally
    {
      if (server != null)
        await server.DisposeAsync().ConfigureAwait(false);
      administration?.CloseAll();
      system?.Dispose();
      certificate?.Dispose();
      if (clientRoots != null)
      {
        foreach (var clientRoot in clientRoots)
          clientRoot.Dispose();
      }
      if (ui == null)
        Log.Info("stopped");
    }
    ui?.Finish("Server stopped.");
    return 0;
  }

  /// <summary>
  /// Opens every database under databases/ but those an administrator took offline; one that does not open, and what
  /// holds no database, is logged and left out.
  /// </summary>
  static void OpenDatabases(DataRoot root, SystemDatabase system, DaemonAdministration administration, ZoneTreeSqlServerOptions options)
  {
    foreach (var name in system.ListOfflineDatabases())
    {
      options.OfflineDatabases.Add(name);
      if (Log.Terminal is { } ui)
        ui.Row("Database", $"{name} (offline)");
      else
        Log.Info($"offline database name={name}");
    }
    foreach (var (name, path, singleFile) in root.Scan())
    {
      if (options.OfflineDatabases.Contains(name))
        continue;
      if (!DataRoot.HoldsDatabase(path, singleFile))
      {
        Log.Warn($"skipped path={path}: it holds no database");
        continue;
      }
      ZoneTreeSqlDatabase database;
      try
      {
        database = administration.Open(name, path, singleFile);
      }
      catch (Exception e) when (e is ZoneTreeSqlException or IOException or UnauthorizedAccessException)
      {
        Log.Error($"cannot open database name={name} path={path}: {e.Message}");
        continue;
      }
      if (!options.Databases.TryAdd(name, database))
      {
        // Names are compared without regard to case; the file system may not.
        Log.Error($"cannot serve database path={path}: another database is named '{name}'");
        database.Dispose();
        continue;
      }
      if (Log.Terminal is { } ui)
        ui.Row("Database", name);
      else
        Log.Info($"opened database name={name} path={path}");
    }
  }

  /// <summary>
  /// Readies a Unix socket's path: its directory exists, and a socket file left by a server that is gone is
  /// removed. A server that still answers there, or a file with content, is an error.
  /// </summary>
  static async Task ClaimSocketFileAsync(string path)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path));
    if (!File.Exists(path))
      return;
    using (var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
    {
      try
      {
        await probe.ConnectAsync(new UnixDomainSocketEndPoint(path)).ConfigureAwait(false);
        throw new IOException($"Another server listens on {path}.");
      }
      catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused && new FileInfo(path).Length == 0)
      {
        // Nothing listens: a socket file a server left behind (a socket has no length; a file with content is
        // not one, and stays).
      }
      catch (SocketException e)
      {
        throw new IOException($"Cannot listen on {path}: {e.Message}", e);
      }
    }
    File.Delete(path);
  }

  /// <summary>The authorities trusted for client certificates: every certificate of a PEM file; null without client certificates.</summary>
  /// <summary>The longest SQL text a slow-statement line carries; a longer one is cut, and says so.</summary>
  internal const int SlowStatementSqlChars = 4096;

  /// <summary>A request that ran longer than the threshold: one line, its SQL quoted on it.</summary>
  internal static void LogSlowStatement(ZoneTreeSqlSlowStatement slow)
  {
    var sql = slow.Sql ?? "";
    var cut = sql.Length > SlowStatementSqlChars;
    var text = new StringBuilder(Math.Min(sql.Length, SlowStatementSqlChars) + 16).Append('"');
    foreach (var c in cut ? sql.AsSpan(0, SlowStatementSqlChars) : sql.AsSpan())
    {
      switch (c)
      {
        case '"':
          text.Append("\\\"");
          break;
        case '\\':
          text.Append("\\\\");
          break;
        case '\n':
          text.Append("\\n");
          break;
        case '\r':
          text.Append("\\r");
          break;
        case '\t':
          text.Append("\\t");
          break;
        default:
          if (char.IsControl(c))
            text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
          else
            text.Append(c);
          break;
      }
    }
    text.Append('"');
    if (cut)
      text.Append($" sqlChars={sql.Length}");
    Log.Warn($"slow statement ms={slow.Duration.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture)} session={slow.SessionId} " +
        $"user={slow.User ?? "-"} client={slow.Client ?? "-"} database={slow.Database} statements={slow.Statements} rows={slow.Rows} " +
        $"error={(slow.Error is { } error ? error.ToString() : "-")} sql={text}");
  }

  static X509Certificate2Collection LoadClientRoots(DaemonConfig config)
  {
    if (config.TlsClientCa == null)
      return null;
    var roots = new X509Certificate2Collection();
    roots.ImportFromPemFile(config.TlsClientCa);
    if (roots.Count == 0)
      throw new InvalidDataException($"tls: the clientCa file '{config.TlsClientCa}' holds no PEM certificate.");
    return roots;
  }

  /// <summary>The TLS certificate the settings name: a PFX file, or PEM certificate and key files; null for none.</summary>
  static X509Certificate2 LoadCertificate(DaemonConfig config)
  {
    if (config.TlsPfx != null)
      return X509CertificateLoader.LoadPkcs12FromFile(config.TlsPfx, config.TlsPassword);
    if (config.TlsCertificate == null)
      return null;
    using var pem = X509Certificate2.CreateFromPemFile(config.TlsCertificate, config.TlsKey);
    // A key the TLS stack can use on every platform, as a PFX's is.
    return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
  }
}
