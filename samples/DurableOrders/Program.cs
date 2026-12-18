using RowPipit;

// Run twice with the same path. The second process finds the previous visit.
var path = args.Length == 1 ? args[0] : "orders.rp";
using var orders = Table<Order, int>.Open(path, x => x.Id,
    i => i.Hash(x => x.CustomerId).Ordered(x => x.Total));

var recovery = orders.Recovery!;
Console.WriteLine($"Checkpoint {recovery.CheckpointSequence}, replayed {recovery.ReplayedWrites} writes, " +
                  $"removed {recovery.TruncatedBytes} incomplete bytes");

if (!orders.TryGet(1, out var order))
{
    order = new Order(1, 42, 12.50m, 0);
    orders.Insert(order);
    orders.Checkpoint();
}

// Leave the update in the WAL. Reopening restores the snapshot, then the update.
orders.Upsert(order with { Visits = order.Visits + 1 });
var query = orders.Query().Where(x => x.CustomerId == 42);
var saved = query.ToArrayWithStats();
var visits = saved.Rows.Single(x => x.Id == 1).Visits;
Console.WriteLine($"{saved.Plan}, visits {visits}");
if (saved.Plan.Index != nameof(Order.CustomerId) || visits != order.Visits + 1)
    throw new InvalidOperationException("Unexpected index or value.");

public sealed record Order(int Id, int CustomerId, decimal Total, int Visits);
