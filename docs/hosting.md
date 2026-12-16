# Host ZoneTree.Sql.Server in a .NET application

An application that opens a ZoneTree.Sql database can serve it to remote
clients in the same process. This example hosts `shop` on loopback TCP,
keeps the database on disk and gives the `app` account write access.
For a standalone server with persistent users and service management, see
[the daemon guide](ztsqld.md) for Windows services, Linux systemd units and macOS LaunchDaemons.

## Start the server

Use .NET 10 or 11. Stop any daemon listening on `127.0.0.1:9663` before
running this example. Create the project in a new working directory.

```bash
dotnet new console -n ShopServer
cd ShopServer
dotnet add package ZoneTree.Sql.Server
```

Replace `ShopServer/Program.cs` with the following code.

```csharp
using System.Net;
using ZoneTree.Sql;
using ZoneTree.Sql.Server;

using var shop = ZoneTreeSqlDatabase.Open("data/shop");
await using var server = await StartServerAsync(shop);

Console.WriteLine("Listening on 127.0.0.1:9663. Press Enter to stop.");
Console.ReadLine();

static ValueTask<ZoneTreeSqlServer> StartServerAsync(ZoneTreeSqlDatabase shop)
{
    var options = new ZoneTreeSqlServerOptions { Users = CreateUsers() };
    options.Databases["shop"] = shop;
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 9663));
    return ZoneTreeSqlServer.StartAsync(options);
}

static ZoneTreeSqlUserList CreateUsers()
{
    var password = Environment.GetEnvironmentVariable("ZTSQL_PASSWORD")
        ?? throw new InvalidOperationException("Set ZTSQL_PASSWORD.");
    var roles = new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Write };
    var users = new ZoneTreeSqlUserList();
    users.Set(ZoneTreeSqlServerUser.Create("app", password, roles));
    return users;
}
```

Choose a password for `app` and start the server. Keep the terminal open.

**PowerShell 7.1 or later**

```powershell
$env:ZTSQL_PASSWORD = Read-Host "Shop password" -MaskInput
dotnet run
Remove-Item Env:ZTSQL_PASSWORD
```

**Bash**

```bash
read -rsp "Shop password: " ZTSQL_PASSWORD
echo
export ZTSQL_PASSWORD
dotnet run
unset ZTSQL_PASSWORD
```

## Connect from another terminal

Run the [ShopClient example](../README.md#net-client-example) from a directory
outside `ShopServer`. Use the same password in both terminals. The client
creates a shipments table, records 12 keyboards and reads back the total.

Press Enter in the server terminal to stop it. Run the server again with the
same password, then run the client again. The total is now **24** because
the server reopened `ShopServer/data/shop`.

## How the host manages data

- The application opens the database and registers it under the name `shop`.
  The server and local code can use that same instance concurrently.
- The example builds an in-memory user list each time it starts. The application
  supplies its own account store if users and grants need to persist.
- The server binds to loopback. Review the [security settings](server-guide.md#security)
  before allowing remote network connections.
- The `await using` declaration disposes the server before the enclosing
  `using` declaration closes the database. Keep that order when integrating
  the server into a longer-lived application.

See [administration](server-guide.md#administration) for the interface a host
can implement to support user, database and backup commands.
