using RowPipit.Engine.Storage;
using RowPipit.Objects;

namespace RowPipit.Tests;

public sealed class GraphRecoveryTests : IDisposable
{
    public sealed class Account
    {
        public long Id { get; set; }
        public decimal Balance { get; set; }
        public string? Label { get; set; }
        public Account? Peer { get; set; }
    }

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("RowPipit-journal-");
    private string FileName => Path.Combine(_directory.FullName, "accounts.rp");
    private static ObjectModel Model() => new ObjectModel().Entity<Account>("accounts");
    private ObjectDatabase Open(int interval = 1_000) => ObjectDatabase.Open(FileName, Model(), interval);
    public void Dispose() => _directory.Delete(recursive: true);

    private async Task<(byte[] Bytes, int Start)> CreateLog()
    {
        var first = new Account { Id = 1, Balance = 40m, Label = "before" };
        first.Peer = new Account { Id = 2, Balance = 60m, Peer = first };
        int start;
        using (var db = Open())
        {
            await db.SaveAsync(first);
            await db.CheckpointAsync();
            start = checked((int)new FileInfo(FileName).Length);
            using var tx = db.BeginTransaction();
            var edit = await tx.GetAsync<Account>(1);
            Assert.NotNull(edit?.Peer);
            tx.Delete(edit.Peer);
            edit.Peer = new Account { Id = 3, Balance = 55m, Peer = edit };
            edit.Balance = 45m;
            edit.Label = "after";
            tx.Save(edit);
            await tx.CommitAsync();
        }
        return (File.ReadAllBytes(FileName), start);
    }

    [Fact]
    public async Task Torn_commit_never_replays_a_subset_and_the_repaired_log_accepts_new_writes()
    {
        var (bytes, start) = await CreateLog();
        int length = bytes.Length - start;
        Assert.True(length > JsonFrames.HeaderSize);
        var cuts = Enumerable.Range(0, JsonFrames.HeaderSize + 1)
            .Concat(Enumerable.Range(1, 32).Select(n => length * n / 32))
            .Append(length - 1).Distinct();
        foreach (int cut in cuts)
        {
            File.WriteAllBytes(FileName, bytes.AsSpan(0, start + cut));
            bool committed = cut == length;
            using var db = Open();
            using var tx = db.BeginTransaction();
            var accounts = await tx.AllAsync<Account>();
            Assert.Equal(2, accounts.Count);
            Assert.Equal(committed ? 3 : 2, accounts[1].Id);
            Assert.Equal(committed ? "after" : "before", accounts[0].Label);
            Assert.Equal(committed ? 45m : 40m, accounts[0].Balance);
            Assert.Equal(100m, accounts.Sum(a => a.Balance));
            Assert.Same(accounts[0], accounts[1].Peer);
            Assert.Same(accounts[1], accounts[0].Peer);
            Assert.Equal(committed ? bytes.Length : start, new FileInfo(FileName).Length);
        }
        using (var db = Open()) await db.SaveAsync(new Account { Id = 4 });
        using var reopened = Open();
        using var check = reopened.BeginTransaction();
        var restored = await check.AllAsync<Account>();
        Assert.Equal([1L, 2L, 4L], restored.Select(a => a.Id));
    }

    [Fact]
    public async Task Damaged_complete_commits_repeated_frames_and_torn_snapshots_fail_closed()
    {
        var (bytes, start) = await CreateLog();
        var damaged = bytes.ToArray();
        damaged[^1] ^= 1;
        foreach (var invalid in new[] { damaged, bytes.Concat(bytes.Skip(start)).ToArray(), bytes[..(start - 1)] })
        {
            File.WriteAllBytes(FileName, invalid);
            Assert.Throws<InvalidDataException>(() => Open());
            Assert.Equal(invalid, File.ReadAllBytes(FileName));
        }
        File.WriteAllBytes(FileName, bytes);
        Assert.Throws<InvalidDataException>(() => ObjectDatabase.Open(FileName, new ObjectModel().Entity<Account>("other")));
        using var owner = Open();
        Assert.ThrowsAny<IOException>(() => Open());
        using var tx = owner.BeginTransaction();
        Assert.Equal("after", (await tx.GetAsync<Account>(1))?.Label);
    }

    [Fact]
    public async Task Automatic_checkpoints_and_reopens_preserve_all_transfer_totals()
    {
        var random = new Random(184);
        var balances = Enumerable.Repeat(1000m, 10).ToArray();
        using (var initial = Open())
            await initial.SaveAsync(balances.Select((v, n) => new Account { Id = n + 1, Balance = v }).ToArray());

        for (int round = 0; round < 8; round++)
        {
            using var db = Open(5);
            using var verify = db.BeginTransaction();
            var rows = await verify.AllAsync<Account>();
            Assert.Equal(balances, rows.Select(a => a.Balance));
            Assert.Equal(10000m, rows.Sum(a => a.Balance));
            if (round == 7) break;
            for (int n = 0; n < 17; n++)
            {
                int a = random.Next(10);
                int b = (a + random.Next(1, 10)) % 10;
                decimal amount = random.Next(1, 100) / 10m;
                using var tx = db.BeginTransaction();
                var from = await tx.GetAsync<Account>(a + 1);
                var to = await tx.GetAsync<Account>(b + 1);
                Assert.NotNull(from);
                Assert.NotNull(to);
                from.Balance -= amount;
                to.Balance += amount;
                tx.Save(from, to);
                if (n % 4 == 0) tx.Rollback();
                else
                {
                    await tx.CommitAsync();
                    balances[a] -= amount;
                    balances[b] += amount;
                }
            }
        }
    }

    [Fact]
    public async Task A_deep_ring_and_a_self_link_survive_WAL_and_checkpoint()
    {
        const int size = 4096;
        var nodes = Enumerable.Range(1, size).Select(i => new Account { Id = i }).ToArray();
        for (int i = 0; i < size; i++) nodes[i].Peer = nodes[(i + 1) % size];
        var self = new Account { Id = size + 1 };
        self.Peer = self;
        using (var db = Open()) await db.SaveAsync(nodes[0], self);
        for (int round = 0; round < 2; round++)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var start = await tx.GetAsync<Account>(1);
            Assert.NotNull(start);
            var current = start;
            for (int n = 1; n <= size; n++)
            {
                Assert.Equal(n, current.Id);
                Assert.NotNull(current.Peer);
                current = current.Peer;
            }
            Assert.Same(start, current);
            var again = await tx.GetAsync<Account>(self.Id);
            Assert.NotNull(again);
            Assert.Same(again, again.Peer);
            if (round == 0) await db.CheckpointAsync();
        }
    }
}
