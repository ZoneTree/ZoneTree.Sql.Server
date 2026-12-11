using System.Net;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>A server on loopback TCP serving one in-memory database, a client connected to it, and a session.</summary>
public abstract class ServerTestBase
{
  protected ZoneTreeSqlDatabase Database { get; private set; }

  protected ZoneTreeSqlServer Server { get; private set; }

  protected ZoneTreeSqlClient Client { get; private set; }

  protected ZoneTreeSqlClientSession Session { get; private set; }

  protected int Port { get; private set; }

  /// <summary>Lets a test change the server's options before it starts.</summary>
  protected virtual void Configure(ZoneTreeSqlServerOptions options)
  {
  }

  [SetUp]
  public async Task StartServer()
  {
    Database = ZoneTreeSqlDatabase.OpenInMemory();
    var options = new ZoneTreeSqlServerOptions();
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    options.Databases["main"] = Database;
    Configure(options);
    Server = await ZoneTreeSqlServer.StartAsync(options);
    Port = ((IPEndPoint)Server.LocalEndPoints[0]).Port;
    Client = await Connect();
    Session = await Client.OpenSessionAsync();
  }

  protected ValueTask<ZoneTreeSqlClient> Connect() =>
      ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions { Host = "127.0.0.1", Port = Port });

  [TearDown]
  public async Task StopServer()
  {
    if (Session != null)
      await Session.DisposeAsync();
    if (Client != null)
      await Client.DisposeAsync();
    if (Server != null)
      await Server.DisposeAsync();
    Database?.Dispose();
  }

  /// <summary>Every row of a query, each value as <see cref="Types.SqlValue.ToObject"/> gives it.</summary>
  protected static async Task<List<object[]>> Rows(ZoneTreeSqlClientStatement statement)
  {
    var rows = new List<object[]>();
    while (await statement.StepAsync())
    {
      var row = new object[statement.ColumnCount];
      for (var c = 0; c < row.Length; ++c)
        row[c] = statement.GetValue(c).ToObject();
      rows.Add(row);
    }
    await statement.ResetAsync();
    return rows;
  }

  protected async Task<List<object[]>> Query(string sql, params object[] parameters)
  {
    var statement = Session.Prepare(sql);
    for (var i = 0; i < parameters.Length; ++i)
      statement.Bind(i + 1, parameters[i]);
    return await Rows(statement);
  }

  /// <summary>The same rows from an embedded session.</summary>
  protected static List<object[]> Rows(ZoneTreeSqlStatement statement)
  {
    var rows = new List<object[]>();
    while (statement.Step())
    {
      var row = new object[statement.ColumnCount];
      for (var c = 0; c < row.Length; ++c)
        row[c] = statement.GetValue(c).ToObject();
      rows.Add(row);
    }
    statement.Reset();
    return rows;
  }
}
