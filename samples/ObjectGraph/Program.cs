using RowPipit.Client;
using RowPipit.Objects;
using RowPipit.Objects.Client;

var model = new ObjectModel().Entity<Customer>("customers").Entity<Purchase>("orders");
var target = args.FirstOrDefault() ?? "shop.rp";
var remote = Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
using var client = remote ? await RowPipitClient.ConnectAsync(target,
    Environment.GetEnvironmentVariable("ROWPIPIT_API_KEY") ?? throw new InvalidOperationException("Set the key.")) : null;
ObjectDatabase Open() => client is null ? ObjectDatabase.Open(target, model) : client.Objects("shop", model);

var owner = new Customer { Name = "Ada" };
var coffee = new Purchase { Customer = owner, Total = 4m };
var bread = new Purchase { Customer = owner, Total = 3m };
owner.Orders = [coffee, bread];

using (var db = Open())
    await db.SaveAsync(owner);

using (var db = Open())
{
    using (var tx = db.BeginTransaction())
    {
        var a = await tx.GetAsync<Purchase>(coffee.Id);
        var b = await tx.GetAsync<Purchase>(bread.Id);
        if (a?.Customer is null || b is null || !ReferenceEquals(a.Customer, b.Customer) ||
            !ReferenceEquals(a.Customer.Orders[0], a) || !ReferenceEquals(a.Customer.Orders[1], b))
            throw new InvalidDataException("Lost a reference.");
        Console.WriteLine($"Two orders share one customer, {a.Customer.Name}. The cycle is intact.");

        a.Total += 1m;
        b.Total -= 1m;
        tx.Save(a, b);
        await tx.CommitAsync();
    }
    using var check = db.BeginTransaction();
    var customer = await check.GetAsync<Customer>(owner.Id);
    if (customer is null || customer.Orders[0].Total != 5m || customer.Orders[1].Total != 2m)
        throw new InvalidDataException("Inconsistent totals.");
    Console.WriteLine("Both changes committed together.");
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
