using System.Runtime.Loader;
using RowPipit.Server;
using RowPipit.Objects;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.UseSetting(WebHostDefaults.DetailedErrorsKey, "false");
var key = Environment.GetEnvironmentVariable("ROWPIPIT_API_KEY");
if (string.IsNullOrWhiteSpace(key))
    return Fail("Set ROWPIPIT_API_KEY to a random bearer token before starting the server.");
if (builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
    return Fail("Select the listening endpoint using --urls.");
var url = builder.Configuration["urls"] ?? "http://127.0.0.1:5078";
if (url.Contains(';') || !Uri.TryCreate(url, UriKind.Absolute, out var address) ||
    address.UserInfo.Length != 0 || address.PathAndQuery != "/" || address.Fragment.Length != 0 ||
    !(address.Scheme == "https" || address.Scheme == "http" && address.IsLoopback))
    return Fail("Use a single HTTPS endpoint or an HTTP loopback address.");
builder.WebHost.UseUrls(url);
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

using var db = new RowPipitServer(builder.Configuration["data"] ?? ".rowpipit");
var assembly = builder.Configuration["startup-assembly"];
var typeName = builder.Configuration["startup-type"];
if (assembly is null && typeName is null)
{
    db.Objects("shop", new ObjectModel().Entity<Customer>("customers").Entity<Purchase>("orders"));
    db.Table<Order, int>("orders", x => x.Id, i => i.Hash(x => x.CustomerId).Ordered(x => x.Total));
}
else
{
    if (string.IsNullOrWhiteSpace(assembly) || string.IsNullOrWhiteSpace(typeName))
        return Fail("Set both --startup-assembly and --startup-type.");
    // Local operator configuration only. A startup assembly runs with full host privileges.
    var module = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(assembly));
    var type = module.GetType(typeName, throwOnError: true)!;
    if (!typeof(IRowPipitStartup).IsAssignableFrom(type))
        return Fail("The selected type must implement IRowPipitStartup.");
    ((IRowPipitStartup)Activator.CreateInstance(type)!).Configure(db);
}

await using var app = builder.Build();
app.MapRowPipit(db, key);
await app.StartAsync();
Console.WriteLine($"READY {app.Urls.Single()}");
await Console.Out.FlushAsync();
await app.WaitForShutdownAsync();
return 0;

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}

internal sealed record Order(int Id, int CustomerId, decimal Total);

internal sealed class Customer
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public List<Purchase> Orders { get; set; } = [];
}

internal sealed class Purchase
{
    public long Id { get; set; }
    public decimal Total { get; set; }
    public Customer? Customer { get; set; }
}
