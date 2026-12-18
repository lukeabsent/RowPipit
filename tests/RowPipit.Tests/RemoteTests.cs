using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using RowPipit.Client;
using RowPipit.Server;
using RowPipit.Objects;
using RowPipit.Objects.Client;

namespace RowPipit.Tests;

public sealed class RemoteTests
{
    private sealed record Order(int Id, int CustomerId, decimal Total);

    private sealed record Note(int Id, string Text, bool Active, Guid Owner);

    // Every test uses a real TCP listener, separate clients and a fresh data directory.
    private static async Task WithServerAsync(Func<RowPipitClient, RowPipitClient, string, string, Task> test)
    {
        var directory = Directory.CreateTempSubdirectory("RowPipit-remote-");
        try
        {
            var key = Guid.NewGuid().ToString("N");
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            using var db = new RowPipitServer(directory.FullName);
            db.Table<Order, int>("orders", x => x.Id, i => i.Hash(x => x.CustomerId).Ordered(x => x.Total));
            db.Table<Order, int>("archive", x => x.Id, i => i.Hash(x => x.CustomerId, unique: true));
            db.Table<Note, int>("notes", x => x.Id, i => i.Hash(x => x.Owner));
            db.Objects("shop", GraphModel());
            await using var app = builder.Build();
            app.MapRowPipit(db, key, maxPageSize: 50);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await app.StartAsync(timeout.Token);
            try
            {
                string address = app.Urls.Single();
                using var first = await RowPipitClient.ConnectAsync(address, key, timeout.Token);
                using var second = await RowPipitClient.ConnectAsync(address, key, timeout.Token);
                await test(first, second, address, key).WaitAsync(timeout.Token);
            }
            finally
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await app.StopAsync(shutdown.Token);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task ExpectStatus(HttpStatusCode status, Func<Task> request)
    {
        var error = await Assert.ThrowsAsync<RowPipitException>(request);
        Assert.Equal(status, error.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(error.Code));
    }

    [Fact]
    public Task Clients_share_a_table_but_named_tables_are_independent() =>
        WithServerAsync(async (first, second, _, _) =>
        {
            var writes = first.Table<Order>("orders");
            var reads = second.Table<Order>("orders");
            var archive = second.Table<Order>("archive");
            var order = new Order(7, 42, 12.50m);
            string version = await writes.InsertAsync(order);
            Assert.Equal(order, await reads.GetAsync(7));
            Assert.Null(await archive.GetAsync(7));
            await archive.InsertAsync(order);
            var update = order with { CustomerId = 11, Total = 19m };
            var next = await reads.UpsertAsync(update, version);
            Assert.NotEqual(version, next);
            await writes.CheckpointAsync();

            Assert.False(await writes.Where(x => x.CustomerId == 42).AnyAsync());
            var indexed = await writes.Where(x => x.CustomerId == 11).ToPageAsync();
            Assert.Equal(nameof(Order.CustomerId), indexed.Index);
            Assert.Equal(update, Assert.Single(indexed.Rows));
            Assert.True(await writes.DeleteAsync(7, next));
            Assert.False(await writes.DeleteAsync(7));
            Assert.Null(await reads.GetVersionedAsync(7));
            Assert.False(await reads.AnyAsync());
            Assert.Equal(order, await first.Table<Order>("archive").GetAsync(7));
            await ExpectStatus(HttpStatusCode.NotFound, () => first.Table<Order>("unknown").CountAsync());
        });

    // Release both requests together. A failed compare-and-swap must never overwrite the winner.
    private static async Task<(int Winner, string Version)> RaceAsync(Func<Task<string>> a, Func<Task<string>> b)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string?> TryWrite(Func<Task<string>> write)
        {
            await start.Task;
            try { return await write(); }
            catch (RowPipitException e) when (e.StatusCode == HttpStatusCode.Conflict) { return null; }
        }

        var attempts = Task.WhenAll(TryWrite(a), TryWrite(b));
        start.SetResult();
        var results = await attempts;
        var version = Assert.Single(results, x => x is not null);
        Assert.False(string.IsNullOrWhiteSpace(version));
        return (Array.IndexOf(results, version), version!);
    }

    [Fact]
    public Task Simultaneous_inserts_and_versioned_updates_each_have_one_winner() =>
        WithServerAsync(async (first, second, _, _) =>
        {
            var a = first.Table<Order>("orders");
            var b = second.Table<Order>("orders");
            Order[] initial = [new(1, 10, 1m), new(1, 20, 2m)];
            var insert = await RaceAsync(() => a.InsertAsync(initial[0]), () => b.InsertAsync(initial[1]));
            Assert.Equal(1, await b.CountAsync());
            var before = await a.GetVersionedAsync(1);
            Assert.NotNull(before);
            Assert.Equal(initial[insert.Winner], before.Row);
            Assert.Equal(insert.Version, before.Version);

            Order[] changed = [new(1, 30, 3m), new(1, 40, 4m)];
            var update = await RaceAsync(() => a.UpsertAsync(changed[0], before.Version),
                () => b.UpsertAsync(changed[1], before.Version));
            var after = await b.GetVersionedAsync(1);
            Assert.NotNull(after);
            Assert.Equal(changed[update.Winner], after.Row);
            Assert.Equal(update.Version, after.Version);
            await ExpectStatus(HttpStatusCode.Conflict, () => a.DeleteAsync(1, before.Version));
            Assert.True(await b.DeleteAsync(1, after.Version));

            // Reusing the key and the identical payload must not revive an old token.
            var recreated = await a.InsertAsync(after.Row);
            Assert.NotEqual(after.Version, recreated);
            await ExpectStatus(HttpStatusCode.Conflict, () => b.UpsertAsync(initial[0], after.Version));
            Assert.Equal(after.Row, await b.GetAsync(1));
        });

    [Fact]
    public Task A_rejected_unique_value_leaves_both_indexes_and_versions_intact() =>
        WithServerAsync(async (first, second, _, _) =>
        {
            var a = first.Table<Order>("archive");
            var b = second.Table<Order>("archive");
            var one = new Order(1, 12, 1m);
            var two = new Order(2, 14, 2m);
            await a.InsertAsync(one);
            var version = await b.InsertAsync(two);
            await ExpectStatus(HttpStatusCode.Conflict, () => b.InsertAsync(one with { Id = 3 }));
            await ExpectStatus(HttpStatusCode.Conflict, () => a.UpsertAsync(two with { CustomerId = 12 }, version));
            Assert.Equal(two, await a.GetAsync(2));
            Assert.Null(await a.GetAsync(3));
            Assert.Equal(one, Assert.Single(await b.Where(x => x.CustomerId == 12).ToArrayAsync()));
            Assert.Equal(two, Assert.Single(await b.Where(x => x.CustomerId == 14).ToArrayAsync()));
            Assert.True(await a.DeleteAsync(2, version));
        });

    [Fact]
    public Task Queries_use_indexes_on_the_server_and_rebind_captured_values_each_time() =>
        WithServerAsync(async (first, second, _, _) =>
        {
            var writer = first.Table<Order>("orders");
            var reader = second.Table<Order>("orders");
            foreach (int id in new[] { 5, 3, 2, 1, 4 })
                await writer.UpsertAsync(new(id, id % 2, id * 1.25m));

            var page = await reader.Where(x => x.Id >= 2 && x.Id < 5)
                .OrderByDescending(x => x.Id).Skip(1).Take(1).Select(x => x.Id).ToPageAsync();
            Assert.False(page.UsesFallback);
            Assert.Equal(nameof(Order.Id), page.Index);
            Assert.Equal(3, page.Candidates);
            Assert.Equal(1, page.Materialized);
            Assert.Equal([3], page.Rows);

            decimal low = 2.50m;
            var prices = reader.Where(x => x.Total >= low && x.Total < 6.25m);
            var range = await prices.ToPageAsync();
            Assert.Equal(nameof(Order.Total), range.Index);
            Assert.Equal([2, 3, 4], range.Rows.Select(x => x.Id).Order().ToArray());
            low = 3.75m;
            Assert.Equal(2, await prices.CountAsync());
            var ids = await prices.OrderBy(x => x.Id).Select(x => x.Id).ToListAsync();
            Assert.Equal([3, 4], ids);
            Assert.Equal(1, await prices.Skip(1).Take(1).CountAsync());
            Assert.False(await prices.Take(0).AnyAsync());

            var combined = await reader.Where(x => x.CustomerId == 1).Where(x => x.Total > 2m)
                .OrderByDescending(x => x.Id).Select(x => x.Id).ToArrayAsync();
            Assert.Equal([5, 3], combined);
        });

    [Fact]
    public Task Page_limits_reject_oversize_reads_without_silent_truncation() =>
        WithServerAsync(async (first, second, _, _) =>
        {
            var writer = first.Table<Order>("orders");
            var reader = second.Table<Order>("orders");
            for (int id = 1; id <= 51; id++)
                await writer.InsertAsync(new(id, 1, id));

            Assert.Equal(51, await reader.CountAsync());
            Assert.True(await reader.AnyAsync());
            await ExpectStatus(HttpStatusCode.UnprocessableEntity, () => reader.ToListAsync());
            await ExpectStatus(HttpStatusCode.UnprocessableEntity, () => reader.Take(51).ToArrayAsync());
            var firstPage = await reader.OrderBy(x => x.Id).Take(50).Select(x => x.Id).ToArrayAsync();
            Assert.Equal(Enumerable.Range(1, 50), firstPage);
            Assert.Equal(51, Assert.Single(await reader.OrderBy(x => x.Id).Skip(50).Take(50).ToListAsync()).Id);
        });

    [Fact]
    public Task Unsupported_queries_are_rejected_and_cancelled_writes_do_not_reach_the_server() =>
        WithServerAsync(async (first, second, _, _) =>
        {
            var orders = first.Table<Order>("orders");
            await Assert.ThrowsAsync<NotSupportedException>(() => orders.Take(1).Where(x => x.Id == 2).ToListAsync());
            await Assert.ThrowsAsync<NotSupportedException>(() => orders.Select(x => x.Id + 1).ToArrayAsync());
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                orders.InsertAsync(new(1, 5, 4m), cancelled.Token));
            Assert.False(await second.Table<Order>("orders").AnyAsync());
        });

    [Fact]
    public Task Auth_and_invalid_payloads_are_rejected_before_touching_rows() =>
        WithServerAsync(async (first, _, address, key) =>
        {
            await ExpectStatus(HttpStatusCode.Unauthorized, async () =>
            {
                using var wrong = await RowPipitClient.ConnectAsync(address, Guid.NewGuid().ToString("N"));
                await wrong.Table<Order>("orders").CountAsync();
            });
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            using var unauthorized = await http.PostAsJsonAsync("v1/tables/orders/insert",
                new { row = new Order(1, 2, 3m) });
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var missingKey = await http.PostAsJsonAsync("v1/tables/orders/insert",
                new { row = new { customerId = 2, total = 3m } });
            Assert.Equal(HttpStatusCode.BadRequest, missingKey.StatusCode);
            foreach (var filter in new[]
            {
                new { property = "Missing", @operator = "Equal", value = 1 },
                new { property = "Id", @operator = "Unknown", value = 1 }
            })
            {
                using var response = await http.PostAsJsonAsync("v1/tables/orders/query",
                    new { filters = new[] { filter }, orderBy = (string?)null, descending = false, skip = 0,
                        take = 1, select = (string?)null, terminal = "rows" });
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }
            Assert.False(await first.Table<Order>("orders").AnyAsync());
        });

    [Fact]
    public Task Large_requests_and_responses_are_bounded_and_small_projections_still_work() =>
        WithServerAsync(async (first, second, _, _) =>
        {
            var table = first.Table<Note>("notes");
            var owner = Guid.NewGuid();
            await ExpectStatus(HttpStatusCode.RequestEntityTooLarge,
                () => table.InsertAsync(new(100, new string('a', 1024 * 1024), true, owner)));
            var body = new string('b', 950_000);
            for (int n = 0; n < 9; n++) await table.InsertAsync(new(n, body, true, owner));
            var read = second.Table<Note>("notes").Where(x => x.Owner == owner && x.Active == true);
            Assert.Equal(9, await read.CountAsync());
            await ExpectStatus(HttpStatusCode.UnprocessableEntity, () => read.ToArrayAsync());
            Assert.Equal(body, Assert.Single(await read.Take(1).Select(x => x.Text).ToArrayAsync()));
            var ids = await read.OrderBy(x => x.Id).Select(x => x.Id).ToListAsync();
            Assert.Equal(Enumerable.Range(0, 9), ids);
        });

    [Fact]
    public Task Malformed_requests_do_not_mutate_rows_or_bypass_transport_checks() =>
        WithServerAsync(async (first, _, address, key) =>
        {
            using var insecure = new HttpClient { BaseAddress = new Uri("http://example.invalid/") };
            Assert.Throws<ArgumentException>(() => new RowPipitClient(insecure, key));
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            const string insert = "v1/tables/orders/insert";
            using var plain = await http.PostAsync(insert, new StringContent("{}"));
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, plain.StatusCode);
            foreach (var json in new[]
            {
                "null", "[]", "{", """{"row":null}""",
                """{"row":{"id":1,"id":2,"customerId":1,"total":2}}""",
                """{"row":{"id":1,"Id":2,"customerId":1,"total":2}}""",
                """{"row":{"id":1,"customerId":1,"total":2,"extra":"unknown"}}""",
                """{"row":{"id":1,"customerId":1,"total":2},"expectedVersion":"old"}"""
            })
            {
                using var response = await http.PostAsync(insert,
                    new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }
            using var oversized = await http.PostAsync(insert, new ByteArrayContent(new byte[1024 * 1024 + 1])
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") }
            });
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
            Assert.False(await first.Table<Order>("orders").AnyAsync());
        });

    private static ObjectModel GraphModel() => new ObjectModel()
        .Entity<ObjectTests.Customer>("customers").Entity<ObjectTests.Order>("orders");

    [Fact]
    public Task Graph_endpoint_checks_auth_schema_aliases_fields_references_and_payload_size() =>
        WithServerAsync(async (first, _, address, key) =>
        {
            using var graph = first.Objects("shop", GraphModel());
            using var different = first.Objects("shop", new ObjectModel().Entity<GraphRecoveryTests.Account>("accounts"));
            using var read = different.BeginTransaction();
            await ExpectStatus(HttpStatusCode.BadRequest, () => read.AllAsync<GraphRecoveryTests.Account>());
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            const string path = "v1/objects/shop/commit";
            using var anonymous = await http.PostAsJsonAsync(path, new { });
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

            var schema = GraphModel().Fingerprint;
            static object Change(string type, long id, object fields) => new { key = new { type, id }, fields };
            var valid = Change("customers", 1, new { Name = "One", Active = true, Orders = Array.Empty<long>() });
            async Task Check(object bad, HttpStatusCode status = HttpStatusCode.BadRequest)
            {
                using var response = await http.PostAsJsonAsync(path, new
                {
                    schema, reads = Array.Empty<object>(), scanRevision = (Guid?)null,
                    puts = new[] { valid, bad }, deletes = Array.Empty<object>()
                }, new System.Text.Json.JsonSerializerOptions());
                Assert.Equal(status, response.StatusCode);
            }

            await Check(Change("System.Object", 2, new { }));
            await Check(Change("customers", 1L + int.MaxValue, new { Name = "", Active = true, Orders = new[] { 1 } }));
            await Check(Change("customers", 2, new { Name = "Two", Active = false, Orders = new int?[] { null } }));
            await Check(Change("customers", 2, new { Name = "Two", Active = false, Orders = new[] { 12 } }),
                HttpStatusCode.Conflict);
            await Check(Change("customers", 2, new { name = "bad casing", Active = true, Orders = new[] { 1 } }));
            await Check(Change("customers", 2, new { Name = "Two", Active = true, Orders = new[] { 1 }, Extra = 2 }));
            await Check(valid);
            await ExpectStatus(HttpStatusCode.RequestEntityTooLarge, () =>
                graph.SaveAsync(new ObjectTests.Customer { Id = 3, Name = new string('a', 1024 * 1024) }));

            using var verify = graph.BeginTransaction();
            Assert.Empty(await verify.AllAsync<ObjectTests.Customer>());
            Assert.Empty(await verify.AllAsync<ObjectTests.Order>());
        });
}
