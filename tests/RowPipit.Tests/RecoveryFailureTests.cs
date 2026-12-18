using System.Reflection;
using RowPipit.Engine.Abstractions;
using RowPipit.Engine.Storage;

namespace RowPipit.Tests;

public sealed class RecoveryFailureTests : IDisposable
{
    private sealed record Item(int Id, string Code);
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("RowPipit-fault-");
    private string PathName => Path.Combine(_dir.FullName, "records.rp");
    public void Dispose() => _dir.Delete(recursive: true);

    private Table<Item, int> Open() =>
        Table<Item, int>.Open(PathName, x => x.Id, i => i.Hash(x => x.Code, unique: true));

    [Fact]
    public void Every_torn_tail_is_repaired_before_the_next_append()
    {
        using (var db = Open())
        {
            db.Insert(new(1, "old"));
            db.Checkpoint();
            db.Upsert(new(1, "saved"));
        }
        var before = File.ReadAllBytes(PathName);
        using (var db = Open()) db.Insert(new(2, "incomplete"));
        var full = File.ReadAllBytes(PathName);

        for (int end = before.Length + 1; end < full.Length; end++)
        {
            File.WriteAllBytes(PathName, full.AsSpan(0, end));
            using (var repaired = Open())
            {
                Assert.Equal(new RecoveryInfo(1, 1, end - before.Length), repaired.Recovery);
                Assert.Equal(new Item(1, "saved"), Assert.Single(repaired.Query().ToArray()));
                repaired.Insert(new(2, "acknowledged"));
            }
            using var again = Open();
            Assert.Equal(new RecoveryInfo(1, 2, 0), again.Recovery);
            Assert.True(again.TryGet(2, out var row));
            Assert.Equal("acknowledged", row.Code);
        }
        File.WriteAllBytes(PathName, full);
        using var intact = Open();
        Assert.Equal(new RecoveryInfo(1, 2, 0), intact.Recovery);
        Assert.Equal("incomplete", intact.Query().Single(x => x.Id == 2).Code);
    }

    private void RejectWithoutRepair(byte[] bytes)
    {
        File.WriteAllBytes(PathName, bytes);
        Assert.Throws<InvalidDataException>(() => Open());
        Assert.Equal(bytes, File.ReadAllBytes(PathName));
    }

    [Fact]
    public void Corrupt_headers_snapshots_and_complete_wal_frames_are_never_truncated()
    {
        using (var db = Open())
        {
            db.Insert(new(1, "one"));
            db.Checkpoint();
        }
        var snapshot = File.ReadAllBytes(PathName);
        using (var db = Open()) db.Upsert(new(1, "two"));
        int second = (int)new FileInfo(PathName).Length;
        using (var db = Open()) db.Delete(1);
        var valid = File.ReadAllBytes(PathName);

        foreach (var end in new[] { 0, 3, 11, 44, snapshot.Length - 1 })
            RejectWithoutRepair(snapshot[..end]);
        foreach (var start in new[] { 0, snapshot.Length, second })
        {
            // Magic, length, complement, checksum and payload respectively.
            foreach (var delta in new[] { 0, 4, 7, 8, 12, 43, 44 })
            {
                byte[] damaged = (byte[])valid.Clone();
                damaged[start + delta] ^= 1;
                RejectWithoutRepair(damaged);
            }
        }
        foreach (int offset in new[] { snapshot.Length - 1, second - 1, valid.Length - 1 })
        {
            byte[] damaged = (byte[])valid.Clone();
            damaged[offset] ^= 1;
            RejectWithoutRepair(damaged);
        }
        RejectWithoutRepair([.. valid, 0x70, 0x71]);
        File.WriteAllBytes(PathName, valid);
        using var restored = Open();
        Assert.Equal(0, restored.Count);
    }

    [Fact]
    public void Valid_checksums_cannot_hide_missing_duplicated_or_reordered_entries()
    {
        using (var db = Open()) db.Checkpoint();
        var header = File.ReadAllBytes(PathName);
        using (var db = Open()) db.Upsert(new(1, "one"));
        var throughOne = File.ReadAllBytes(PathName);
        using (var db = Open()) db.Upsert(new(2, "two"));
        var throughTwo = File.ReadAllBytes(PathName);
        var first = throughOne[header.Length..];
        var second = throughTwo[throughOne.Length..];

        RejectWithoutRepair([.. header, .. second]);
        RejectWithoutRepair([.. header, .. first, .. first]);
        RejectWithoutRepair([.. header, .. second, .. first]);
        using var invalidJson = new MemoryStream();
        JsonFrames.Write(invalidJson, "{broken"u8);
        RejectWithoutRepair([.. throughTwo, .. invalidJson.ToArray()]);
    }

    private sealed class BrokenLog : IWriteAheadLog<Item>
    {
        public int Attempts { get; private set; }
        public void Append(MutationKind kind, object[] keys, Item? row)
        {
            Attempts++;
            throw new IOException("Simulated write failure.");
        }
    }

    [Fact]
    public async Task Append_failure_leaves_live_rows_handles_and_indexes_unchanged()
    {
        var rows = new InMemoryEngineCollection<Item>(new EngineCollectionSchema("items", typeof(Item), "Id",
            [new("Code", EngineIndexKind.Hash, ["Code"], IsUnique: true)]));
        await rows.InsertAsync(new(1, "first"));
        var before = rows.SnapshotHandles().ToArray();
        var log = new BrokenLog();
        rows.Log = log;
        Assert.Throws<EngineMutationConflictException>(() => { rows.InsertAsync(new(9, "first")); });
        Assert.False(await rows.DeleteAsync(8));
        Assert.Equal(0, log.Attempts);
        Assert.Throws<IOException>(() => { rows.InsertAsync(new(2, "new")); });
        Assert.Throws<IOException>(() => { rows.UpsertAsync(new(1, "replacement")); });
        Assert.Throws<IOException>(() => { rows.DeleteAsync(1); });
        Assert.Equal(3, log.Attempts);
        Assert.Equal(before, rows.SnapshotHandles());
        Assert.Equal(new Item(1, "first"), Assert.Single(rows.Seek("Code", "first").ToArray()));
        Assert.Empty(rows.Seek("Code", "replacement").ToArray());
        Assert.Empty(rows.Seek("Code", "new").ToArray());
        Assert.Equal(1, rows.Count);
    }

    [Fact]
    public void Uncertain_io_fault_stops_even_escaped_reads_until_reopened()
    {
        using (var db = Open())
        {
            db.Insert(new(1, "saved"));
            var old = db.Query().Where(x => x.Id == 1);

            // Break the real stream without adding a test-only API to the library.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var file = db.GetType().GetField("_file", flags)!.GetValue(db)!;
            var stream = (FileStream)file.GetType().GetField("_stream", flags)!.GetValue(file)!;
            stream.Dispose();

            Assert.Throws<ObjectDisposedException>(() => db.Upsert(new(1, "failed")));
            Assert.Throws<InvalidOperationException>(() => old.ToArray());
            Assert.Throws<InvalidOperationException>(() => db.Delete(1));
            Assert.Throws<InvalidOperationException>(db.Checkpoint);
        }
        using var recovered = Open();
        Assert.Equal(new Item(1, "saved"), Assert.Single(recovered.Query().ToArray()));
    }

    private sealed record Fragile(int Id)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public Action? OnRead { get; init; }
        public int Number { get { OnRead?.Invoke(); return Id; } }
    }

    [Fact]
    public void Failed_staging_and_reentrant_callbacks_cannot_lose_the_old_generation()
    {
        Table<Fragile, int> Create() => Table<Fragile, int>.Open(PathName, x => x.Id, checkpointInterval: 1);
        bool fail = false;
        using (var db = Create())
        {
            db.Insert(new(1) { OnRead = () => { if (fail) db.Delete(1); } });
            fail = true;
            Assert.Throws<InvalidOperationException>(db.Checkpoint);
            Assert.Throws<InvalidOperationException>(() => db.Insert(new(2)));
            Assert.Equal(1, db.Count);
            Assert.Empty(_dir.GetFiles("*.tmp"));
        }
        using (var restored = Create())
        {
            Assert.Equal(new RecoveryInfo(0, 1, 0), restored.Recovery);
            restored.Insert(new(2));
        }
        using var again = Create();
        Assert.Equal(new RecoveryInfo(1, 1, 0), again.Recovery);
        Assert.Equal(2, again.Count);
    }
}
