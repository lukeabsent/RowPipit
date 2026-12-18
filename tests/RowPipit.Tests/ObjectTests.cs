using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using RowPipit.Client;
using RowPipit.Objects;
using RowPipit.Objects.Client;
using RowPipit.Server;

namespace RowPipit.Tests;

public sealed class ObjectTests
{
    public sealed class Customer
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public bool Active { get; set; }
        public List<Order> Orders { get; set; } = [];
    }

    public sealed class Order
    {
        public long Id { get; set; }
        public decimal Total { get; set; }
        public Guid Receipt { get; set; }
        public Customer? Customer { get; set; }
    }

    public enum Backend { Memory, File, Remote }
    public static TheoryData<Backend> Backends => new() { Backend.Memory, Backend.File, Backend.Remote };

    private static ObjectModel Model() => new ObjectModel().Entity<Customer>("customers").Entity<Order>("orders");

    private static async Task Run(Backend backend, Func<ObjectDatabase, ObjectDatabase, Task> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var directory = Directory.CreateTempSubdirectory("RowPipit-objects-");
        try
        {
            if (backend != Backend.Remote)
            {
                using var db = backend == Backend.Memory ? ObjectDatabase.InMemory(Model())
                    : ObjectDatabase.Open(Path.Combine(directory.FullName, "shop.rp"), Model());
                await test(db, db).WaitAsync(timeout.Token);
                return;
            }

            var key = Guid.NewGuid().ToString("N");
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            using var server = new RowPipitServer(directory.FullName);
            server.Objects("shop", Model());
            await using var app = builder.Build();
            app.MapRowPipit(server, key);
            await app.StartAsync(timeout.Token);
            try
            {
                var address = app.Urls.Single();
                using var a = await RowPipitClient.ConnectAsync(address, key, timeout.Token);
                using var b = await RowPipitClient.ConnectAsync(address, key, timeout.Token);
                using var first = a.Objects("shop", Model());
                using var second = b.Objects("shop", Model());
                await test(first, second).WaitAsync(timeout.Token);
            }
            finally
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await app.StopAsync(shutdown.Token);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task Seed(ObjectDatabase db, params object[] roots)
    {
        using var tx = db.BeginTransaction();
        tx.Save(roots);
        await tx.CommitAsync();
    }

    [Theory, MemberData(nameof(Backends))]
    public Task Generated_ids_and_shared_cycles_round_trip_from_either_end(Backend backend) =>
        Run(backend, async (writer, reader) =>
        {
            var owner = new Customer { Name = "Łucja", Active = true };
            var receipt = Guid.NewGuid();
            var sale = new Order { Total = 23.45m, Customer = owner, Receipt = receipt };
            var refund = new Order { Total = -2.50m, Customer = owner };
            owner.Orders = [sale, refund, sale];
            await Seed(writer, owner);
            Assert.True(owner.Id > 0 && sale.Id > 0 && refund.Id > 0);
            Assert.NotEqual(sale.Id, refund.Id);
            owner.Orders.Clear();
            if (backend != Backend.Memory) await writer.CheckpointAsync();

            using var tx = reader.BeginTransaction();
            var loaded = await tx.GetAsync<Order>(sale.Id);
            Assert.NotNull(loaded);
            Assert.Equal(receipt, loaded.Receipt);
            Assert.Equal(23.45m, loaded.Total);
            var customer = loaded.Customer;
            Assert.NotNull(customer);
            Assert.NotSame(owner, customer);
            Assert.Equal("Łucja", customer.Name);
            Assert.True(customer.Active);
            Assert.Same(customer, await tx.GetAsync<Customer>(owner.Id));
            Assert.Same(customer, Assert.Single(await tx.AllAsync<Customer>()));
            Assert.Collection(customer.Orders,
                first => Assert.Same(loaded, first),
                second => { Assert.Equal(refund.Id, second.Id); Assert.Same(customer, second.Customer); },
                third => Assert.Same(loaded, third));
            var all = await tx.AllAsync<Order>();
            Assert.Equal(new[] { sale.Id, refund.Id }.Order(), all.Select(x => x.Id).Order());
            Assert.Same(loaded, Assert.Single(all, x => x.Id == sale.Id));
            Assert.Same(customer.Orders[1], Assert.Single(all, x => x.Id == refund.Id));
        });

    [Theory, MemberData(nameof(Backends))]
    public Task Pending_changes_are_private_and_only_explicitly_saved_changes_commit(Backend backend) =>
        Run(backend, async (writer, reader) =>
        {
            await Seed(writer, new Customer { Id = 1, Name = "Original" });
            using (var pending = writer.BeginTransaction())
            {
                var edit = Assert.Single(await pending.AllAsync<Customer>());
                edit.Name = "Pending";
                pending.Save(edit, new Order { Id = 1 });
                using var observer = reader.BeginTransaction();
                Assert.Equal("Original", Assert.Single(await observer.AllAsync<Customer>()).Name);
                Assert.Empty(await observer.AllAsync<Order>());
                pending.Rollback();
            }
            using (var abandoned = writer.BeginTransaction())
                abandoned.Delete(Assert.Single(await abandoned.AllAsync<Customer>()));
            using (var cancelled = writer.BeginTransaction())
            {
                cancelled.Save(new Order { Id = 2 });
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    cancelled.CommitAsync(new CancellationToken(canceled: true)));
            }
            using (var tx = writer.BeginTransaction())
            {
                Assert.Single(await tx.AllAsync<Customer>()).Name = "Unsaved";
                tx.Save(new Order { Id = 3 });
                await tx.CommitAsync();
            }
            using var check = reader.BeginTransaction();
            Assert.Equal("Original", Assert.Single(await check.AllAsync<Customer>()).Name);
            Assert.Equal(3L, Assert.Single(await check.AllAsync<Order>()).Id);
        });

    [Theory, MemberData(nameof(Backends))]
    public Task Replacing_a_child_updates_the_cycle_and_deletes_the_old_record_together(Backend backend) =>
        Run(backend, async (writer, reader) =>
        {
            var owner = new Customer { Id = 1 };
            owner.Orders.Add(new Order { Id = 1, Customer = owner });
            await Seed(writer, owner);
            using var tx = writer.BeginTransaction();
            var edit = Assert.Single(await tx.AllAsync<Customer>());
            var old = Assert.Single(edit.Orders);
            edit.Name = "Updated";
            edit.Orders = [new Order { Id = 5_000_000_000L, Customer = edit }];
            tx.Delete(old);
            tx.Save(edit);
            await tx.CommitAsync();

            using var check = reader.BeginTransaction();
            var customer = Assert.Single(await check.AllAsync<Customer>());
            Assert.Equal("Updated", customer.Name);
            Assert.Null(await check.GetAsync<Order>(1));
            var replacement = Assert.Single(await check.AllAsync<Order>());
            Assert.Equal(5_000_000_000L, replacement.Id);
            Assert.Same(replacement, Assert.Single(customer.Orders));
            Assert.Same(customer, replacement.Customer);
        });

    [Theory, MemberData(nameof(Backends))]
    public Task Deleting_a_referenced_object_requires_removing_the_link_in_the_same_commit(Backend backend) =>
        Run(backend, async (first, second) =>
        {
            await Seed(first, new Order { Id = 1, Customer = new Customer { Id = 2 } });
            using (var invalid = second.BeginTransaction())
            {
                var owner = await invalid.GetAsync<Customer>(2);
                Assert.NotNull(owner);
                invalid.Save(new Order { Id = 3 });
                invalid.Delete(owner);
                await Assert.ThrowsAsync<ObjectConflictException>(() => invalid.CommitAsync());
            }
            using (var fix = first.BeginTransaction())
            {
                var order = Assert.Single(await fix.AllAsync<Order>());
                var owner = order.Customer;
                Assert.NotNull(owner);
                Assert.Equal(2, owner.Id);
                order.Customer = null;
                fix.Save(order);
                fix.Delete(owner);
                await fix.CommitAsync();
            }
            using var check = second.BeginTransaction();
            Assert.Empty(await check.AllAsync<Customer>());
            Assert.Null(Assert.Single(await check.AllAsync<Order>()).Customer);
        });

    // Release both transactions after staging, including when local commits complete synchronously.
    private static async Task<bool[]> Race(Func<Task> first, Func<Task> second)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> TryCommit(Func<Task> commit)
        {
            await start.Task;
            try { await commit(); return true; }
            catch (ObjectConflictException) { return false; }
        }

        var commits = Task.WhenAll(TryCommit(first), TryCommit(second));
        start.SetResult();
        return await commits;
    }

    [Theory, MemberData(nameof(Backends))]
    public Task Concurrent_inserts_of_the_same_key_publish_only_the_winning_graph(Backend backend) =>
        Run(backend, async (first, second) =>
        {
            using var a = first.BeginTransaction();
            using var b = second.BeginTransaction();
            a.Save(new Customer { Id = 1, Name = "Ada", Orders = [new Order { Id = 10 }] });
            b.Save(new Customer { Id = 1, Name = "Bea", Orders = [new Order { Id = 20 }] });
            var won = await Race(() => a.CommitAsync(), () => b.CommitAsync());
            Assert.NotEqual(won[0], won[1]);

            using var check = first.BeginTransaction();
            var customer = Assert.Single(await check.AllAsync<Customer>());
            Assert.Equal(won[0] ? "Ada" : "Bea", customer.Name);
            var order = Assert.Single(await check.AllAsync<Order>());
            Assert.Equal(won[0] ? 10L : 20L, order.Id);
            Assert.Same(order, Assert.Single(customer.Orders));
        });

    [Theory, MemberData(nameof(Backends))]
    public Task Concurrent_writers_of_disjoint_objects_both_commit(Backend backend) =>
        Run(backend, async (first, second) =>
        {
            await Seed(first, new Customer { Id = 1 }, new Customer { Id = 2 });
            using var a = first.BeginTransaction();
            using var b = second.BeginTransaction();
            var left = await a.GetAsync<Customer>(1);
            var right = await b.GetAsync<Customer>(2);
            Assert.NotNull(left);
            Assert.NotNull(right);
            left.Name = "A";
            right.Name = "B";
            a.Save(left);
            b.Save(right);
            var won = await Race(() => a.CommitAsync(), () => b.CommitAsync());
            Assert.All(won, success => Assert.True(success));

            using var check = second.BeginTransaction();
            Assert.Equal("A", (await check.GetAsync<Customer>(1))?.Name);
            Assert.Equal("B", (await check.GetAsync<Customer>(2))?.Name);
        });

    [Theory, MemberData(nameof(Backends))]
    public Task Saving_a_stale_graph_cannot_overwrite_an_independent_edit_to_a_reference(Backend backend) =>
        Run(backend, async (first, second) =>
        {
            await Seed(first, new Order { Id = 1, Total = 5m, Customer = new Customer { Id = 2 } });
            using var stale = first.BeginTransaction();
            var order = await stale.GetAsync<Order>(1);
            Assert.NotNull(order);
            using var fresh = second.BeginTransaction();
            var owner = await fresh.GetAsync<Customer>(2);
            Assert.NotNull(owner);
            owner.Name = "Current";
            fresh.Save(owner);
            order.Total = 7m;
            stale.Save(order);
            await fresh.CommitAsync();
            await Assert.ThrowsAsync<ObjectConflictException>(() => stale.CommitAsync());

            using var check = first.BeginTransaction();
            var stored = Assert.Single(await check.AllAsync<Order>());
            Assert.Equal(5m, stored.Total);
            Assert.Equal("Current", stored.Customer?.Name);
        });

    [Theory, MemberData(nameof(Backends))]
    public Task Read_validation_prevents_write_skew_and_aborts_unrelated_inserts(Backend backend) =>
        Run(backend, async (first, second) =>
        {
            await Seed(first, new Customer { Id = 1, Active = true }, new Customer { Id = 2, Active = true });
            using var a = first.BeginTransaction();
            using var b = second.BeginTransaction();
            // Each transaction would disable its own account only while the other is active.
            Assert.True((await a.GetAsync<Customer>(2))?.Active);
            Assert.True((await b.GetAsync<Customer>(1))?.Active);
            var left = await a.GetAsync<Customer>(1);
            var right = await b.GetAsync<Customer>(2);
            Assert.NotNull(left);
            Assert.NotNull(right);
            left.Active = right.Active = false;
            a.Save(left);
            b.Save(right, new Order { Id = 3 });
            await a.CommitAsync();
            await Assert.ThrowsAsync<ObjectConflictException>(() => b.CommitAsync());

            using var check = first.BeginTransaction();
            Assert.False((await check.GetAsync<Customer>(1))?.Active);
            Assert.True((await check.GetAsync<Customer>(2))?.Active);
            Assert.Empty(await check.AllAsync<Order>());
        });

    [Theory, MemberData(nameof(Backends))]
    public Task Scan_and_absent_key_reads_detect_insertions(Backend backend) =>
        Run(backend, async (first, second) =>
        {
            using var scan = first.BeginTransaction();
            using var absent = first.BeginTransaction();
            Assert.Empty(await scan.AllAsync<Customer>());
            Assert.Null(await absent.GetAsync<Customer>(7));
            await second.SaveAsync(new Customer { Id = 7 });
            scan.Save(new Order { Id = 1 });
            absent.Save(new Order { Id = 2 });
            await Assert.ThrowsAsync<ObjectConflictException>(() => scan.CommitAsync());
            await Assert.ThrowsAsync<ObjectConflictException>(() => absent.CommitAsync());
            using var verify = second.BeginTransaction();
            Assert.Empty(await verify.AllAsync<Order>());
        });

    [Theory, MemberData(nameof(Backends))]
    public Task Delete_reinsert_does_not_revive_prior_versions(Backend backend) =>
        Run(backend, async (first, second) =>
        {
            await first.SaveAsync(new Customer { Id = 7 });
            using var stale = first.BeginTransaction();
            var old = await stale.GetAsync<Customer>(7);
            Assert.NotNull(old);
            using (var remove = second.BeginTransaction())
            {
                var current = await remove.GetAsync<Customer>(7);
                Assert.NotNull(current);
                remove.Delete(current);
                await remove.CommitAsync();
            }
            await second.SaveAsync(new Customer { Id = 7 });
            stale.Delete(old);
            await Assert.ThrowsAsync<ObjectConflictException>(() => stale.CommitAsync());
        });

    [Theory, MemberData(nameof(Backends))]
    public Task Staged_changes_have_identity_and_detached_aliases_cannot_delete_records(Backend backend) =>
        Run(backend, async (first, second) =>
        {
            await first.SaveAsync(new Customer { Id = 1, Name = "Real" });
            using var tx = second.BeginTransaction();
            var alias = new Customer { Id = 1 };
            var order = new Order { Id = 2, Customer = alias };
            tx.Save(order);
            Assert.Same(alias, await tx.GetAsync<Customer>(1));
            order.Customer = null;
            var real = await tx.GetAsync<Customer>(1);
            Assert.NotNull(real);
            Assert.NotSame(alias, real);
            Assert.Throws<InvalidOperationException>(() => tx.Delete(alias));
            Assert.Same(order, Assert.Single(await tx.AllAsync<Order>()));
            tx.Delete(real);
            Assert.Null(await tx.GetAsync<Customer>(1));
            tx.Rollback();
            await Assert.ThrowsAsync<InvalidOperationException>(() => tx.CommitAsync());
            using var verify = first.BeginTransaction();
            Assert.Equal("Real", (await verify.GetAsync<Customer>(1))?.Name);
            Assert.Null(await verify.GetAsync<Order>(2));
        });

    [Theory, MemberData(nameof(Backends))]
    public Task Identity_collisions_and_key_changes_abort_all_roots(Backend backend) =>
        Run(backend, async (first, second) =>
        {
            await first.SaveAsync(new Customer { Id = 1 });
            await Assert.ThrowsAsync<ObjectConflictException>(() => first.SaveAsync(
                new Order { Id = 1 }, new Order { Id = 1, Total = 1m }));
            using var tx = first.BeginTransaction();
            var owner = await tx.GetAsync<Customer>(1);
            Assert.NotNull(owner);
            owner.Id = 2;
            tx.Save(owner, new Order { Id = 7 });
            await Assert.ThrowsAsync<InvalidOperationException>(() => tx.CommitAsync());
            using var read = second.BeginTransaction();
            Assert.Equal(1, Assert.Single(await read.AllAsync<Customer>()).Id);
            Assert.Empty(await read.AllAsync<Order>());
        });

    [Theory, MemberData(nameof(Backends))]
    public Task Removing_a_whole_cycle_and_adding_an_unrelated_node_is_atomic(Backend backend) =>
        Run(backend, async (first, second) =>
        {
            var customer = new Customer { Id = 1 };
            customer.Orders.Add(new Order { Id = 1, Customer = customer });
            await first.SaveAsync(customer);
            using var tx = first.BeginTransaction();
            var edit = await tx.GetAsync<Customer>(1);
            Assert.NotNull(edit);
            tx.Delete(edit);
            tx.Delete(edit.Orders[0]);
            tx.Save(new Order { Id = 3 });
            await tx.CommitAsync();
            using var verify = second.BeginTransaction();
            Assert.Empty(await verify.AllAsync<Customer>());
            Assert.Equal(3L, Assert.Single(await verify.AllAsync<Order>()).Id);
        });

    [Theory, MemberData(nameof(Backends))]
    public Task Readers_only_see_complete_transfers(Backend backend) =>
        Run(backend, async (first, second) =>
        {
            await first.SaveAsync(new Order { Id = 1, Total = 100m }, new Order { Id = 2 });
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task Move()
            {
                await start.Task;
                for (int n = 1; n <= 30; n++)
                {
                    using var tx = first.BeginTransaction();
                    var pair = await tx.AllAsync<Order>();
                    pair[0].Total -= 1m;
                    pair[1].Total += 1m;
                    tx.Save(pair[0], pair[1]);
                    await tx.CommitAsync();
                    await Task.Yield();
                }
            }
            async Task Read()
            {
                await start.Task;
                for (int n = 0; n < 30; n++)
                {
                    using var tx = second.BeginTransaction();
                    var pair = await tx.AllAsync<Order>();
                    Assert.Equal(2, pair.Count);
                    Assert.Equal(100m, pair[0].Total + pair[1].Total);
                    await Task.Yield();
                }
            }
            var work = Task.WhenAll(Move(), Read(), Read(), Read());
            start.SetResult();
            await work;
            using var verify = second.BeginTransaction();
            var final = await verify.AllAsync<Order>();
            Assert.Equal(70m, final[0].Total);
            Assert.Equal(30m, final[1].Total);
        });

    public sealed class InvalidSetter
    {
        public int Id { get => 0; set { } }
    }

    [Fact]
    public async Task Schema_errors_and_non_retaining_key_setters_fail_before_persistence()
    {
        Assert.Throws<ArgumentException>(() =>
            ObjectDatabase.InMemory(new ObjectModel().Entity<Order>("orders")));
        Assert.Throws<ArgumentException>(() =>
            new ObjectModel().Entity<Customer>("customers").Entity<Order>("Customers"));
        var model = new ObjectModel().Entity<InvalidSetter>("broken");
        using var db = ObjectDatabase.InMemory(model);
        Assert.Throws<InvalidOperationException>(() => model.Entity<Order>("orders"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveAsync(new InvalidSetter()));
        using var check = db.BeginTransaction();
        Assert.Empty(await check.AllAsync<InvalidSetter>());
    }
}
