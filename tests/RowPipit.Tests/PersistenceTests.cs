using System.Text.Json.Serialization;

namespace RowPipit.Tests;

public sealed class PersistenceTests : IDisposable
{
    private sealed record Item(int Id, string Code, decimal Amount);
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("RowPipit-store-");
    private string PathName => Path.Combine(_dir.FullName, "store", "data.rp");
    public void Dispose() => _dir.Delete(recursive: true);

    private Table<Item, int> Open(int interval = 0) =>
        Table<Item, int>.Open(PathName, r => r.Id,
            i => i.Hash(r => r.Code, unique: true).Ordered(r => r.Amount), interval);

    [Fact]
    public void Disk_storage_is_opt_in_and_an_empty_file_is_not_a_fresh_table()
    {
        using var memory = new Table<Item, int>(i => i.Id);
        Assert.Null(memory.Recovery);
        Assert.Throws<InvalidOperationException>(memory.Checkpoint);
        Assert.Throws<ArgumentOutOfRangeException>(() => Open(-1));
        Assert.False(File.Exists(PathName));
        using (var fresh = Open()) Assert.Equal(new RecoveryInfo(0, 0, 0), fresh.Recovery);
        File.WriteAllBytes(PathName, []);
        Assert.Throws<InvalidDataException>(() => Open());
        Assert.Empty(File.ReadAllBytes(PathName));
    }

    [Fact]
    public void Constraints_and_noops_leave_the_log_unchanged()
    {
        using (var db = Open())
        {
            db.Insert(new(1, "A", 5));
            db.Insert(new(2, "B", 4));
        }
        byte[] before = File.ReadAllBytes(PathName);
        using (var db = Open())
        {
            Assert.ThrowsAny<InvalidOperationException>(() => db.Insert(new(1, "C", 3)));
            Assert.ThrowsAny<InvalidOperationException>(() => db.Upsert(new(1, "B", 3)));
            Assert.ThrowsAny<ArgumentException>(() => db.Insert(new(3, null!, 3)));
            Assert.False(db.Delete(8));
        }
        Assert.Equal(before, File.ReadAllBytes(PathName));
        using var recovered = Open();
        Assert.Equal(new RecoveryInfo(0, 2, 0), recovered.Recovery);
        Assert.Equal(1, recovered.Query().Single(i => i.Code == "A").Id);
    }

    [Fact]
    public void Checkpoint_reclaims_log_preserves_slot_reuse_and_can_be_repeated()
    {
        int[] scan;
        using (var db = Open())
        {
            for (int i = 0; i < 8; i++) db.Insert(new(i, $"r{i}", i));
            db.Delete(5);
            db.Delete(1);
            db.Delete(3);
            db.Checkpoint();
            db.Checkpoint();
            db.Upsert(new(12, "r3", 9));
            db.Insert(new(10, "r5", 8));
            scan = db.Query().Select(r => r.Id).ToArray();
        }

        long previous = new FileInfo(PathName).Length;
        using (var db = Open())
        {
            Assert.Equal(new RecoveryInfo(11, 2, 0), db.Recovery);
            Assert.Equal(scan, db.Query().Select(r => r.Id).ToArray());
            Assert.Equal([12, 10], db.Query().Where(r => r.Amount >= 8)
                .OrderByDescending(r => r.Id).Select(r => r.Id).ToArray());
            foreach (int id in scan) Assert.True(db.Delete(id));
            db.Checkpoint();
        }
        Assert.True(new FileInfo(PathName).Length < previous);
        using var empty = Open();
        Assert.Equal(new RecoveryInfo(20, 0, 0), empty.Recovery);
        Assert.Equal(0, empty.Count);
        empty.Insert(new(0, "r0", 0));
    }

    [Fact]
    public void Automatic_checkpoint_counts_committed_writes_across_reopens()
    {
        using (var db = Open(2))
        {
            db.Upsert(new(1, "one", 1));
            db.Upsert(new(1, "two", 2));
            Assert.False(db.Delete(2));
        }
        using (var db = Open(2))
        {
            Assert.Equal(new RecoveryInfo(0, 2, 0), db.Recovery);
            db.Insert(new(2, "one", 3));
        }
        using var recovered = Open(2);
        Assert.Equal(new RecoveryInfo(2, 1, 0), recovered.Recovery);
        Assert.Equal([1, 2], recovered.Query().OrderBy(x => x.Id).Select(x => x.Id).ToArray());
    }

    [Fact]
    public void A_second_opener_is_excluded_and_escaped_queries_observe_disposal()
    {
        var db = Open();
        using (db)
        {
            Assert.ThrowsAny<IOException>(() => Open());
        }
        using var reopened = Open();
        var optimized = reopened.Query().Where(x => x.Id == 1);
        var fallback = reopened.Query().Select(x => x.Code.ToLowerInvariant());
        var mixed = new Table<Item, int>(r => r.Id).Query().Concat(reopened.Query());
        reopened.Dispose();
        reopened.Dispose();
        Assert.Throws<ObjectDisposedException>(() => optimized.ToArray());
        Assert.Throws<ObjectDisposedException>(() => optimized.Explain());
        Assert.Throws<ObjectDisposedException>(() => fallback.ToArray());
        Assert.Throws<ObjectDisposedException>(() => mixed.ToArray());
        Assert.Throws<ObjectDisposedException>(() => reopened.Delete(1));
        Assert.Throws<ObjectDisposedException>(() => reopened.Upsert(new(1, "B", 1)));
        Assert.Throws<ObjectDisposedException>(reopened.Checkpoint);
    }

    [Fact]
    public void Incompatible_models_or_index_changes_cannot_reinterpret_a_table()
    {
        using (var db = Open()) db.Insert(new(1, "A", 4));
        byte[] original = File.ReadAllBytes(PathName);
        Assert.Throws<InvalidDataException>(() => Table<Item, int>.Open(PathName, x => x.Id));
        Assert.Throws<InvalidDataException>(() => Table<Item, string>.Open(PathName, x => x.Code));
        Assert.Throws<InvalidDataException>(() => Table<Item, int>.Open(PathName, x => x.Id,
            i => i.Hash(x => x.Code).Ordered(x => x.Amount)));
        Assert.Throws<InvalidDataException>(() => Table<Other, int>.Open(PathName, x => x.Id,
            i => i.Hash(x => x.Code, unique: true).Ordered(x => x.Amount)));
        Assert.Equal(original, File.ReadAllBytes(PathName));
        using var reordered = Table<Item, int>.Open(PathName, r => r.Id,
            i => i.Ordered(x => x.Amount).Hash(x => x.Code, unique: true));
        Assert.Equal("A", reordered.Query().Single().Code);
    }

    private sealed record Untyped(int Id, object Payload);

    [Fact]
    public void Untyped_json_values_cannot_silently_change_their_clr_type()
    {
        Assert.Throws<NotSupportedException>(() => Table<Untyped, int>.Open(PathName, x => x.Id));
        Assert.False(File.Exists(PathName));
    }

    [Fact]
    public void A_symbolic_link_cannot_fork_a_table_during_checkpoint()
    {
        using (var db = Open()) db.Insert(new(1, "A", 5));
        var link = Path.Combine(_dir.FullName, "alias.rp");
        try { File.CreateSymbolicLink(link, PathName); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
        catch (IOException ex) when (OperatingSystem.IsWindows() && ex.HResult == unchecked((int)0x80070522)) { return; }
        Assert.ThrowsAny<IOException>(() => Table<Item, int>.Open(link, x => x.Id,
            i => i.Hash(x => x.Code, unique: true).Ordered(x => x.Amount)));
        using var intact = Open();
        Assert.Equal(1, intact.Count);
    }

    private sealed record Other(int Id, string Code, decimal Amount);
    private sealed record Ignored(int Id, [property: JsonIgnore] int Bucket = 0);

    [Fact]
    public void Lossy_ignored_index_values_fail_before_the_write()
    {
        using (var db = Table<Ignored, int>.Open(PathName, x => x.Id, i => i.Hash(x => x.Bucket)))
        {
            Assert.Throws<InvalidOperationException>(() => db.Insert(new(8, 5)));
            Assert.Equal(0, db.Count);
            db.Insert(new(8));
        }
        using var reopened = Table<Ignored, int>.Open(PathName, x => x.Id, i => i.Hash(x => x.Bucket));
        Assert.Equal(new RecoveryInfo(0, 1, 0), reopened.Recovery);
    }

    private sealed record Quote(string Code, Guid Reference, DateTimeOffset Stamp, DateOnly Day,
        TimeOnly Time, decimal Amount, long Version, string Note);

    [Fact]
    public void Scalar_keys_large_payload_and_unicode_survive_snapshot_and_wal()
    {
        Table<Quote, string> Quotes() => Table<Quote, string>.Open(PathName, x => x.Code,
            i => i.Hash(x => x.Reference, unique: true).Ordered(x => x.Day).Ordered(x => x.Time)
                .Ordered(x => x.Amount).Ordered(x => x.Stamp).Hash(x => x.Version));
        var value = new Quote("Łódź\n☀️", Guid.NewGuid(), DateTimeOffset.Now, new(2026, 2, 3),
            new(14, 32, 10), decimal.MaxValue, long.MaxValue, new string('ø', 32_000));
        var second = value with { Code = "łódź\n☀️", Reference = Guid.NewGuid(), Note = "a\0b" };
        using (var db = Quotes())
        {
            db.Insert(value);
            db.Checkpoint();
            db.Insert(second);
        }
        using var recovered = Quotes();
        Assert.True(recovered.TryGet(value.Code, out var first));
        Assert.Equal(value, first);
        Assert.Equal(second, recovered.Query().Where(q => q.Reference == second.Reference).Single());
    }

    [Fact]
    public async Task Concurrent_writes_reads_and_checkpoints_recover_the_same_indexed_rows()
    {
        using (var db = Open(23))
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
            {
                for (int i = 0; i < 30; i++)
                {
                    int id = worker * 100 + i;
                    db.Insert(new(id, id.ToString(), -1));
                    db.Upsert(new(id, $"k{id}", i));
                    if (i % 3 == 0) db.Delete(id);
                    if (i % 17 == 0) db.Checkpoint();
                    Assert.All(db.Query().Where(r => r.Amount >= 0).ToArray(), r => Assert.True(r.Amount >= 0));
                }
            })));
        }
        using var restored = Open();
        Assert.Equal(80, restored.Count);
        Assert.Equal(280, restored.Recovery!.CheckpointSequence + restored.Recovery.ReplayedWrites);
        foreach (var row in restored.Query())
        {
            Assert.Equal(row.Id % 100, row.Amount);
            Assert.NotEqual(0, row.Id % 100 % 3);
            var code = $"k{row.Id}";
            Assert.Equal(row, Assert.Single(restored.Query().Where(r => r.Code == code).ToArray()));
        }
    }

    [Fact]
    public void Randomized_restart_history_matches_a_reference_map()
    {
        var random = new Random(52879);
        var expected = new Dictionary<int, Item>();
        for (int run = 0; run < 12; run++)
        {
            using var db = Open(53);
            Assert.Equal(expected.Values.OrderBy(x => x.Id), db.Query().OrderBy(x => x.Id).ToArray());
            for (int i = 0; i < 45; i++)
            {
                int id = random.Next(1, 75);
                if (random.Next(3) == 0)
                    Assert.Equal(expected.Remove(id), db.Delete(id));
                else
                    db.Upsert(expected[id] = new(id, $"{run}/{i}", random.Next(100)));
                if (random.Next(40) == 0) db.Checkpoint();
            }
            var page = db.Query().Where(r => r.Amount >= 25).OrderByDescending(r => r.Id).Skip(2).Take(7);
            Assert.Equal(expected.Values.Where(r => r.Amount >= 25).OrderByDescending(r => r.Id).Skip(2).Take(7),
                page.ToArray());
        }
        using var restored = Open();
        Assert.Equal(expected.Values.OrderBy(x => x.Id), restored.Query().OrderBy(x => x.Id).ToArray());
    }
}
