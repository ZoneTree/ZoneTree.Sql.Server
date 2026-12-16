# Host ZoneTree.Sql.Server in a .NET application

Build a small receiving desk for a shop. A clerk enters each delivery in the
console and sees how many units of that product have arrived so far. A manager
can run a live delivery report in `ztsql` while the clerk keeps working.

The app opens one database. It records deliveries through an embedded SQL
session and gives the server that same open database. The reporting account
has read-only access. You can run this example alongside [the daemon](ztsqld.md).

## Build the receiving desk

Use .NET 10 or 11. Create a console project in a new working directory.

```sh
dotnet new console -n ReceivingDesk
cd ReceivingDesk
dotnet add package ZoneTree.Sql.Server
```

Replace `Program.cs` with the following code.

```csharp
using System.Net;
using ZoneTree.Sql;
using ZoneTree.Sql.Server;

var password = Environment.GetEnvironmentVariable("ZTSQL_PASSWORD")
    ?? throw new InvalidOperationException("Set ZTSQL_PASSWORD for the reporting account.");

using var shop = ZoneTreeSqlDatabase.Open("data/shop");
using var desk = shop.OpenSession();
desk.Execute("CREATE TABLE IF NOT EXISTS shipments (sku TEXT, quantity INTEGER)");

var users = new ZoneTreeSqlUserList();
users.Set(ZoneTreeSqlServerUser.Create("reports", password,
    new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Read }));

await using var server = await ZoneTreeSqlServer.StartAsync(new ZoneTreeSqlServerOptions
{
    Users = users,
    Databases = { ["shop"] = shop },
    EndPoints = { new IPEndPoint(IPAddress.Loopback, 0) }
});

Console.WriteLine("Run this command in a second terminal to view deliveries");
Console.WriteLine($"ztsql zt://reports@{server.LocalEndPoints[0]}/shop");
Console.WriteLine("Enter a product code and quantity, or press Enter to close.");

while (true)
{
    Console.Write("Delivery> ");
    var line = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(line))
        break;

    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length != 2 || !int.TryParse(parts[1], out var quantity) || quantity <= 0)
    {
        Console.WriteLine("Enter a product code and a positive quantity, e.g. keyboard 12.");
        continue;
    }

    var sku = parts[0].ToLowerInvariant();
    desk.Execute("INSERT INTO shipments VALUES (?1, ?2)", sku, quantity);
    var total = desk.ExecuteScalar("SELECT SUM(quantity) FROM shipments WHERE sku = ?1", sku);
    Console.WriteLine($"Received {quantity} × {sku}. Total received so far is {total}.");
}
```

## Record a few deliveries

Choose a password for the `reports` account and start the app.

**PowerShell 7.1 or later**

```powershell
$env:ZTSQL_PASSWORD = Read-Host "Reporting password" -MaskInput
dotnet run
Remove-Item Env:ZTSQL_PASSWORD
```

**Bash**

```bash
read -rsp "Reporting password: " ZTSQL_PASSWORD
echo
export ZTSQL_PASSWORD
dotnet run
unset ZTSQL_PASSWORD
```

The app prints a `ztsql` command with the port the OS assigned. At the
`Delivery>` prompt, enter these three deliveries, one per line.

```text
keyboard 12
mouse 8
keyboard 3
```

On a fresh database the last line prints
`Received 3 × keyboard. Total received so far is 15.` Leave the app running.

## Run a live report

In another terminal, install the SQL shell if needed.

```sh
dotnet tool install --global ZoneTree.Sql.Cli
```

Copy the `ztsql` command printed by the app. Enter the reporting password
when prompted, then run this query.

```sql
SELECT sku, COUNT(*) AS deliveries, SUM(quantity) AS units
FROM shipments
GROUP BY sku
ORDER BY sku;
```

| sku | deliveries | units |
| --- | ---: | ---: |
| keyboard | 2 | 15 |
| mouse | 1 | 8 |

Enter `mouse 4` at the receiving desk. Run the same query again in the
open SQL shell. The mouse row now shows **2 deliveries and 12 units**.

Type `.quit` in the shell and press Enter on an empty line at the receiving
desk. Restart the app from the same directory to keep recording deliveries.
The rows persist in `data/shop`. Use the newly printed command to reconnect.

## How the app shares its database

- `shop.OpenSession()` gives the clerk a local session. Registering `shop` in
  `Databases` lets the server open independent sessions on the same database.
  Each insert commits before the clerk sees the updated total.
- The app recreates the in-memory `reports` account on startup. Its read role
  lets the manager query shipments without modifying them.
- Port `0` asks the OS for a free port on loopback. Review the
  [network and TLS settings](server-guide.md#security) before accepting
  connections from other machines.
- The app owns the database. C# disposes the declarations in reverse order,
  stopping the server before closing the clerk's session and the database.

See [administration](server-guide.md#administration) for the interface a host
can implement to support user, database and backup commands.
