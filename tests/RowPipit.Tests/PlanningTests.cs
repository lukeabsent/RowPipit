using System.Linq.Expressions;

namespace RowPipit.Tests;

public sealed class PlanningTests
{
    private sealed record Item(int Id, int Bucket, decimal Total)
    {
        public int Computed => Id + Bucket;
    }

    private static readonly Item[] Seed = [new(4, 1, 25), new(1, 2, 20), new(3, 1, 30), new(2, 1, 20)];

    private static Table<Item, int> CreateTable()
    {
        var table = new Table<Item, int>(row => row.Id, indexes =>
            indexes.Hash(row => row.Bucket).Ordered(row => row.Total));
        foreach (var row in Seed)
            table.Insert(row);
        return table;
    }

    [Fact]
    public void Bounded_primary_key_page_reads_only_the_requested_rows()
    {
        var query = CreateTable().Query().Where(x => x.Id > 1 && x.Id <= 4)
            .OrderByDescending(x => x.Id).Skip(1).Take(1).Select(x => x.Bucket);
        var page = query.ToArrayWithStats();

        Assert.False(page.Plan.UsesFallback);
        Assert.Equal("Id", page.Plan.Index);
        Assert.Equal(3, page.Candidates);
        Assert.Equal(1, page.Materialized);
        Assert.Equal([1], page.Rows);
    }

    [Fact]
    public void Reused_predicate_rebinds_captured_values_and_slot_order_survives_updates()
    {
        var table = CreateTable();
        var bucket = 2;
        var query = table.Query().Where(x => x.Bucket == bucket);
        Assert.Equal("Bucket", query.Explain().Index);
        Assert.Equal([1], query.Select(x => x.Id).ToArray());
        bucket = 1;
        table.Upsert(Seed[0]);
        Assert.Equal([4, 3, 2], query.Select(x => x.Id).ToArray());
        Assert.Equal(3, query.Count());
        Assert.Equal(2L, query.Skip(1).LongCount());
        Assert.False(query.Take(0).Any());
    }

    [Fact]
    public void Secondary_range_matches_snapshot_with_and_without_explicit_ordering()
    {
        var filtered = CreateTable().Query().Where(x => x.Total < 30m && x.Total >= 20m);
        Assert.Equal("Total", filtered.Explain().Index);
        Assert.Equal([4, 1, 2], filtered.Select(x => x.Id).ToArray());
        Assert.Equal([1, 2], filtered.OrderBy(x => x.Id).Take(2).Select(x => x.Id).ToArray());
        Assert.Equal([2, 1], filtered.OrderByDescending(x => x.Id).Skip(1).Select(x => x.Id).ToArray());
    }

    [Fact]
    public void String_hash_equality_uses_values_but_reference_equality_and_null_fall_back()
    {
        var table = new Table<Label, int>(row => row.Id, indexes => indexes.Hash(row => row.Text));
        var stored = new Label(1, "abc");
        table.Insert(stored);
        var copy = new string("abc".ToCharArray());
        var query = table.Query().Where(x => x.Text == copy);
        Assert.Equal("Text", query.Explain().Index);
        Assert.Equal(1, query.Count());
        Assert.True(table.Query().Where(x => x.Text == null).Explain().UsesFallback);

        var row = Expression.Parameter(typeof(Label));
        var body = Expression.ReferenceEqual(Expression.Property(row, nameof(Label.Text)), Expression.Constant(copy));
        var predicate = Expression.Lambda<Func<Label, bool>>(body, row);
        var referenceQuery = table.Query().Where(predicate);
        Assert.True(referenceQuery.Explain().UsesFallback);
        Assert.Equal(new[] { stored }.AsQueryable().Where(predicate).ToArray(), referenceQuery.ToArray());
    }

    private sealed record Label(int Id, string Text);

    [Fact]
    public void Unsupported_expressions_fall_back_as_a_whole()
    {
        var rows = CreateTable().Query();
        var ids = new List<int> { 2, 4 };
        Assert.True(rows.Take(1).Where(x => x.Id == 1).Explain().UsesFallback);
        Assert.True(rows.Where(x => x.Id == 2 && x.Id == 4).Explain().UsesFallback);
        Assert.True(rows.Where(x => x.Id > 3 && x.Id < 2).Explain().UsesFallback);
        Assert.True(rows.Where(x => ids.Contains(x.Id)).Explain().UsesFallback);
        Assert.True(rows.Where(x => (long)x.Id == 2L).Explain().UsesFallback);
        Assert.True(rows.OrderBy(x => x.Total).Explain().UsesFallback);
        Assert.True(rows.Select(x => x.Computed).Explain().UsesFallback);
        Assert.True(rows.Where((x, i) => x.Id == i).Explain().UsesFallback);
    }
}
