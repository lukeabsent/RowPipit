using System.Globalization;

namespace RowPipit.Tests;

public sealed class QueryParityTests
{
    private sealed record Customer(int Id, int Age, string Name);

    private static Table<Customer, int> People()
    {
        var table = new Table<Customer, int>(p => p.Id, i => i.Hash(x => x.Age).Hash(x => x.Name, unique: true));
        table.Insert(new(1, 18, "Ada"));
        table.Insert(new(2, 42, "Grace"));
        return table;
    }

    [Fact]
    public void Membership_uses_the_current_set_even_after_repeated_execution()
    {
        var rows = People().Query();
        int[] ages = [18];
        var query = rows.Where(p => ages.Contains(p.Age));
        Assert.Equal(18, Assert.Single(query).Age);
        ages = [42];
        Assert.Equal(42, Assert.Single(query).Age);
        ages = [];
        Assert.Empty(query);
        Assert.Empty(query.ToArrayWithStats().Rows);
        Assert.Equal(0, query.Count());
    }

    [Fact]
    public void A_predicate_after_a_page_cannot_be_pushed_before_it()
    {
        var rows = People().Query();
        Assert.Equal(0, rows.OrderBy(x => x.Id).Take(1).Where(x => x.Id == 2).Count());
        Assert.Empty(rows.Where(x => x.Id == 1 && x.Id == 2));
        Assert.Equal(42, rows.Single(p => p.Age > 18).Age);
        Assert.Equal(30.0, rows.Average(x => x.Age));
    }

    [Fact]
    public void Each_root_uses_its_own_snapshot()
    {
        var a = People().Query();
        var other = new Table<Customer, int>(x => x.Id);
        other.Insert(new(3, 55, "Ken"));
        var b = other.Query();
        var page = a.Concat(b).Select(x => x.Id).ToArrayWithStats();
        Assert.Equal([1, 2, 3], page.Rows);
        Assert.True(page.Plan.UsesFallback);
        Assert.Equal(3, page.Materialized);
        Assert.Equal([1, 2, 1, 2], a.Concat(a).Select(x => x.Id).ToArray());
        Assert.Equal(2, a.Concat(a).ToArrayWithStats().Candidates);
    }

    [Fact]
    public void Key_replacement_and_delete_update_all_indexes()
    {
        var table = People();
        var query = table.Query().Where(x => x.Age == 18);
        Assert.True(table.TryGet(1, out var ada));
        table.Upsert(ada with { Age = 42 });
        Assert.Empty(query);
        Assert.Equal(2, table.Query().Where(x => x.Age == 42).Count());
        Assert.ThrowsAny<InvalidOperationException>(() => table.Insert(new(3, 24, "Ada")));
        Assert.Equal(2, table.Count);
        Assert.False(table.TryGet(3, out _));
        Assert.True(table.Delete(1));
        Assert.False(table.Delete(1));
        Assert.Single(table.Query());
        table.Insert(new(4, 18, "Ada"));
        Assert.Equal(4, Assert.Single(query).Id);
    }

    [Fact]
    public void Invalid_schema_and_null_values_fail_before_mutation()
    {
        Assert.Throws<ArgumentException>(() => new Table<Customer, int>(x => x.Id + 1));
        Assert.Throws<ArgumentException>(() => new Table<Customer, int>(x => x.Id, i => i.Hash(x => x.Id)));
        var table = People();
        Assert.ThrowsAny<ArgumentException>(() => table.Insert(new(3, 25, null!)));
        Assert.Equal(2, table.Count);
        Assert.Throws<ArgumentException>(() => Array.Empty<Customer>().AsQueryable().Explain());
    }

    [Fact]
    public void String_primary_keys_preserve_ordinal_identity()
    {
        var table = new Table<Customer, string>(x => x.Name);
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            table.Insert(new(1, 18, "a"));
            table.Insert(new(2, 19, "a\0"));
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pl-PL");
            Assert.Equal(1, table.Query().Where(x => x.Name == "a").ToArrayWithStats().Rows.Single().Id);
            Assert.True(table.Delete("a"));
            Assert.True(table.TryGet("a\0", out var value));
            Assert.Equal(2, value.Id);
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public void Ordered_pages_agree_with_LINQ_for_random_data_and_bounds()
    {
        var rng = new Random(710);
        var seed = Enumerable.Range(1, 127).OrderBy(_ => rng.Next())
            .Select(i => new Customer(i, i % 17, $"C{i}")).ToArray();
        var table = new Table<Customer, int>(x => x.Id, i => i.Ordered(x => x.Age));
        foreach (var row in seed) table.Insert(row);

        for (var iteration = 0; iteration < 100; iteration++)
        {
            var low = rng.Next(-20, 140);
            var high = low + rng.Next(1, 120);
            var skip = rng.Next(0, 15);
            var take = rng.Next(0, 30);
            var expected = seed.Where(x => x.Id >= low && x.Id < high).OrderByDescending(x => x.Id)
                .Skip(skip).Take(take).Select(x => x.Name).ToArray();
            var query = table.Query().Where(x => x.Id >= low && x.Id < high).OrderByDescending(x => x.Id)
                .Skip(skip).Take(take);
            var actual = query.Select(x => x.Name).ToArrayWithStats();
            Assert.Equal(expected, actual.Rows);
            Assert.Equal(expected.Length, actual.Materialized);
            Assert.Equal(expected.Length, query.Count());
            Assert.Equal(expected.Length > 0, query.Any());
            var age = iteration % 17;
            Assert.Equal(seed.Where(x => x.Age == age).Select(x => x.Id).ToArray(),
                table.Query().Where(x => x.Age == age).Select(x => x.Id).ToArray());
        }
    }

    [Fact]
    public async Task Replacements_cannot_invalidate_handles_in_a_live_page()
    {
        var table = People();
        var query = table.Query().OrderBy(x => x.Id).Take(2);
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 500; i++) table.Upsert(new(1, i, "Ada"));
        });
        var reader = Task.Run(() =>
        {
            for (var i = 0; i < 500; i++)
                Assert.Equal([1, 2], query.Select(x => x.Id).ToArray());
        });
        await Task.WhenAll(writer, reader);
    }
}
