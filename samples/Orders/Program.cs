using System.Diagnostics;
using RowPipit;

var orders = new Table<Order, int>(x => x.Id, index => index.Hash(x => x.CustomerId));
var seed = Enumerable.Range(1, 100_000).Select(i => new Order(i, i % 100)).ToArray();
foreach (var order in seed) orders.Insert(order);

// The primary index is ordered. Read the newest three qualifying rows.
var recent = orders.Query().Where(x => x.Id > 80_000)
    .OrderByDescending(x => x.Id).Take(3);

Console.WriteLine(recent.Explain());
var page = recent.ToArrayWithStats();
Console.WriteLine($"{page.Candidates:N0} candidates, {page.Materialized} loaded");
Console.WriteLine(string.Join(", ", page.Rows.Select(x => x.Id)));

var customer = orders.Query().Where(x => x.CustomerId == 42);
Console.WriteLine($"{customer.Explain()} — {customer.Count():N0} orders");

if (page.Candidates != 20_000 || page.Materialized != 3 ||
    !page.Rows.Select(x => x.Id).SequenceEqual([100_000, 99_999, 99_998]) ||
    customer.Count() != 1_000 || customer.Explain().Index != nameof(Order.CustomerId))
    throw new InvalidOperationException("The example produced unexpected results or used the wrong index.");

if (args.Contains("--measure"))
{
    Order[] Indexed() => recent.ToArray();
    Order[] ArrayLinq() => seed.Where(x => x.Id > 80_000).OrderByDescending(x => x.Id).Take(3).ToArray();
    if (!Indexed().SequenceEqual(ArrayLinq()))
        throw new InvalidOperationException("Results differ from LINQ to Objects.");

    const int warmup = 10, samples = 51;
    var indexed = new double[samples];
    var baseline = new double[samples];
    for (var i = -warmup; i < samples; i++)
    {
        var first = Measure(i % 2 == 0 ? Indexed : ArrayLinq);
        var second = Measure(i % 2 == 0 ? ArrayLinq : Indexed);
        if (i < 0) continue;
        (indexed[i], baseline[i]) = i % 2 == 0 ? (first, second) : (second, first);
    }

    Console.WriteLine($".NET {Environment.Version}, 100,000 rows, {samples} samples, median per call");
    Console.WriteLine($"RowPipit (reused query)  {indexed.Order().ElementAt(samples / 2):N2} us");
    Console.WriteLine($"Array LINQ               {baseline.Order().ElementAt(samples / 2):N2} us");
}

static double Measure(Func<Order[]> read)
{
    var start = Stopwatch.GetTimestamp();
    var result = read();
    var elapsed = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
    GC.KeepAlive(result);
    return elapsed;
}

public sealed record Order(int Id, int CustomerId);
