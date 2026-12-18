# One server, multiple .NET clients

RowPipit.Host opens the data files, restores the WAL and builds the indexes. Clients send HTTP requests to that process. Only the host needs file access. Each table has its own file and each connected application can reuse one RowPipitClient across concurrent requests.

## Try ten clients

From the repository root with the .NET 10 SDK and PowerShell, run

```powershell
dotnet build RowPipit.slnx -c Release
./samples/RemoteOrders/Demo.ps1 -Clients 10
```

The demo starts a child server on a free loopback port, creates ten independent connections and inserts ten orders per client. Every client verifies another client's orders and the server's choice of index. The script forcibly stops its own server, restarts it with the same files and reads all 100 orders again. It prints the temporary data directory and leaves it available for inspection. Use `-Clients 100` for a larger run.

## Run a persistent server

Set `ROWPIPIT_API_KEY` in the server and client environments to the same random secret. For local testing you can generate one in PowerShell with `$env:ROWPIPIT_API_KEY = [Guid]::NewGuid().ToString('N')`. Start both processes from that environment or supply the secret to each through your secret manager. Keep it out of command arguments and source control.

Run this command from the repository root. Use a fresh data directory for the example.

```sh
dotnet src/RowPipit.Host/bin/Release/net10.0/RowPipit.Host.dll --data .rowpipit --urls http://127.0.0.1:5078
```

With the portable host archive, extract it and run `dotnet RowPipit.Host.dll --data .rowpipit` from the extracted directory. It requires the ASP.NET Core 10 runtime. The default URL is `http://127.0.0.1:5078`. A line starting with `READY` announces the listening address after recovery. Stop with Ctrl+C. Reuse the same directory and schema on restart.

The standalone host also registers a `shop` object database in `objects-shop.rp`. Use `RowPipit.Objects.Client` and `client.Objects("shop", model)` for shared references, cycles and atomic transactions across graph nodes. The object database is independent of the example table. See `docs/objects.md` in the source tree for its model and a complete example.

The built-in `orders` table has primary key `Id`, a hash index on `CustomerId` and an ordered index on `Total`. Another terminal can run the following commands against the same server. The first two groups can run simultaneously.

```sh
dotnet samples/RemoteOrders/bin/Release/net10.0/RemoteOrders.dll http://127.0.0.1:5078 10 1
dotnet samples/RemoteOrders/bin/Release/net10.0/RemoteOrders.dll http://127.0.0.1:5078 10 101
dotnet samples/RemoteOrders/bin/Release/net10.0/RemoteOrders.dll http://127.0.0.1:5078 10 1 --verify
```

Arguments are URL, client count (1–100), first customer ID and optional `--verify`. Use separate customer ranges. The sample inserts deterministic IDs and duplicate inserts fail. Use `--verify` to read the same range again.

## Connect from C#

Reference `RowPipit.Client` from a .NET 10 application. It has no dependency on the storage engine or ASP.NET Core. The client record must match the server's JSON contract. This example uses a separate customer ID and assumes a fresh key.

```csharp
using RowPipit.Client;

var key = Environment.GetEnvironmentVariable("ROWPIPIT_API_KEY")
    ?? throw new InvalidOperationException("Set the API key.");
using var client = await RowPipitClient.ConnectAsync("http://127.0.0.1:5078", key);
var orders = client.Table<Order>("orders");
var version = await orders.InsertAsync(new(90001, 9000, 15.50m));
await orders.UpsertAsync(new(90001, 9000, 16.00m), expectedVersion: version);

var page = await orders.Where(o => o.CustomerId == 9000)
    .OrderByDescending(o => o.Id).Take(5).ToPageAsync();
Console.WriteLine($"{page.Rows.Length} orders via {page.Index}");

public sealed record Order(int Id, int CustomerId, decimal Total);
```

`ConnectAsync` checks the authenticated health endpoint. It owns its HTTP client and sets a 30-second timeout. For a caller-managed connection, use `new RowPipitClient(http, key)` with `BaseAddress` set. The caller owns HTTP settings, redirect policy and disposal in that case.

### Reads and queries

- `GetAsync(id)` returns one row or null. `GetVersionedAsync(id)` also returns a version for conditional writes.
- Apply operators in this order. Use `Where` with up to eight comparisons joined by `&&`, one `OrderBy` or `OrderByDescending`, `Skip`, `Take`, then optional `Select` of one scalar property. Each step is optional. Put the property on the left and a constant or captured field of the same type on the right. Use `==`, `!=` or supported range comparisons.
- Direct public properties can be `int`, `long`, `decimal`, `string`, `bool`, `Guid`, `DateTime`, `DateTimeOffset`, `DateOnly` or `TimeOnly`. Avoid nullable value types in remote expressions. Use simple immutable records that round-trip through System.Text.Json. Linked records can store IDs. Shared CLR object identity across rows is outside this API.
- Finish with `ToListAsync`, `ToArrayAsync`, `ToPageAsync`, `CountAsync` or `AnyAsync`. Synchronous enumeration, arbitrary method calls and unsupported operators are rejected. A captured field is read when you execute the query. No executable expression or client-selected CLR type travels over the wire.
- `ToPageAsync` returns rows plus `Index`, `UsesFallback`, `Candidates` and `Materialized`. An accepted query may still require scanning or sorting in memory on the server. A scalar projection runs on the server after paging. Aggregates honor paging and return a single result.
- The default page limit is 1,000 rows. Oversized reads fail with HTTP 422. Use `OrderBy` on a unique key and `Take` for predictable pages. For changing data, continue with `Where(x => x.Id > lastId)` and `OrderBy(x => x.Id)`. Separate requests can observe different writes.

### Writes and competing clients

`InsertAsync` rejects an existing key. `UpsertAsync` replaces an entire row or inserts a new one. Both return the new version. `DeleteAsync` returns whether a row was removed. To keep another client's edit, pass the version you read.

```csharp
var current = await orders.GetVersionedAsync(90001);
if (current is not null)
{
    try
    {
        var changed = current.Row with { Total = current.Row.Total + 1m };
        await orders.UpsertAsync(changed, expectedVersion: current.Version);
    }
    catch (RowPipitException e) when (e.Code == "version_conflict")
    {
        Console.WriteLine("Read the row again and resolve the competing edit.");
    }
}
```

An omitted version means an unconditional write. Versions expire after a change to that row, delete and reinsert, or server restart. `DeleteAsync(id, expectedVersion)` uses the same check. A conflict returns HTTP 409. Primary key and unique index violations also return 409 with code `duplicate_key`.

Each table serializes operations, including the version check and its write. Different tables can work independently. The table API has no multi-row transactions. Acknowledged changes have reached the table's write-ahead log. A disconnect or timeout can occur after a commit. Re-read the row before deciding how to retry. The client never automatically retries a mutation. `CheckpointAsync()` compacts a table file.

## Register your own tables

Reference `RowPipit.Server` in an ASP.NET Core 10 application. The package brings in the embedded `RowPipit` library. Keep the registry alive until the application has stopped.

```csharp
using RowPipit.Server;

var builder = WebApplication.CreateBuilder(args);
using var db = new RowPipitServer("private-data");
db.Table<Customer, int>("customers", c => c.Id, i => i.Hash(c => c.Email, unique: true));
await using var app = builder.Build();
app.MapRowPipit(db, Environment.GetEnvironmentVariable("ROWPIPIT_API_KEY")
    ?? throw new InvalidOperationException("Set the API key."));
await app.RunAsync("http://127.0.0.1:5078");

public sealed record Customer(int Id, string Email);
```

Alternatively, implement `IRowPipitStartup.Configure(RowPipitServer server)` on a public type with a parameterless constructor. Pass `--startup-assembly /absolute/path/Schema.dll --startup-type Company.Schema` to the standalone host. This replaces the demo registration. Use trusted local code only. Startup code runs with the server's privileges and its dependencies must be available to the host.

Names begin with an ASCII letter and contain up to 64 letters, digits, underscores or hyphens. Table names are case-insensitive, property names are case-sensitive. The file for `orders` is `table-orders.rp`. Use a private local directory and keep the record types, keys and index definitions stable across restarts. All live data must fit in memory. Back up important data with the server stopped.

## Operating limits

- Intended for trusted applications. One shared bearer key grants access to every registered table and object database, including writes, deletes and checkpoints. Use a random token of 16–256 characters, such as 32 random bytes encoded as hex. There are no per-user permissions or tenant boundaries.
- Use HTTP only on loopback. For remote clients use HTTPS, a certificate trusted by the clients and a restricted network. Configure the default certificate following the [Kestrel HTTPS guide](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/endpoints?view=aspnetcore-10.0). Supply one `--urls` address to the standalone host. Keep any HTTP hop behind a proxy private.
- Requests are JSON up to 1 MiB and responses up to 8 MiB. The server accepts up to 128 concurrent table and object operations per mapping and returns HTTP 429 when busy. This is an in-flight request limit, independent of idle connections. The server may need more working memory than the response size.
- The HTTP API uses `Authorization: Bearer <key>` on `GET /v1/health` and `POST /v1/tables/{name}/{operation}`. Table operations are `get`, `query`, `insert`, `upsert`, `delete` and `checkpoint`. Object operations use `POST /v1/objects/{name}/{operation}` with `read`, `commit` or `checkpoint`. Keep the client and server on matching alpha versions. The wire protocol and file format are experimental.

MIT license.
