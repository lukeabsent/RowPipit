![RowPipit — a pipit perched on an index line](assets/rowpipit.jpg)

# RowPipit — LINQ-native by design.

**An in-memory object database for .NET with optional disk persistence, atomic transactions, and LINQ queries that travel from client to server without SQL translation.**

Write a query against an indexed table in C#. Run it in your application or on a shared RowPipit server. For remote queries, the client encodes supported LINQ operations as JSON and sends them over HTTP. The server rebuilds the LINQ expression and executes it against its own indexes.

Use the object API to store shared references and cycles, and commit changes across multiple types in one transaction. [Querying through object relationships](ROADMAP.md) is next on the roadmap.

[Run the example](#try-it) · [Keep data on disk](#keep-data-on-disk) · [Store linked objects](#store-linked-objects) · [Share one server](#share-one-server) · [Query behavior](docs/queries.md) · [Roadmap](ROADMAP.md) · [Contributing](CONTRIBUTING.md) · [Origins and AI](#project-origins-and-ai-assistance) · [MIT license](LICENSE)

**Alpha · .NET 10 · Standalone embedded engine · Optional HTTP client and server**

## Try it

From a checkout with the .NET 10 SDK installed, run the [orders example](samples/Orders/Program.cs).

```sh
dotnet run -c Release --project samples/Orders
```

The example inserts 100,000 orders and asks for the three newest orders above a cutoff. It uses increasing IDs as the order sequence.

```csharp
using RowPipit;

var orders = new Table<Order, int>(x => x.Id, index => index.Hash(x => x.CustomerId));
for (var i = 1; i <= 100_000; i++)
    orders.Insert(new Order(i, i % 100));

var recent = orders.Query()
    .Where(x => x.Id > 80_000)
    .OrderByDescending(x => x.Id)
    .Take(3);

Console.WriteLine(recent.Explain());
var page = recent.ToArrayWithStats();
Console.WriteLine($"{page.Candidates:N0} candidates, {page.Materialized} loaded");
Console.WriteLine(string.Join(", ", page.Rows.Select(x => x.Id)));

public sealed record Order(int Id, int CustomerId);
```

```text
Index on Id
20,000 candidates, 3 loaded
100000, 99999, 99998
```

![The primary index uses binary search to locate 20,000 matching keys and reads just the three highest IDs](assets/ordered-page.svg)

The primary key supports exact lookup and ordered access. RowPipit finds the matching interval in the sorted keys, takes three row handles from the high end, then reads those three records. The same table can answer an equality query through a secondary hash index.

```csharp
var customer = orders.Query().Where(x => x.CustomerId == 42);
Console.WriteLine(customer.Explain());  // Index on CustomerId
Console.WriteLine(customer.Count());    // 1000
```

## Keep data on disk

Use `new Table<...>(...)` for temporary data. Use `Table<...>.Open(...)` to create or reopen a local table. Both have the same query API.

```csharp
using RowPipit;

using var orders = Table<Order, int>.Open("orders.rp", x => x.Id,
    index => index.Hash(x => x.CustomerId));

if (!orders.TryGet(1, out var current))
{
    orders.Insert(new Order(1, 42));
    orders.Checkpoint(); // Optional. Compact the WAL into a fresh snapshot.
}
else
{
    Console.WriteLine($"Recovered order {current.Id} for customer {current.CustomerId}");
}

public sealed record Order(int Id, int CustomerId);
```

An acknowledged write has already been flushed to the write-ahead log (WAL). Reopening restores the last snapshot, replays later operations and rebuilds the indexes. For a working example, run these two commands from the same directory with a new demo file.

```sh
dotnet run -c Release --project samples/DurableOrders -- demo.rp
dotnet run -c Release --project samples/DurableOrders -- demo.rp
```

The second run reports one replayed write and `visits 2`. The [persistence guide](docs/persistence.md) covers checkpoints, JSON contracts, backups, failures and recovery limits.

## Store linked objects

Use [RowPipit.Objects](docs/objects.md) for classes that refer to other objects. Link a customer to its orders and each order back to its customer. After reopening the database, both orders resolve to the same customer instance within a transaction.

```csharp
var model = new ObjectModel().Entity<Customer>("customers").Entity<Purchase>("orders");
using var db = ObjectDatabase.Open("shop.rp", model);
using var tx = db.BeginTransaction();
var order = await tx.GetAsync<Purchase>(orderId);
if (order?.Customer is { } customer)
{
    customer.Name = "Ada";
    order.Total = 12.50m;
    tx.Save(order);
    await tx.CommitAsync();
}
```

A single commit saves both edits. A competing change to an object you read raises `ObjectConflictException`. For shared access, use `client.Objects("shop", model)` with the same transaction API.

The [runnable example](samples/ObjectGraph/Program.cs) builds a cycle, checks reference identity and commits a transfer between orders.

```sh
dotnet run -c Release --project samples/ObjectGraph -- shop.rp
```

## Share one server

One server process opens the data files. Independent clients query the same indexes and can use row versions to detect competing edits. Run the [multi-client demo](samples/RemoteOrders/Demo.ps1) from PowerShell in a checkout with the .NET 10 SDK.

```powershell
dotnet build RowPipit.slnx -c Release
./samples/RemoteOrders/Demo.ps1 -Clients 10
```

Ten clients insert 100 orders, read each other's rows and verify the index used. The demo terminates its child server, reopens the same files and checks all 100 orders again.

```csharp
using RowPipit.Client;

var key = Environment.GetEnvironmentVariable("ROWPIPIT_API_KEY")!;
using var client = await RowPipitClient.ConnectAsync("http://127.0.0.1:5078", key);
var orders = client.Table<Order>("orders");
var page = await orders.Where(o => o.CustomerId == 42)
    .OrderByDescending(o => o.Id).Take(10).ToPageAsync();

public sealed record Order(int Id, int CustomerId, decimal Total);
```

For a running server, use the [client and server guide](docs/network.md). It covers the standalone host, ASP.NET Core integration, custom tables, supported LINQ operators and version conflicts. The remote API accepts a restricted query language and uses one shared key for all tables. Use it with trusted applications.

## Choosing an index

| Query | Configure | What happens |
|---|---|---|
| Fetch one record by ID | Primary key, always present | `orders.TryGet(id, out var order)` reads by key |
| Page by numeric primary key | Primary key, always present | The ordered index can skip directly to a page |
| Match one customer | `index.Hash(x => x.CustomerId)` | An equality lookup selects matching handles |
| Filter prices within a range | `index.Ordered(x => x.Price)` | Binary searches locate the range |
| Reject duplicate reference numbers | `index.Hash(x => x.Reference, unique: true)` | The table checks uniqueness before changing rows or indexes |

With the embedded API, many valid LINQ expressions use a full snapshot. This includes `Contains` over a set, a filter after `Take`, and joins. RowPipit delegates the **whole expression** to LINQ to Objects in those cases. Check `query.Explain().UsesFallback` when the cost of a scan matters.

## When to use it

RowPipit is designed for read-heavy data that fits in RAM, such as catalogs or recent event histories. Use immutable records for the table API, including their indexed properties. To change a row, replace it with `Upsert`. In-place edits can leave indexes stale.

Persistent tables allow one open instance per local file and flush each mutation synchronously. This alpha targets process crashes. Use the object API for persistent relationships and atomic transactions within one object database. Each regular table mutation stands alone. There is no SQL layer. Keep backups of important data. Ordered indexes use sorted lists, so inserting into the middle of a large index can be expensive. See [query behavior and limitations](docs/queries.md) for the supported shapes, consistency model and trade-offs.

## Build and use locally

```sh
dotnet build RowPipit.slnx -c Release
dotnet test RowPipit.slnx -c Release --no-build
dotnet pack src/RowPipit -c Release --no-build -o artifacts
dotnet pack src/RowPipit.Client -c Release --no-build -o artifacts
dotnet pack src/RowPipit.Server -c Release --no-build -o artifacts
dotnet pack src/RowPipit.Objects -c Release --no-build -o artifacts
dotnet pack src/RowPipit.Objects.Client -c Release --no-build -o artifacts
dotnet publish src/RowPipit.Host -c Release --no-build -o artifacts/host
dotnet run -c Release --project samples/Orders -- --measure
```

To use the locally built package in another .NET 10 project, pass the path to the `artifacts` directory as the package source.

```sh
dotnet add package RowPipit --version 0.1.0-alpha.4 --source /path/to/RowPipit/artifacts
```

The optional measurement compares equivalent queries on the same records after verifying the results. It measures the memory-only table and excludes index construction and disk I/O. Use your own workload to decide whether the extra memory and write cost are worthwhile.

## Project origins and AI assistance

This project is based on a very old idea I once implemented. With the help of AI, it has now been rewritten from scratch and refined. AI was also used to help create the artwork and documentation.

## License

RowPipit is released under the [MIT license](LICENSE).
