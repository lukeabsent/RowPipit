using RowPipit.Client;

var url = args.ElementAtOrDefault(0) ?? "http://127.0.0.1:5078";
var count = args.Length > 1 ? int.Parse(args[1]) : 10;
var first = args.Length > 2 ? int.Parse(args[2]) : 1;
var verify = args.ElementAtOrDefault(3) == "--verify";
if (count is < 1 or > 100 || first is < 1 or > 200_000_000 || args.Length > 4 || args.Length == 4 && !verify)
    throw new ArgumentException("Usage: RemoteOrders [url [clients (1-100) [firstCustomerId [--verify]]]]");
var key = Environment.GetEnvironmentVariable("ROWPIPIT_API_KEY")
    ?? throw new InvalidOperationException("Set ROWPIPIT_API_KEY to the server's key.");

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var token = deadline.Token;
var clients = new RowPipitClient[count];
try
{
    await Task.WhenAll(Enumerable.Range(0, count).Select(async n =>
        clients[n] = await RowPipitClient.ConnectAsync(url, key, token)));

    // Wait for every session before writing. Each client has ten distinct keys.
    if (!verify)
    {
        await Task.WhenAll(clients.Select(async (client, n) =>
        {
            var orders = client.Table<Order>("orders");
            foreach (var row in Expected(first + n))
                await orders.InsertAsync(row, token);
        }));
    }

    // Each client now checks its neighbour's writes, including the index chosen by the server.
    await Task.WhenAll(clients.Select(async (client, n) =>
    {
        var customer = first + (n + 1) % count;
        var orders = client.Table<Order>("orders");
        var query = orders.Where(x => x.CustomerId == customer);
        var page = await query.OrderBy(x => x.Id).Take(10).ToPageAsync(token);
        if (page.Index != nameof(Order.CustomerId) || !page.Rows.SequenceEqual(Expected(customer)) ||
            await query.CountAsync(token) != 10)
            throw new InvalidDataException($"Mismatch for customer {customer}.");
    }));
    Console.WriteLine($"{count} {(count == 1 ? "client" : "clients")} verified {count * 10} shared orders using the CustomerId index.");
}
finally
{
    foreach (var client in clients) client?.Dispose();
}

static IEnumerable<Order> Expected(int customer) =>
    Enumerable.Range(0, 10).Select(n => new Order(customer * 10 + n, customer, 10.25m + n));

internal sealed record Order(int Id, int CustomerId, decimal Total);
