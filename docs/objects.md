# RowPipit.Objects

Store linked .NET objects, load shared references and change multiple objects in one transaction. Use the same model and transaction API in memory, in a local file or through a RowPipit host. One object database can contain many entity types. It has one file, one write-ahead log (WAL) and one commit boundary.

| Use | Reference |
|---|---|
| Embedded application | `RowPipit.Objects` |
| Remote application | `RowPipit.Objects.Client` |
| ASP.NET Core host | `RowPipit.Server` |
| Standalone host | The portable `RowPipit.Host` distribution and ASP.NET Core 10 runtime |

Keep the package versions aligned. All examples use .NET 10. From a checkout, run `dotnet run -c Release --project samples/ObjectGraph -- shop.rp`. Each run creates a fresh customer with two purchases.

## Save and reopen a cycle

The example stores one customer with two purchases. Each purchase points back to the same customer. The two types can use the same numeric ID because their storage names differ.

```csharp
using RowPipit.Objects;

var model = new ObjectModel().Entity<Customer>("customers").Entity<Purchase>("orders");
var owner = new Customer { Name = "Ada" };
var a = new Purchase { Customer = owner, Total = 4m };
var b = new Purchase { Customer = owner, Total = 3m };
owner.Orders = [a, b];

using (var db = ObjectDatabase.Open("shop.rp", model))
    await db.SaveAsync(owner);

using (var db = ObjectDatabase.Open("shop.rp", model))
{
    using var tx = db.BeginTransaction();
    var first = await tx.GetAsync<Purchase>(a.Id) ?? throw new InvalidDataException();
    var second = await tx.GetAsync<Purchase>(b.Id) ?? throw new InvalidDataException();
    Console.WriteLine(ReferenceEquals(first.Customer, second.Customer)); // True
    Console.WriteLine(ReferenceEquals(first.Customer!.Orders[0], first)); // True

    first.Total += 1m;
    second.Total -= 1m;
    tx.Save(first, second);
    await tx.CommitAsync();
}

public sealed class Customer
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public List<Purchase> Orders { get; set; } = [];
}

public sealed class Purchase
{
    public long Id { get; set; }
    public decimal Total { get; set; }
    public Customer? Customer { get; set; }
}
```

Call `ObjectDatabase.InMemory(model)` to use the same transactions without files. Keep that handle open for as long as you need the data.

## Connect to a server

The standalone host registers the model above as `shop`. Its `objects-shop.rp` file is independent of the `orders` table in `table-orders.rp`. You can also register `server.Objects("shop", model)` on a `RowPipitServer` before calling `app.MapRowPipit(server, key)`. Register all the types that need to change together in the same model.

```csharp
using RowPipit.Client;
using RowPipit.Objects;
using RowPipit.Objects.Client;

var key = Environment.GetEnvironmentVariable("ROWPIPIT_API_KEY")
    ?? throw new InvalidOperationException("Set the API key.");
using var client = await RowPipitClient.ConnectAsync("http://127.0.0.1:5078", key);
var model = new ObjectModel().Entity<Customer>("customers").Entity<Purchase>("orders");
using var db = client.Objects("shop", model);
using var tx = db.BeginTransaction();
var customers = await tx.AllAsync<Customer>();
foreach (var customer in customers)
    Console.WriteLine($"{customer.Name} has {customer.Orders.Count} orders.");
```

Use the same class definitions as the first example. Client and server may have different CLR names if the registered aliases, property names, scalar types, nullability and relationship definitions agree. The server validates the model fingerprint and each change. No CLR types or constructors are selected by the caller.

To try the same sample remotely, build the solution in Release mode. Set `ROWPIPIT_API_KEY` to the same random secret in both environments. Start the host, then run the sample in a second terminal.

```sh
dotnet src/RowPipit.Host/bin/Release/net10.0/RowPipit.Host.dll --data .rowpipit
dotnet samples/ObjectGraph/bin/Release/net10.0/ObjectGraph.dll http://127.0.0.1:5078
```

The client owns the HTTP connection. Disposing the object database leaves that client usable. The shared key grants full access to registered tables and object databases. Use trusted applications and HTTPS outside loopback. Each transaction keeps its own local objects. The host receives separate read requests and one complete commit request, with no lock held during client think time.

## Identity and model rules

- Register each concrete class with `Entity<T>("alias")`. Choose stable, case-sensitive aliases up to 64 ASCII characters starting with a letter, followed by letters, digits, hyphens or underscores. The model freezes on first use. A change to the persisted shape requires an explicit data migration.
- Use a public parameterless constructor and simple public get/set properties. Public fields, indexers, read-only properties and unregistered targets are rejected. Mark excluded members with `[JsonIgnore]`. Keep constructors and accessors free of side effects.
- Each class needs an `int` or `long` property named `Id`. Use positive application IDs or leave zero for a randomly assigned positive ID when the graph is traversed. Prefer `long` for generated IDs. A collision raises a conflict. A generated ID can remain on a CLR object after rollback. An ID alone never proves that a transaction committed.
- Scalar properties support `int`, `long`, `decimal`, `string`, `bool`, `Guid`, `DateTime`, `DateTimeOffset`, `DateOnly` and `TimeOnly`, including nullable values. Use a registered class for a link or `List<T>` for an ordered list of links. Lists and their elements must be non-null. Repeated entries, self-links and longer cycles are supported. Set both ends explicitly when your domain needs a bidirectional relationship.
- A reference is the target alias plus ID. Multiple paths to the same key resolve to one CLR instance per transaction. Separate transactions create independent objects. Two different instances for the same key in one save are rejected. IDs on tracked objects cannot change.

## Transactions and conflicts

1. Create one `BeginTransaction()` scope per unit of work. Reuse the database across clients or threads. Await operations sequentially within a transaction.
2. `GetAsync<T>(id)` returns a matching object or null. `AllAsync<T>()` returns all roots of one type in ID order. Both eagerly load reachable links. Apply LINQ to the resulting local objects. The indexed remote LINQ provider belongs to the separate table API.
3. Edit local instances. `Save(root1, root2)` stages each reachable graph. A save includes changes to linked objects. `SaveAsync` on the database is a shortcut for inserting a new graph. To update existing data, load and save within the same transaction.
4. `Delete(entity)` stages removal of an object loaded by this transaction. Remove incoming links or delete their owners in the same commit. Unlinking alone keeps the target. A dangling link rejects the entire transaction. Deletions currently check the whole graph for remaining links.
5. `CommitAsync()` validates every observed version, including absent keys, and publishes all changes together. A full-type scan also checks the database revision, so any intervening commit can invalidate a scan. Disjoint point operations can commit independently. Read-only transactions can call `CommitAsync()` for a final consistency check.
6. On `ObjectConflictException`, discard this transaction, read again and resolve the conflict. A failed read or commit ends the transaction. `Rollback()` or disposal without commit discards staged changes. This does not undo assignments on caller-owned objects.

A timeout or transport failure can follow a successful durable commit. Reopen a fresh transaction and check the intended keys before deciding whether to retry. For operations requiring reconciliation after a lost response, use stable application IDs. There is no automatic mutation retry.

## Storage and limits

- Each file-backed commit writes one checksummed frame containing all changed nodes and deletions. The store builds the next state before appending. A successful commit flushes the file before publishing the new state. Reopening restores the snapshot, validates the WAL chain and removes an incomplete final frame. Corrupt complete frames fail closed.
- `await db.CheckpointAsync()` compacts a persistent database. By default the next write checkpoints after 1,000 commits. Use `checkpointInterval: 0` to disable automatic compaction. The graph file and its lock belong to one opener. Keep them in a private local directory. Stop the owner before copying the data file for backup.
- Transactions span types inside **one** object database. They cannot span separate files, ordinary tables or external systems. All data fits in RAM. Recovery targets process crashes. Power-loss durability is unverified. Back up important data and treat this alpha file format as experimental.
- A persisted commit is bounded by a 64 MiB encoded frame. Remote requests are limited to 1 MiB and responses to 8 MiB, including JSON overhead and read versions. Keep connected components small enough to read and write over the chosen transport. A large connected component can exceed these limits even when loaded by one ID. There is no lazy loading or automatic pagination of graphs.

MIT license.
