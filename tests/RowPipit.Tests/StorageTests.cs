using RowPipit.Engine.Abstractions;
using RowPipit.Engine.Storage;

namespace RowPipit.Tests;

public sealed class StorageTests
{
    private sealed record Trade(int Id, string Symbol, int Price, string Group = "default");

    private static InMemoryEngineCollection<Trade> Create() => new(new EngineCollectionSchema(
        "trades", typeof(Trade), nameof(Trade.Id),
        [
            new EngineIndexDescriptor("group", EngineIndexKind.Hash, [nameof(Trade.Group)]),
            new EngineIndexDescriptor("symbol", EngineIndexKind.Hash, [nameof(Trade.Symbol)], IsUnique: true),
            new EngineIndexDescriptor("price", EngineIndexKind.Ordered, [nameof(Trade.Price)], IsUnique: true, SupportsRange: true)
        ]));

    [Theory]
    [InlineData(1, "X", 30, false)]
    [InlineData(3, "A", 30, false)]
    [InlineData(3, "X", 10, false)]
    [InlineData(3, "A", 30, true)]
    [InlineData(3, "X", 10, true)]
    [InlineData(2, "A", 30, true)]
    [InlineData(2, "X", 10, true)]
    public async Task RejectedWritesLeaveAllIndexesAndHandlesIntact(int id, string symbol, int price, bool upsert)
    {
        var collection = Create();
        var a = new Trade(1, "A", 10);
        var b = new Trade(2, "B", 20);
        await collection.InsertRangeAsync([a, b]);
        var before = collection.SnapshotHandles().ToArray();
        var candidate = new Trade(id, symbol, price, "other");

        await Assert.ThrowsAsync<EngineMutationConflictException>(() =>
            (upsert ? collection.UpsertAsync(candidate) : collection.InsertAsync(candidate)).AsTask());

        Assert.Equal(before, collection.SnapshotHandles().ToArray());
        Assert.Equal([a, b], collection.AsQueryable().OrderBy(x => x.Id).ToArray());
        Assert.True(collection.TryGet(2, out var saved));
        Assert.Equal(b, saved);
        Assert.False(collection.TryGet(3, out _));
        Assert.Equal([a, b], collection.ScanRange("price").ToArray());
        Assert.Equal(a, Assert.Single(collection.Seek("symbol", "A")));
        Assert.Equal(b, Assert.Single(collection.Seek("symbol", "B")));
        Assert.Empty(collection.Seek("symbol", "X"));
        Assert.Empty(collection.Seek("group", "other"));
        Assert.All(collection.GetStatistics().Indexes, stats => Assert.Equal(2, stats.EntryCount));
    }

    [Fact]
    public async Task UpsertCanKeepItsOwnUniqueKeysAndReleaseThemForReuse()
    {
        var collection = Create();
        var a = new Trade(1, "A", 10);
        await collection.InsertAsync(a);
        await collection.UpsertAsync(a with { Group = "new" });
        Assert.Empty(collection.Seek("group", "default"));
        await collection.UpsertAsync(new Trade(1, "B", 20));
        await collection.InsertAsync(a with { Id = 2 });

        var group = collection.GetStatistics().FindIndex("group")!;
        Assert.Equal(2, group.EntryCount);
        Assert.Equal(1, group.DistinctKeyCount);
        Assert.True(collection.TryGetHandle(1, out var old));
        Assert.True(await collection.DeleteAsync(1));
        Assert.False(await collection.DeleteAsync(1));
        Assert.Equal(1, collection.GetStatistics().FindIndex("group")!.EntryCount);
        await collection.InsertAsync(new Trade(3, "B", 20));
        Assert.Throws<InvalidOperationException>(() => collection.Materialize(old));
        Assert.Equal([2, 3], collection.ScanRange("price").Select(x => x.Id).ToArray());
    }

    [Fact]
    public async Task OrderedWindowUsesBoundsAndReturnsTotalBeforePaging()
    {
        var collection = Create();
        await collection.InsertRangeAsync([new(1, "A", 30), new(2, "B", 10), new(3, "C", 20)]);
        var page = collection.ScanRangeWindowHandles("price", 10, false, 30, true, 1, 1, descending: true);
        Assert.Equal(2, page.TotalCount);
        Assert.Equal(3, Assert.Single(collection.FromHandles(page.Handles)).Id);
        Assert.True(collection.TryAggregateRangeOnIndex("price", 10, false, 30, true,
            QueryTerminalOperationKind.Sum, typeof(int), null, out var result));
        Assert.Equal(50, Assert.IsType<int>(result.Value));
    }
}
