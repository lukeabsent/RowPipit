using System.Diagnostics;
using System.Net;
using RowPipit.Client;
using RowPipit.Objects;
using RowPipit.Objects.Client;

namespace RowPipit.Tests;

public sealed class ServerProcessTests
{
    private sealed record Order(int Id, int CustomerId, decimal Total);

    [Fact]
    public async Task One_hundred_clients_share_one_host_and_recover_after_forced_exit()
    {
        const int count = 100;
        var directory = Directory.CreateTempSubdirectory("RowPipit-server-");
        var key = Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        string? beforeRestart = null;
        Order? winningRow = null;
        try
        {
            await WithHostAsync(directory, key, token, async address =>
            {
                var clients = new RowPipitClient[count];
                try
                {
                    await Task.WhenAll(Enumerable.Range(0, count).Select(async n =>
                        clients[n] = await RowPipitClient.ConnectAsync(address, key, token)));
                    var tables = clients.Select(c => c.Table<Order>("orders")).ToArray();
                    var orders = tables[0];

                    await Task.WhenAll(tables.Select((t, n) => t.InsertAsync(new(n, n, 1m), token)));
                    await orders.CheckpointAsync(token);
                    // All subsequent writes are WAL only. Read and update the next client's row.
                    await Task.WhenAll(tables.Select(async (table, n) =>
                    {
                        int id = (n + 1) % count;
                        var previous = await table.GetVersionedAsync(id, token);
                        Assert.NotNull(previous);
                        Assert.Equal(new Order(id, id, 1m), previous.Row);
                        await table.UpsertAsync(previous.Row with { Total = 2m }, previous.Version, token);
                        var version = await table.InsertAsync(new(id + count, id, 3m), token);
                        if (id % 2 == 0) Assert.True(await table.DeleteAsync(id + count, version, token));
                    }));

                    // Race on a single version. Exactly one conditional write can commit.
                    var seed = await orders.InsertAsync(new(-1, -1, 0m), token);
                    var attempts = await Task.WhenAll(tables.Select(async (table, n) =>
                    {
                        try { return await table.UpsertAsync(new(-1, n, 4m), seed, token); }
                        catch (RowPipitException e) when (e.StatusCode == HttpStatusCode.Conflict &&
                                                          e.Code == "version_conflict") { return null; }
                    }));
                    beforeRestart = Assert.Single(attempts, v => v is not null);
                    var current = await orders.GetVersionedAsync(-1, token);
                    Assert.NotNull(current);
                    Assert.Equal(Array.IndexOf(attempts, beforeRestart), current.Row.CustomerId);
                    Assert.Equal(beforeRestart, current.Version);
                    winningRow = current.Row;
                    Assert.Equal(151, await orders.CountAsync(token));
                }
                finally
                {
                    foreach (var client in clients) client?.Dispose();
                }
            });

            await WithHostAsync(directory, key, token, async address =>
            {
                using var client = await RowPipitClient.ConnectAsync(address, key, token);
                var orders = client.Table<Order>("orders");
                var all = await orders.OrderBy(x => x.Id).ToArrayAsync(token);
                Assert.Equal(151, all.Length);
                Assert.Equal(winningRow, all[0]);
                Assert.Equal(4m, all[0].Total);
                var primary = Enumerable.Range(0, count).Select(n => new Order(n, n, 2m));
                var secondary = Enumerable.Range(0, count).Where(n => n % 2 == 1)
                    .Select(n => new Order(n + count, n, 3m));
                Assert.Equal(primary.Concat(secondary), all.Skip(1));
                var page = await orders.Where(x => x.Total >= 3m).ToPageAsync(token);
                Assert.Equal(nameof(Order.Total), page.Index);
                Assert.Equal(51, page.Rows.Length);
                Assert.NotNull(beforeRestart);
                var error = await Assert.ThrowsAsync<RowPipitException>(() =>
                    orders.DeleteAsync(-1, beforeRestart, token));
                Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
                var fresh = await orders.GetVersionedAsync(-1, token);
                Assert.NotNull(fresh);
                Assert.True(await orders.DeleteAsync(-1, fresh.Version, token));
                Assert.Equal(150, await orders.CountAsync(token));
            });
        }
        finally
        {
            for (int attempt = 0; ; attempt++)
            {
                try { directory.Delete(recursive: true); break; }
                catch (IOException) when (attempt < 20) { await Task.Delay(50); }
            }
        }
    }

    // These client types have different CLR names from the built-in host model.
    public sealed class Owner
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public List<Sale> Orders { get; set; } = [];
    }

    public sealed class Sale
    {
        public long Id { get; set; }
        public decimal Total { get; set; }
        public Owner? Customer { get; set; }
    }

    [Fact]
    public async Task Graph_commits_survive_a_killed_host_and_keep_a_single_winner()
    {
        const int count = 100;
        var directory = Directory.CreateTempSubdirectory("RowPipit-graphs-");
        var key = Guid.NewGuid().ToString("N");
        var model = new ObjectModel().Entity<Sale>("orders").Entity<Owner>("customers");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        int winner = 0;
        try
        {
            await WithHostAsync(directory, key, token, async address =>
            {
                var clients = new RowPipitClient[count];
                var databases = new ObjectDatabase[count];
                var competing = new ObjectTransaction[count];
                try
                {
                    await Task.WhenAll(Enumerable.Range(0, count).Select(async n =>
                    {
                        clients[n] = await RowPipitClient.ConnectAsync(address, key, token);
                        databases[n] = clients[n].Objects("shop", model);
                    }));
                    await Task.WhenAll(databases.Select(async (db, n) =>
                    {
                        var owner = new Owner { Id = n + 1, Name = "before" };
                        owner.Orders = [new() { Id = n * 3 + 1, Customer = owner },
                            new() { Id = n * 3 + 2, Customer = owner }];
                        await db.SaveAsync(owner);
                    }));
                    await databases[0].CheckpointAsync(token);

                    // Rotate ownership. Each client changes a graph created by a different connection.
                    await Task.WhenAll(databases.Select(async (db, n) =>
                    {
                        int other = (n + 1) % count;
                        using var tx = db.BeginTransaction();
                        var owner = await tx.GetAsync<Owner>(other + 1, token);
                        Assert.NotNull(owner);
                        tx.Delete(owner.Orders[1]);
                        owner.Name = "after";
                        owner.Orders[0].Total = other + 1;
                        owner.Orders[1] = new() { Id = other * 3 + 3, Total = 99m, Customer = owner };
                        tx.Save(owner);
                        await tx.CommitAsync(token);
                    }));

                    // Prepare all contenders before letting any of them commit.
                    await Task.WhenAll(databases.Select(async (db, n) =>
                    {
                        var tx = competing[n] = db.BeginTransaction();
                        var owner = await tx.GetAsync<Owner>(1, token);
                        Assert.NotNull(owner);
                        owner.Name = $"winner-{n + 1}";
                        owner.Orders[0].Total = n + 1;
                        tx.Save(owner, new Sale { Id = 1000 + n, Total = n + 1 });
                    }));
                    var attempts = await Task.WhenAll(competing.Select(async (tx, n) =>
                    {
                        try { await tx.CommitAsync(token); return n + 1; }
                        catch (ObjectConflictException) { return 0; }
                    }));
                    winner = Assert.Single(attempts, id => id > 0);
                }
                finally
                {
                    foreach (var tx in competing) tx?.Dispose();
                    foreach (var db in databases) db?.Dispose();
                    foreach (var client in clients) client?.Dispose();
                }
            });

            await WithHostAsync(directory, key, token, async address =>
            {
                using var client = await RowPipitClient.ConnectAsync(address, key, token);
                using var db = client.Objects("shop", model);
                using var tx = db.BeginTransaction();
                var owners = await tx.AllAsync<Owner>(token);
                var orders = await tx.AllAsync<Sale>(token);
                Assert.Equal(count, owners.Count);
                Assert.Equal(2 * count + 1, orders.Count);
                Assert.Equal(1000 + winner - 1, orders[^1].Id);
                Assert.Equal(winner, orders[^1].Total);
                for (int n = 0; n < count; n++)
                {
                    var owner = owners[n];
                    Assert.Equal(n + 1, owner.Id);
                    Assert.Equal(n == 0 ? $"winner-{winner}" : "after", owner.Name);
                    Assert.Equal(2, owner.Orders.Count);
                    Assert.Same(owner, owner.Orders[0].Customer);
                    Assert.Same(owner, owner.Orders[1].Customer);
                    Assert.Same(orders[2 * n], owner.Orders[0]);
                    Assert.Same(orders[2 * n + 1], owner.Orders[1]);
                    Assert.Equal(n * 3 + 1, owner.Orders[0].Id);
                    Assert.Equal(n * 3 + 3, owner.Orders[1].Id);
                    Assert.Equal(n == 0 ? winner : n + 1, owner.Orders[0].Total);
                    Assert.Equal(99m, owner.Orders[1].Total);
                }
                await tx.CommitAsync(token);
            });
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task WithHostAsync(DirectoryInfo directory, string key, CancellationToken token,
        Func<string, Task> exercise)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = directory.FullName,
            ArgumentList =
            {
                Path.Combine(AppContext.BaseDirectory, "RowPipit.Host.dll"),
                "--urls", "http://127.0.0.1:0", "--data", directory.FullName
            },
            Environment = { ["ROWPIPIT_API_KEY"] = key }
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start host.");
        var errors = process.StandardError.ReadToEndAsync(token);
        try
        {
            string? line;
            do
            {
                line = await process.StandardOutput.ReadLineAsync(token);
                if (line is null) Assert.Fail($"Server exited before startup. {await errors}");
            } while (!line.StartsWith("READY ", StringComparison.Ordinal));
            await exercise(line[6..]).WaitAsync(token);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
            foreach (var file in new[] { "table-orders.rp", "objects-shop.rp" })
            {
                var path = Path.Combine(directory.FullName, file);
                if (File.Exists(path)) await ProcessExit.WaitForFilesAsync(path);
            }
        }
    }
}
