using System.Data.Common;
using System.Globalization;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Client;

/// <summary>Where a <see cref="ZoneTreeSqlClient"/> connects, and the defaults of its sessions.</summary>
public sealed class ZoneTreeSqlClientOptions
{
  /// <summary>The server's host name or address, for TCP. Ignored when <see cref="UnixSocket"/> is set.</summary>
  public string Host { get; set; } = "localhost";

  /// <summary>The server's TCP port; 9663 by default.</summary>
  public int Port { get; set; } = WireProtocol.DefaultPort;

  /// <summary>The path of the server's Unix socket, for a server on this machine; when set, TCP is not used.</summary>
  public string UnixSocket { get; set; }

  /// <summary>The database a session opens; null for the server's default database.</summary>
  public string Database { get; set; }

  /// <summary>The user the connection authenticates as.</summary>
  public string User { get; set; }

  /// <summary>A name the server shows for the connection's sessions.</summary>
  public string ApplicationName { get; set; }

  /// <summary>Sessions open read-only, as <see cref="ZoneTreeSqlSession.ReadOnly"/>.</summary>
  public bool ReadOnly { get; set; }

  /// <summary>The bytes of rows a statement's response carries at most; 0 leaves it to the server.</summary>
  public int FetchBytes { get; set; }

  /// <summary>How long connecting may take.</summary>
  public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);

  /// <summary>
  /// Reads a connection string: <c>Server</c> (or <c>Host</c>, <c>Data Source</c>), <c>Port</c>,
  /// <c>Unix Socket</c>, <c>Database</c>, <c>User</c>, <c>Application Name</c>, <c>Read Only</c>,
  /// <c>Fetch Size</c> (bytes) and <c>Connect Timeout</c> (seconds). A server of the form <c>host:port</c> sets
  /// the port too; a server that starts with <c>/</c> is a Unix socket path.
  /// </summary>
  public static ZoneTreeSqlClientOptions Parse(string connectionString)
  {
    var builder = new DbConnectionStringBuilder { ConnectionString = connectionString ?? string.Empty };
    var options = new ZoneTreeSqlClientOptions();
    foreach (string key in builder.Keys)
    {
      var value = Convert.ToString(builder[key], CultureInfo.InvariantCulture);
      switch (key.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant())
      {
        case "server":
        case "host":
        case "datasource":
          SetServer(options, value);
          break;
        case "port":
          options.Port = int.Parse(value, CultureInfo.InvariantCulture);
          break;
        case "unixsocket":
          options.UnixSocket = value;
          break;
        case "database":
        case "initialcatalog":
          options.Database = value;
          break;
        case "user":
        case "userid":
        case "username":
          options.User = value;
          break;
        case "applicationname":
          options.ApplicationName = value;
          break;
        case "readonly":
          options.ReadOnly = bool.Parse(value);
          break;
        case "fetchsize":
          options.FetchBytes = int.Parse(value, CultureInfo.InvariantCulture);
          break;
        case "connecttimeout":
        case "timeout":
          options.ConnectTimeout = TimeSpan.FromSeconds(int.Parse(value, CultureInfo.InvariantCulture));
          break;
        default:
          throw new ArgumentException($"Unknown connection string key '{key}'.", nameof(connectionString));
      }
    }
    return options;
  }

  static void SetServer(ZoneTreeSqlClientOptions options, string value)
  {
    if (string.IsNullOrEmpty(value))
      return;
    if (value[0] == '/')
    {
      options.UnixSocket = value;
      return;
    }
    var colon = value.LastIndexOf(':');
    if (colon > 0 && value.IndexOf(']', StringComparison.Ordinal) < colon && int.TryParse(value.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port))
    {
      options.Host = value[..colon].Trim('[', ']');
      options.Port = port;
    }
    else
      options.Host = value.Trim('[', ']');
  }
}
